// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Dsp.Wdsp;

namespace Zeus.Server;

internal sealed record DiversityAutoTrial(int Adc0Db, int Adc1Db, string Outcome,
    double? Gain = null, double? PhaseDeg = null, double? SnrDb = null, double? BetterAntennaDb = null,
    string? Reason = null, int Captures = 0);

internal sealed record DiversityNullCandidate(Complex Weight, double Coherence, double DepthDb)
{
    internal static DiversityNullCandidate? Read(WdspAutoNull? learner) =>
        learner is not null && learner.TryGetWeight(out double gain, out double phase, out double coherence, out double depth)
            ? new(Complex.FromPolarCoordinates(gain, phase * Math.PI / 180), coherence, depth) : null;
}

internal sealed record DiversityAutoNullReport(string Status, double? Coherence = null, double? DepthDb = null,
    string? Mode = null)
{
    // Depth estimates describe different frequency ranges. Report the
    // selected candidate's measurements, never the deeper of the two.
    internal static DiversityAutoNullReport Describe(string? source, DiversityNullCandidate? wideband,
        DiversityNullCandidate? passband, bool available)
    {
        if (wideband is null && passband is null) return new(available ? "searching" : "unavailable");
        if (passband is not null && (source == "wdsp-passband" || wideband is null))
            return new("evaluated", passband.Coherence, passband.DepthDb, "passband");
        if (wideband is not null && (source == "wdsp" || passband is null))
            return new("evaluated", wideband.Coherence, wideband.DepthDb, "wideband");
        return new("evaluated");
    }

    // Adaptive bands add corrections to the saved broadband weight.
    // A retained incumbent has no winning scalar candidate.
    internal DiversityAutoNullReport ForResult(DiversitySnrEstimator.Estimate estimate, DiversitySnrResult result) =>
        estimate is { NoiseFitSource: "wdsp" or "wdsp-passband", CandidateDb: not null }
        && result is { Outcome: "applied", ListeningAntenna: null }
            ? this with { Status = "applied" } : this;
}

public partial class DspPipelineService
{
    // Only the single owner of _diversitySnrRequestActive advances this search.
    // Weight updates never change the physical phase or ratio of the two inputs.
    private sealed record AutoVoice(long At, int? PrimaryRx, double Phase, double Ratio);
    private (long Generation, long Tuning, long Overload, bool Preamp)? _autoProbeContext;
    private AutoVoice? _lastAutoVoice;
    private long? _lastAutoTrial;
    private int _autoStep;
    private bool _autoJointFirst;
    private bool _deferredRfForDigitalWin;
    private DiversityAttenuationPair? _requiredHeadroomPair;
    private int _headroomStep;
    private long _diversityFitResumeAt;
    private bool DiversityFitReady() => Environment.TickCount64 >= Volatile.Read(ref _diversityFitResumeAt);
    internal Func<long> AutoDiversityClock { get; set; } = () => Environment.TickCount64;

    private DiversitySnrResult DisableAutoDiversity()
    {
        StopDiversityTracking();
        return new("unavailable", "Enable Adaptive Diversity in Zeus Link to use Auto Diversity.",
            UsedVoice: true, AutoDiversityDisabled: true);
    }

    // The one-sided speech estimator verifies the quiet transfer on separate
    // partitions. Use that physical transfer to track the interference when
    // the auxiliary antenna has no measurable voice for steering.
    internal static bool TryGetNoiseReferenceTransfer(DiversitySnrEstimator.Estimate estimate,
        out double phase, out double ratioDb)
    {
        phase = ratioDb = double.NaN;
        if (estimate.VoicePrimaryRx is not (0 or 1) || estimate.VoicePower is not { } power
            || !(power.Quiet.A > 0 && power.Quiet.B > 0 && power.Quiet.Cross.Magnitude > 0))
            return false;
        phase = power.Quiet.Cross.Phase * 180 / Math.PI;
        ratioDb = 10 * (Math.Log10(power.Quiet.A) - Math.Log10(power.Quiet.B));
        return double.IsFinite(phase) && double.IsFinite(ratioDb);
    }

