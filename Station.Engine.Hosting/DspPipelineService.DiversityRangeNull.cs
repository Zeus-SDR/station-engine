// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using Zeus.Contracts;
using RangeNullRejection = Zeus.Server.DiversitySnrEstimator.RangeNullRejection;

namespace Zeus.Server;

internal sealed record DiversityNullRangeRequest(long LowHz, long HighHz, long? ProtectedVoiceHz = null, bool WaitForSpeech = false);

public partial class DspPipelineService
{
    private const double RangeAttenuationMarginDb = 1;
    private const double RangeVoiceSnrToleranceDb = 0.25;
    private static readonly TimeSpan RangeBaselineRetryDeadline = TimeSpan.FromSeconds(6);

    internal async Task<DiversitySnrResult> NullDiversityRangeAsync(long lowHz, long highHz,
        CancellationToken token, long? protectedVoiceHz = null, bool waitForSpeech = false)
    {
        if (lowHz <= 0 || highHz <= lowHz)
            return new("unavailable", "Select a frequency range on the RX1 waterfall.");
        if (Interlocked.Exchange(ref _diversitySnrRequestActive, 1) != 0)
            return new("busy", "A diversity measurement is already in progress.");

        try
        {
            StopDiversityTracking();
            var (state, expected) = _radio.SnapshotDiversityMeasurement();
            if (!expected.CanMeasure || expected.Config.Output != DiversityOutput.Combined)
                return new("unavailable", "Enable RX Diversity and select Combined while receiving.");
            if (state.Mode is not (RxMode.LSB or RxMode.USB))
                return new("unavailable", "Range Null protects voice in LSB or USB.");
            if (_radio.DiversityMeasurementInputOverloaded(expected))
                return DiversityInputOverload();

            var (passLow, passHigh) = RawDiversityPassbandHz(state, state.Mode);
            long center = DiversityRfCenterHz(state);
            long effectiveLow = Math.Max(lowHz, center - passHigh);
            long effectiveHigh = Math.Min(highHz, center - passLow);
            if (effectiveLow >= effectiveHigh)
                return new("unavailable", "Select interference inside the RX1 receive filter.");
            if (effectiveLow == center - passHigh && effectiveHigh == center - passLow)
                return new("unavailable", "Leave part of the RX1 receive filter outside the range to protect the voice.");

            if (protectedVoiceHz is long wanted && (wanted < center - passHigh || wanted > center - passLow
                || (wanted >= effectiveLow && wanted <= effectiveHigh)))
                return new("unavailable", "Pick the voice inside RX1 and outside the interference.");

            lock (_diversityComparisonGate)
            {
                if (ReportedDiversityComparisonAntenna().HasValue)
                    return new("unavailable", "End the antenna comparison before nulling the range.");
                _diversityNullInProgress = true;
            }

            // Keep the short legacy baseline for callers that do not request
            // a speech wait. A guided operation listens through pauses.
            int windowSize = DiversitySnrCapture.WindowSizeFor(state.SampleRate, passHigh - passLow);
            int baselineCaptureLimit = windowSize >= 65_536 ? 2 : 3;
            var baselineDeadline = waitForSpeech ? TimeSpan.FromSeconds(25) : RangeBaselineRetryDeadline;
            DiversitySnrCapture? previousCapture = null;
            long baselineStarted = Stopwatch.GetTimestamp();
            (double Low, double High) originalOffsets = (center - effectiveHigh, center - effectiveLow);
            var analysisOffsets = originalOffsets;
            bool isolated = false;
            DiversitySnrEstimator.RangeNullMeasurement baseline;
            for (int attempt = 1; ; attempt++)
            {
                var (measurement, failure, rejection) = await CaptureRangeEvidenceAsync(allowIsolation: true);
                if (failure is not null) return failure;
                if (measurement is not null)
                {
                    baseline = measurement;
                    if (baseline.IsolatedOffsets is { } narrower)
                    {
                        analysisOffsets = narrower;
                        isolated = true;
                        long isolatedLow = (long)Math.Ceiling(center - narrower.High);
                        long isolatedHigh = (long)Math.Floor(center - narrower.Low);
                        _log.LogInformation("dsp.diversity.range-isolated requestedLowHz={LowHz} requestedHighHz={HighHz} isolatedLowHz={IsolatedLowHz} isolatedHighHz={IsolatedHighHz}",
                            effectiveLow, effectiveHigh, isolatedLow, isolatedHigh);
                        effectiveLow = isolatedLow;
                        effectiveHigh = isolatedHigh;
                    }
                    break;
                }

                bool waitForVoice = rejection is RangeNullRejection.NoProtectedVoice or RangeNullRejection.InconsistentVoicePhase;
                bool retrying = waitForVoice && (waitForSpeech || attempt < baselineCaptureLimit)
                    && Stopwatch.GetElapsedTime(baselineStarted) < baselineDeadline;
                _log.LogInformation("dsp.diversity.range-baseline lowHz={LowHz} highHz={HighHz} attempt={Attempt} reason={Reason} retrying={Retrying}",
                    effectiveLow, effectiveHigh, attempt, rejection, retrying);
                if (!retrying)
                    return new("no-improvement", RangeBaselineRejectionMessage(rejection),
                        RangeLowHz: effectiveLow, RangeHighHz: effectiveHigh);
            }

            var (trialResult, restored) = await SearchRangeAttenuationAsync(expected, baseline,
                effectiveLow, effectiveHigh, CaptureRangeAsync, token);
            if (trialResult is not null) return trialResult;
            var estimate = (restored ?? baseline).Estimate;
            if (estimate is null)
                return new("no-improvement",
                    "Measured the wanted voice, but no tested settings reduced the selected interference enough while preserving it.",
                    RangeLowHz: effectiveLow, RangeHighHz: effectiveHigh);

            token.ThrowIfCancellationRequested();
            if (!_radio.TryApplyDiversityOptimization(expected, estimate.Gain, estimate.PhaseDeg))
                return _radio.DiversityMeasurementInputOverloaded(expected) ? DiversityInputOverload()
                    : new("stale", "Reception changed before the range null could be applied.");

            return WithProtectedVoiceReadings(new("applied", isolated
                ? "Isolated and reduced part of the selected interference while preserving the measured voice."
                : "Reduced measured interference in the selected range while preserving measured voice outside it.",
                _radio.Snapshot(), PreviousGain: expected.Config.Gain, PreviousPhaseDeg: expected.Config.PhaseDeg,
                RangeSuppressionDb: estimate.ReductionDb, RangeLowHz: effectiveLow, RangeHighHz: effectiveHigh),
                estimate.Quality, expected.Config.ReferenceRx);

            async Task<(DiversitySnrEstimator.RangeNullMeasurement? Measurement, DiversitySnrResult? Failure)> CaptureRangeAsync()
            {
                var (measurement, failure, _) = await CaptureRangeEvidenceAsync();
                return (measurement, failure);
            }

            async Task<(DiversitySnrEstimator.RangeNullMeasurement? Measurement, DiversitySnrResult? Failure,
                RangeNullRejection Rejection)> CaptureRangeEvidenceAsync(bool allowIsolation = false)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var (capture, captureFailure) = await CaptureDiversitySamplesAsync(state.SampleRate,
                        passHigh - passLow, expected, applying: true, DiversitySnrCapture.VoiceWindowCount, token,
                        previousCapture?.RestartIndependent());
                    if (capture is null) return (null, captureFailure, RangeNullRejection.None);
                    previousCapture = capture;
                    var measurement = DiversitySnrEstimator.MeasureRangeNull(capture, state.SampleRate,
                        passLow, passHigh, analysisOffsets.Low, analysisOffsets.High, expected.Config, token, out var rejection,
                        allowIsolation, isolated ? originalOffsets : null, protectedVoiceHz.HasValue ? center - protectedVoiceHz.Value : null);
                    var analysisFailure = DiversityCaptureFailure(capture, expected, applying: true);
                    return analysisFailure is null ? (measurement, null, rejection) : (null, analysisFailure, RangeNullRejection.None);
                }
                finally
                {
                    Volatile.Write(ref _diversitySnrCapture, null);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _diversitySnrCapture, null);
            lock (_diversityComparisonGate) _diversityNullInProgress = false;
            Volatile.Write(ref _diversitySnrRequestActive, 0);
        }
    }
    private static DiversitySnrResult WithProtectedVoiceReadings(DiversitySnrResult result,
        DiversitySnrEstimator.RangeNullQuality quality, int referenceRx) => result with
    {
        Antenna1SnrDb = referenceRx == 0 ? quality.ReferenceSnrDb : quality.SourceSnrDb,
        Antenna2SnrDb = referenceRx == 0 ? quality.SourceSnrDb : quality.ReferenceSnrDb,
        CombinedSnrDb = quality.OriginalProtectedVoiceSnrDb ?? quality.VoiceSnrDb,
        UsedVoice = true,
    };

    private static string RangeBaselineRejectionMessage(RangeNullRejection reason) => reason switch
    {
        RangeNullRejection.InvalidGeometry => "Select a wider part of the interference and leave enough receive bandwidth outside it for voice.",
        RangeNullRejection.NoProtectedVoice => "No usable voice was measured. Pick the station to keep outside the interference, or try again during speech.",
        RangeNullRejection.IncoherentInterference => "The selected range did not contain enough interference common to both antennas for a range null.",
        RangeNullRejection.VoiceOverlapsSelection => "Activity inside the selected range follows the wanted voice. Narrow the selection to protect the voice.",
        RangeNullRejection.InconsistentVoicePhase => "The voice changed during measurement. Pick the station to keep outside the interference.",
        RangeNullRejection.IsolationUnverified => "Could not verify that a narrower part of the selected interference could be reduced without affecting voice.",
        _ => "Could not verify the voice and interference levels at the current diversity settings.",
    };

    private async Task<(DiversitySnrResult? Result, DiversitySnrEstimator.RangeNullMeasurement? Restored)>
        SearchRangeAttenuationAsync(DiversityMeasurementContext expected,
            DiversitySnrEstimator.RangeNullMeasurement baseline, long lowHz, long highHz,
            Func<Task<(DiversitySnrEstimator.RangeNullMeasurement? Measurement, DiversitySnrResult? Failure)>> capture,
            CancellationToken token)
    {
        if (_radio.BeginDiversityAttenuationTrial(expected) is not { } trial)
            return default;

        var original = trial.WirePair;
        var measured = new List<DiversityAttenuationPair>();
        DiversityAttenuationPair? winner = null;
        DiversitySnrEstimator.RangeNullMeasurement? winningMeasurement = null;
        var baselineQuality = BestRangeQuality(baseline);
        bool committed = false;
        try
        {
            var candidates = DiversityAttenuationCandidates(trial, baseline.Adc0ToAdc1SignalDb, nulling: false, voice: true)
                .Distinct().Where(pair => pair != original);
            foreach (var pair in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!_radio.TrySetDiversityAttenuationTrial(trial, pair))
                {
                    var readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
                    if (readiness is DiversityAttenuationTrialReadiness.ContextChanged or DiversityAttenuationTrialReadiness.Overload)
                        return (TrialFailure(readiness), null);
                    LogSkipped(pair, readiness == DiversityAttenuationTrialReadiness.Ready ? "StepRejected" : readiness.ToString());
                    continue;
                }
                var (candidate, failure, settled) = await MeasureTrialAsync();
                if (failure is not null) return (failure, null);
                if (settled == DiversityAttenuationTrialReadiness.InsufficientHeadroom)
                {
                    LogSkipped(pair, settled.ToString());
                    continue;
                }
                measured.Add(pair);
                if (candidate?.Estimate is not { } estimate || !SameRangeSignals(baseline, candidate)
                    || !ImprovesRangeQuality(baselineQuality, estimate.Quality)
                    || (winningMeasurement?.Estimate is { } best && estimate.Quality.DepthDb <= best.Quality.DepthDb))
                    continue;
                winner = pair;
                winningMeasurement = candidate;
            }

            if (winner is not { } selected || winningMeasurement is null
                || !_radio.TrySetDiversityAttenuationTrial(trial, original))
                return await RestoreAsync();

            // Recheck the original pair before the finalist. Require the
            // same wanted voice and stripe across these independent captures.
            var (control, controlFailure, _) = await MeasureTrialAsync();
            if (controlFailure is not null) return (controlFailure, null);
            if (control is null || !SameRangeSignals(baseline, control)
                || !_radio.TrySetDiversityAttenuationTrial(trial, selected))
                return await RestoreAsync();

            var (finalist, finalistFailure, _) = await MeasureTrialAsync();
            if (finalistFailure is not null) return (finalistFailure, null);
            if (finalist?.Estimate is not { } final || !SameRangeSignals(control, finalist)
                || !SameRangeSignals(winningMeasurement, finalist)
                || !ImprovesRangeQuality(baselineQuality, final.Quality)
                || !ImprovesRangeQuality(BestRangeQuality(control), final.Quality))
                return await RestoreAsync();

            token.ThrowIfCancellationRequested();
            if (!_radio.TryApplyDiversityOptimization(expected, final.Gain, final.PhaseDeg, trial))
                return await RestoreAsync();
            committed = true;
            double suppression = final.Quality.VoiceToInterferenceDb
                - Math.Max(baseline.Current.VoiceToInterferenceDb, control.Current.VoiceToInterferenceDb);
            return (WithProtectedVoiceReadings(new("applied", "Applied ADC attenuation, gain, and phase that reduced interference relative to the protected voice.",
                _radio.Snapshot(), PreviousGain: expected.Config.Gain, PreviousPhaseDeg: expected.Config.PhaseDeg,
                PreviousAdc0AttenuationDb: original.Adc0, PreviousAdc1AttenuationDb: original.Adc1,
                Adc0AttenuationDb: selected.Adc0, Adc1AttenuationDb: selected.Adc1,
                RangeSuppressionDb: suppression, RangeLowHz: lowHz, RangeHighHz: highHz), final.Quality, expected.Config.ReferenceRx), null);

            async Task<(DiversitySnrEstimator.RangeNullMeasurement? Measurement, DiversitySnrResult? Failure,
                DiversityAttenuationTrialReadiness Readiness)> MeasureTrialAsync()
            {
                var readiness = await WaitForDiversityTrialAsync(trial, token);
                if (readiness != DiversityAttenuationTrialReadiness.Ready) return FailedMeasurement(readiness);
                var (measurement, failure) = await capture();
                if (failure is not null) return (null, failure, readiness);
                readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
                return readiness == DiversityAttenuationTrialReadiness.Ready
                    ? (measurement, null, readiness) : FailedMeasurement(readiness);
            }

            (DiversitySnrEstimator.RangeNullMeasurement? Measurement, DiversitySnrResult? Failure,
                DiversityAttenuationTrialReadiness Readiness) FailedMeasurement(DiversityAttenuationTrialReadiness readiness) =>
                readiness == DiversityAttenuationTrialReadiness.InsufficientHeadroom
                    ? (null, null, readiness) : (null, TrialFailure(readiness), readiness);

            void LogSkipped(DiversityAttenuationPair pair, string reason) =>
                _log.LogInformation("dsp.diversity.range-rf skipped adc0={Adc0} adc1={Adc1} reason={Reason}",
                    pair.Adc0, pair.Adc1, reason);

            async Task<(DiversitySnrResult? Result, DiversitySnrEstimator.RangeNullMeasurement? Restored)> RestoreAsync()
            {
                if (!_radio.DiversityAttenuationTrialIsActive(trial))
                    return (TrialFailure(_radio.GetDiversityAttenuationTrialReadiness(trial)), null);
                if (trial.LastStepUtc == default) return default;
                if (!_radio.EndDiversityAttenuationTrial(trial))
                    return (new("stale", "Could not confirm restoration of the original ADC settings."), null);
                await Task.Delay(RadioService.DiversityTrialSettleMs, token);
                var (restored, failure) = await capture();
                if (failure is not null) return (failure, null);
                if (restored is null || !SameRangeSignals(baseline, restored))
                    return (new("no-improvement", "Kept the original ADC settings. Could not confirm the same voice and interference after the trial.",
                        RangeLowHz: lowHz, RangeHighHz: highHz), null);
                return (null, restored);
            }

            DiversitySnrResult TrialFailure(DiversityAttenuationTrialReadiness readiness) => readiness switch
            {
                DiversityAttenuationTrialReadiness.ContextChanged => new("stale", "Reception changed during the attenuation trials."),
                DiversityAttenuationTrialReadiness.Overload => DiversityInputOverload(),
                _ => new("unavailable", "Could not confirm safe ADC headroom during the attenuation trials. No trial settings were saved."),
            };
        }
        finally
        {
            _radio.EndDiversityAttenuationTrial(trial);
            _log.LogInformation("dsp.diversity.range-rf lowHz={LowHz} highHz={HighHz} baseline={Adc0}/{Adc1} measured={Pairs} winner={Winner} committed={Committed}",
                lowHz, highHz, original.Adc0, original.Adc1, string.Join(",", measured.Select(pair => $"{pair.Adc0}/{pair.Adc1}")),
                winner is { } selected ? $"{selected.Adc0}/{selected.Adc1}" : null, committed);
        }
    }

    private static bool SameRangeSignals(DiversitySnrEstimator.RangeNullMeasurement left,
        DiversitySnrEstimator.RangeNullMeasurement right) =>
        DiversitySnrEstimator.SameVoiceSteering(left.VoicePhaseDeg, right.VoicePhaseDeg)
        && DiversitySnrEstimator.SameVoiceSteering(left.InterferencePhaseDeg, right.InterferencePhaseDeg);

    private static DiversitySnrEstimator.RangeNullQuality BestRangeQuality(
        DiversitySnrEstimator.RangeNullMeasurement measurement) =>
        measurement.Estimate is { } estimate
            ? estimate.Quality with
            {
                VoiceSnrDb = Math.Max(estimate.Quality.VoiceSnrDb, measurement.Current.VoiceSnrDb),
                OriginalProtectedVoiceSnrDb = estimate.Quality.OriginalProtectedVoiceSnrDb is double optimized
                    && measurement.Current.OriginalProtectedVoiceSnrDb is double current
                    ? Math.Max(optimized, current) : measurement.Current.OriginalProtectedVoiceSnrDb,
            }
            : measurement.Current;

    private static bool ImprovesRangeQuality(DiversitySnrEstimator.RangeNullQuality baseline,
        DiversitySnrEstimator.RangeNullQuality candidate) =>
        candidate.DepthDb >= baseline.DepthDb + RangeAttenuationMarginDb
        && candidate.VoiceToInterferenceDb >= baseline.VoiceToInterferenceDb + RangeAttenuationMarginDb
        && candidate.VoiceSnrDb >= baseline.VoiceSnrDb - RangeVoiceSnrToleranceDb
        && (baseline.OriginalProtectedVoiceSnrDb is not double original
            || candidate.OriginalProtectedVoiceSnrDb >= original - RangeVoiceSnrToleranceDb);

}