    internal static bool SameNoiseReference(DiversitySnrEstimator.Estimate baseline, DiversitySnrEstimator.Estimate current,
        DiversityAttenuationPair baselinePair, DiversityAttenuationPair currentPair) =>
        baseline.VoicePrimaryRx == current.VoicePrimaryRx
        && TryGetNoiseReferenceTransfer(baseline, out var beforePhase, out var beforeRatio)
        && TryGetNoiseReferenceTransfer(current, out var afterPhase, out var afterRatio)
        && SameInputTransfer(beforePhase, beforeRatio, baselinePair, afterPhase, afterRatio, currentPair);

    private static bool SameInputTransfer(double beforePhase, double beforeRatio, DiversityAttenuationPair before,
        double afterPhase, double afterRatio, DiversityAttenuationPair after) =>
        DiversitySnrEstimator.SameVoiceSteering(beforePhase, afterPhase)
        && Math.Abs(afterRatio - beforeRatio + after.Adc0 - before.Adc0 - after.Adc1 + before.Adc1) <= 3;

    private static bool TryGetAutoTransfer(DiversitySnrEstimator.Estimate estimate, out double phase, out double ratioDb)
    {
        if (estimate.VoicePrimaryRx.HasValue)
            return TryGetNoiseReferenceTransfer(estimate, out phase, out ratioDb);
        phase = estimate.VoiceSteeringPhaseDeg ?? double.NaN;
        ratioDb = estimate.AntennaSignalRatioDb ?? double.NaN;
        return double.IsFinite(phase) && double.IsFinite(ratioDb);
    }

    private bool ReadyForAutoTrial(DiversityMeasurementContext context,
        DiversitySnrEstimator.Estimate voice, long generation, out double phase, out double ratio)
    {
        // Keep the trial cursor tied to the tuning even if the last phrase
        // reached only one antenna and cleared the voice comparison.
        var session = (generation, context.TuningGeneration, context.OverloadGeneration, context.PreampOn);
        if (_autoProbeContext != session)
        {
            _autoProbeContext = session;
            _lastAutoVoice = null;
            _lastAutoTrial = null;
            _autoStep = 0;
            _deferredRfForDigitalWin = false;
            _requiredHeadroomPair = null;
        }
        if (!TryGetAutoTransfer(voice, out phase, out ratio)
            || voice.HeldOutBestSoloDb is null || voice.VoicePower is null)
        {
            _lastAutoVoice = null;
            return false;
        }
        long now = AutoDiversityClock();
        var prior = _lastAutoVoice;
        // Refer the voltage ratio to the input before the RF pads. A successful
        // step on one channel must not look like the arrival of another station.
        var current = new AutoVoice(now, voice.VoicePrimaryRx, phase, ratio + context.Adc0Attenuation - context.Adc1Attenuation);
        _lastAutoVoice = current;
        if (prior is null || prior.PrimaryRx != current.PrimaryRx) return false;
        return now - prior.At is >= 0 and <= 30_000
            && (_lastAutoTrial is null || now - _lastAutoTrial.Value >= 8_000)
            && DiversitySnrEstimator.SameVoiceSteering(prior.Phase, current.Phase)
            && Math.Abs(current.Ratio - prior.Ratio) <= 3;
    }

    // Alternate independent moves, a joint amplitude correction and fine steps.
    // Never force amplitude equality when it costs more SNR than it recovers.
    private DiversityAttenuationPair? NextAutoPair(DiversityAttenuationTrial trial, double ratio)
    {
        var p = trial.WirePair;
        int Floor(int level, double margin) => Math.Clamp(
            level + (int)Math.Ceiling(RadioService.DiversityTrialHeadroomDb - margin), 0, level);
        int min0 = Floor(p.Adc0, trial.Adc0HeadroomDb), min1 = Floor(p.Adc1, trial.Adc1HeadroomDb);
        int Move(int level, int min, int delta)
        {
            int next = Math.Clamp(level + delta, min, 31);
            return next == level ? Math.Clamp(level - delta, min, 31) : next;
        }
        int added0 = Math.Max(0, (int)Math.Ceiling(RadioService.DiversityTrialUnreducedHeadroomDb - trial.Adc0HeadroomDb));
        int added1 = Math.Max(0, (int)Math.Ceiling(RadioService.DiversityTrialUnreducedHeadroomDb - trial.Adc1HeadroomDb));
        if (added0 > 0 || added1 > 0)
        {
            if (p.Adc0 + added0 > 31 || p.Adc1 + added1 > 31) return null;
            var required = new DiversityAttenuationPair(p.Adc0 + added0, p.Adc1 + added1);
            if (_requiredHeadroomPair != required)
            {
                _requiredHeadroomPair = required;
                _headroomStep = 0;
            }
            // Start with the least extra padding. If the same headroom
            // limits persist, compare nearby safe values on both inputs.
            for (int i = 0; i < 4; i++)
            {
                int step = _headroomStep;
                _headroomStep = (_headroomStep + 1) % 4;
                var candidate = new DiversityAttenuationPair(
                    required.Adc0 + (step is 1 or 3 ? 1 : 0), required.Adc1 + (step >= 2 ? 1 : 0));
                if (candidate.Adc0 <= 31 && candidate.Adc1 <= 31) return candidate;
            }
            return required;
        }
        _requiredHeadroomPair = null;
        // At the attenuation floor, clipping a symmetric correction would
        // repeat a single-ADC trial. Shift both pads together to retain
        // the requested difference and actually measure a joint move.
        DiversityAttenuationPair Match(int correction)
        {
            int lo = Math.Max(min0 - p.Adc0 - correction, min1 - p.Adc1 + correction);
            int hi = Math.Min(31 - p.Adc0 - correction, 31 - p.Adc1 + correction);
            for (int distance = 0; distance <= 7; distance++)
            {
                foreach (int shift in new[] { -distance, distance })
                {
                    if (shift < lo || shift > hi || shift == correction || shift == -correction) continue;
                    return new(p.Adc0 + correction + shift, p.Adc1 - correction + shift);
                }
            }
            return new(Move(p.Adc0, min0, 1), Move(p.Adc1, min1, 1));
        }
        // A short contact may only allow one probe. At the floor, try a
        // matched pair first. Keep that order for the cycle even if the pair
        // wins and both saved pads become nonzero before the next probe.
        if (_autoStep == 0) _autoJointFirst = p.Adc0 == 0 || p.Adc1 == 0;
        ReadOnlySpan<int> order = _autoJointFirst ? [2, 0, 1, 3, 4, 5, 6] : [0, 1, 2, 3, 4, 5, 6];
        for (int i = 0; i < order.Length; i++)
        {
            int step = order[_autoStep];
            _autoStep = (_autoStep + 1) % order.Length;
            int correction = (int)Math.Round(Math.Clamp(ratio / 2, -3, 3));
            var next = step switch
            {
                0 => p with { Adc0 = Move(p.Adc0, min0, -3) },
                1 => p with { Adc1 = Move(p.Adc1, min1, -3) },
                2 => Match(correction),
                3 => p with { Adc0 = Move(p.Adc0, min0, p.Adc0 == min0 ? 2 : 3) },
                4 => p with { Adc1 = Move(p.Adc1, min1, p.Adc1 == min1 ? 2 : 3) },
                5 => p with { Adc0 = Move(p.Adc0, min0, -1) },
                _ => p with { Adc1 = Move(p.Adc1, min1, -1) }
            };
            if (next != p) return next;
        }
        return null;
    }

    private async Task<(DiversitySnrResult? Result, DiversityAutoTrial? Report)> ProbeAutoDiversityAsync(
        DiversityMeasurementContext expected, DiversitySnrEstimator.Estimate baseline, long generation,
        int sampleRate, long low, long high, (long Low, long High) speechBand, long center, long shiftHz,
        DiversitySnrCapture baselineCapture, Func<CancellationToken, Task<bool>> enabled, CancellationToken caller)
    {
        bool Stopped() => generation != Interlocked.Read(ref _diversityTrackingGeneration)
            || _keyed || ReportedDiversityComparisonAntenna().HasValue || !_radio.DiversityMeasurementIsCurrent(expected);
        var stale = new DiversitySnrResult("stale", "Reception changed during Auto Diversity.", UsedVoice: true);
        if (Stopped()) return (stale, null);
        if (!await enabled(caller)) return (DisableAutoDiversity(), null);
        caller.ThrowIfCancellationRequested();
        if (!ReadyForAutoTrial(expected, baseline, generation, out double baselinePhase, out double baselineRatio)) return default;

        // A live frequency-dependent mix is the listening baseline. Wait
        // for a comparable held-out score before a trial can replace it.
        if (ActiveBandPlan() is not null && !baseline.HeldOutIncumbentBandDb.HasValue) return default;
        double? incumbentSnr = ReportedListeningAntenna() is int solo
            ? MeasuredSolo(baseline, solo) : baseline.HeldOutIncumbentBandDb ?? baseline.HeldOutCombinedDb;

        // Apply a verified digital improvement before risking an RF probe
        // across a pause. Give the next eligible probe its turn even if a
        // second digital candidate arrives immediately.
        bool digitalWin = !baseline.RetainedBandPlan && (baseline.AdaptivePlan is not null
            || baseline.CandidateDb.HasValue && baseline.HeldOutCandidateDb.HasValue);
        if (!_deferredRfForDigitalWin && digitalWin)
        {
            _deferredRfForDigitalWin = true;
            return default;
        }
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(caller);
        lease.CancelAfter(TimeSpan.FromSeconds(8));
        var token = lease.Token;
        DiversityAttenuationTrial trial;
        DiversityAttenuationPair pair;
        lock (_diversityComparisonGate)
        {
            if (Stopped()) return (stale, null);
            if (_radio.BeginDiversityAttenuationTrial(expected) is not { } started) return default;
            trial = started;
            _diversityTrackingTrial = lease;
        }
        var original = trial.WirePair;
        DiversityAutoTrial? report = null;
        DiversityAutoNullReport? trialNull = null;
        try
        {
            lock (_diversityComparisonGate)
            {
                token.ThrowIfCancellationRequested();
                if (Stopped()) return (stale, null);
                if (NextAutoPair(trial, baselineRatio) is not { } next) return default;
                pair = next;
                _lastAutoTrial = AutoDiversityClock();
                // Suspend the listening fit while the radio uses temporary
                // pads. It keeps its original context and expiration on rollback.
                Volatile.Write(ref _diversityFitResumeAt, long.MaxValue);
                if (!_radio.TrySetDiversityAttenuationTrial(trial, pair)) return default;
                _deferredRfForDigitalWin = false;
                report = new(pair.Adc0, pair.Adc1, "unverified");
            }
            var readiness = await WaitForDiversityTrialAsync(trial, token);
            if (readiness != DiversityAttenuationTrialReadiness.Ready)
            {
                report = report with { Reason = readiness.ToString() };
                return Stopped() ? (stale with { AutoTrial = report }, null) : (null, report);
            }

            // Start independent of the original pads. Only adjacent windows
            // at this exact pair may supply complementary voice partitions.
            var history = new DiversitySnrEstimator.VoiceEvidenceHistory();
            var capture = baselineCapture.RestartIndependent();
            DiversitySnrEstimator.Estimate? voice = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
                bool stopped = Stopped();
                if (stopped || readiness != DiversityAttenuationTrialReadiness.Ready)
                {
                    report = report with { Reason = readiness == DiversityAttenuationTrialReadiness.Ready ? "ContextChanged" : readiness.ToString() };
                    if (stopped) return (stale with { AutoTrial = report }, null);
                    return (null, report);
                }
                if (attempt > 1)
                {
                    if (!await enabled(token)) return (DisableAutoDiversity(), null);
                    capture = capture.NextWindow();
                }
                DiversitySnrEstimator.VoiceRejection rejection = default;
                report = report with { Captures = attempt, Reason = "waiting-for-speech" };
                DiversityVoiceWeightScore? finalist = null;
                var measured = await CaptureDiversityEstimateAsync(DiversitySnrAction.Optimize, sampleRate,
                    low, high, expected, null, null, token, speechBand: speechBand, useAdjacentNoise: true, adaptiveBands: true,
                    preparedCapture: capture, voiceHistory: history, reportVoiceRejection: value => rejection = value,
                    autoNull: new(shiftHz, value => trialNull = value),
                    reportWeight: score => { if (score.Stage is "held-out" or "noise-reference-held-out") finalist = score; });
                if (measured.Failure is { } failure)
                {
                    if (ReferenceEquals(failure, PairedInputGap))
                    {
                        history.Clear();
                        report = report with { Reason = "paired-input-gap" };
                        continue;
                    }
                    report = report with { Reason = failure.Outcome };
                    return (failure with { AutoTrial = report }, null);
                }
                voice = measured.Estimate;
                if (voice is null || !TryGetAutoTransfer(voice, out double phase, out double ratio))
                {
                    report = report with { Reason = voice is null ? VoiceGate(rejection) : "single-antenna" };
                    voice = null;
                    continue;
                }
                if (baseline.VoicePrimaryRx != voice.VoicePrimaryRx
                    || !SameInputTransfer(baselinePhase, baselineRatio, original, phase, ratio, pair))
                {
                    Volatile.Write(ref _diversityImpulseFit, null);
                    report = report with { Reason = baseline.VoicePrimaryRx.HasValue ? "noise-reference-changed" : "voice-changed" };
                    return (null, report);
                }
                // Keep the exact trained finalist for diagnostics even when it
                // failed validation. Never use this diagnostic to select a mix.
                if (voice.HeldOutCandidateDb is null && finalist is { CombinedSnrDb: not null } rejected)
                {
                    report = report with { Outcome = "no-improvement", Gain = rejected.Gain, PhaseDeg = rejected.PhaseDeg,
                        SnrDb = rejected.CombinedSnrDb, BetterAntennaDb = rejected.BetterAntennaSnrDb, Reason = rejected.Outcome };
                    return (null, report);
                }
                break;
            }
            if (voice is null) return (null, report);
            report = report with { Outcome = "no-improvement", Gain = voice.Gain, PhaseDeg = voice.PhaseDeg,
                SnrDb = voice.HeldOutCandidateDb ?? voice.HeldOutCombinedDb, BetterAntennaDb = voice.HeldOutBestSoloDb,
                Reason = voice.HeldOutCandidateDb.HasValue ? "validation" : "current-mix" };
            if (!ConfirmsAutoTrial(expected, baseline, voice, original, pair)) return (null, report);
            if (!await enabled(token))
            {
                report = report with { Outcome = "stale" };
                return (DisableAutoDiversity() with { AutoTrial = report }, null);
            }
            lock (_diversityComparisonGate)
            {
                token.ThrowIfCancellationRequested();
                if (Stopped())
                {
                    report = report with { Outcome = "stale", Reason = "ContextChanged" };
                    return (stale with { AutoTrial = report }, null);
                }
                if (!_radio.TryApplyDiversityOptimization(expected, voice.Gain, voice.PhaseDeg, trial))
                {
                    readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
                    report = report with { Outcome = "unverified", Reason = readiness == DiversityAttenuationTrialReadiness.Ready
                        ? "commit-unconfirmed" : readiness.ToString() };
                    return Stopped() ? (stale with { AutoTrial = report }, null) : (null, report);
                }
                Volatile.Write(ref _diversityAutoSelection, null);
                UpdateImpulseFit(expected, generation, voice, sampleRate, pair, adaptive: true);
                Volatile.Write(ref _diversityFitResumeAt, 0);
                var plan = ActiveBandPlan();
                double? actual = plan?.CombinedSnrDb ?? voice.HeldOutCandidateDb;
                double? first = plan?.HeldOutAntenna1SnrDb ?? MeasuredSolo(voice, 0);
                double? second = plan?.HeldOutAntenna2SnrDb ?? MeasuredSolo(voice, 1);
                double? better = first.HasValue && second.HasValue ? Math.Max(first.Value, second.Value) : first ?? second;
                report = report with { Outcome = "applied", Reason = null, SnrDb = actual, BetterAntennaDb = better };
                var result = new DiversitySnrResult("applied", "Auto Diversity verified a better voice mix with new ADC attenuation.",
                    _radio.Snapshot(), first, second, actual, incumbentSnr, actual,
                    actual - incumbentSnr, PreviousGain: expected.Config.Gain, PreviousPhaseDeg: expected.Config.PhaseDeg,
                    PreviousAdc0AttenuationDb: original.Adc0, PreviousAdc1AttenuationDb: original.Adc1,
                    Adc0AttenuationDb: pair.Adc0, Adc1AttenuationDb: pair.Adc1, UsedVoice: true,
                    VoiceNoiseReductionDb: actual - better,
                    VoicePower: plan is null ? voice.VoicePower?.Describe(expected.Config.ReferenceRx, voice.Gain, voice.PhaseDeg) : null,
                    NoiseSample: DiversityNoiseSample.From(voice, center), AdaptiveBands: plan?.Bands.Length,
                    AutoTrial: report);
                return (result with { AutoNull = trialNull?.ForResult(voice, result) }, null);
            }
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            if (Stopped())
            {
                if (report is not null) report = report with { Reason = "ContextChanged" };
                return (stale with { AutoTrial = report }, null);
            }
            if (report is not null) report = report with { Reason = "timeout" };
            return (null, report);
        }
        finally
        {
            var restored = _radio.EndDiversityAttenuationTrial(trial);
            if (Volatile.Read(ref _diversityFitResumeAt) == long.MaxValue)
            {
                if (!restored || Stopped()) Volatile.Write(ref _diversityImpulseFit, null);
                Volatile.Write(ref _diversityFitResumeAt, Environment.TickCount64 + RadioService.DiversityTrialSettleMs);
            }
            lock (_diversityComparisonGate) _diversityTrackingTrial = null;
            if (report is not null)
                _log.LogInformation("dsp.diversity.auto adc0={Adc0} adc1={Adc1} outcome={Outcome} gain={Gain} phase={Phase} heldOutSnrDb={Snr} betterAntennaDb={Solo} captures={Captures} reason={Reason}",
                    report.Adc0Db, report.Adc1Db, report.Outcome, report.Gain, report.PhaseDeg, report.SnrDb, report.BetterAntennaDb, report.Captures, report.Reason);
        }
    }

    private static double? MeasuredSolo(DiversitySnrEstimator.Estimate estimate, int physical) =>
        estimate.VoicePrimaryRx is int primary && primary != physical ? null : estimate.VoicePower?.AntennaSnr(physical);

    private static bool ConfirmsAutoTrial(DiversityMeasurementContext context, DiversitySnrEstimator.Estimate baseline,
        DiversitySnrEstimator.Estimate voice, DiversityAttenuationPair original, DiversityAttenuationPair pair)
    {
        // Use both partitions, including speech-level compensation on the same
        // held-out phrase. Louder syllables and extra pad loss earn no credit.
        static double Best(DiversitySnrEstimator.Estimate e) => Math.Max(BestMeasuredSnr(e),
            Math.Max(e.Antenna1Db ?? double.NegativeInfinity, e.Antenna2Db ?? double.NegativeInfinity));
        double held = Math.Max(BestMeasuredHeldOutSnr(baseline), Math.Max(
            baseline.HeldOutBestSoloDb ?? double.PositiveInfinity, baseline.AdaptivePlan?.CombinedSnrDb ?? double.NegativeInfinity));
        held = Math.Max(held, baseline.HeldOutIncumbentBandDb ?? double.NegativeInfinity);
        return voice.CandidateDb >= Best(baseline) + 0.75
            && voice.HeldOutCandidateDb >= Math.Max(held, voice.HeldOutBestSoloDb ?? double.PositiveInfinity) + 0.75
            && DiversitySnrEstimator.ConfirmsQuieterAttenuation(baseline, voice, context.Config, original, pair);
    }
}
