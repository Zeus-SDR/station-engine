// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using Zeus.Contracts;
using Zeus.Dsp.Wdsp;

namespace Zeus.Server;

internal sealed record DiversitySnrResult(string Outcome, string Message, StateDto? State = null,
    double? Antenna1SnrDb = null, double? Antenna2SnrDb = null, double? CombinedSnrDb = null,
    double? BaselineSnrDb = null, double? OptimizedSnrDb = null, double? EstimatedImprovementDb = null,
    double? PreviousGain = null, double? PreviousPhaseDeg = null,
    long? CarrierHz = null, int? ComparisonAntenna = null,
    int? PreviousAdc0AttenuationDb = null, int? PreviousAdc1AttenuationDb = null,
    int? Adc0AttenuationDb = null, int? Adc1AttenuationDb = null,
    double? CarrierSuppressionDb = null, double? PassbandNoiseReductionDb = null,
    bool UsedPassbandFallback = false, bool UsedVoice = false,
    double? RangeSuppressionDb = null, long? RangeLowHz = null, long? RangeHighHz = null, double? VoiceNoiseReductionDb = null,
    DiversityVoicePower? VoicePower = null, DiversityNoiseSample? NoiseSample = null, DiversityRfSweepReport? Sweep = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    int? ListeningAntenna = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? AdaptiveBands = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DiversityAutoTrial? AutoTrial = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool AutoDiversityDisabled = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DiversityAutoNullReport? AutoNull = null);

internal sealed record DiversityNoiseSample(string Source, long? LowHz, long? HighHz,
    double? Antenna2VoiceChangeDb, double? Antenna2NoiseChangeDb)
{
    internal static DiversityNoiseSample? From(DiversitySnrEstimator.Estimate estimate, long center)
    {
        if (estimate.NoiseFitSource is not { } source) return null;
        // The incoming DDC IQ has the opposite frequency sign to the RF display.
        return new(source, center - estimate.NoiseFitHighHz, center - estimate.NoiseFitLowHz,
            estimate.NoiseFitAdc1VoiceDeltaDb, estimate.NoiseFitAdc1NoiseDeltaDb);
    }

    internal string Describe()
    {
        string where = Source == "wdsp-passband" ? "WDSP found shared interference inside the receive passband."
            : Source == "wdsp" ? "WDSP sampled shared noise outside the receive passband."
            : Source == "adjacent" && LowHz is long low && HighHz is long high
            ? FormattableString.Invariant($"Sampled background at {low / 1e6:F6}–{high / 1e6:F6} MHz.")
            : "Sampled background between words in RX1.";
        if (Antenna2VoiceChangeDb is not double voice || Antenna2NoiseChangeDb is not double noise) return where;
        return where + FormattableString.Invariant($" Before level matching, noise {noise:+0.0;-0.0;0.0} dB and voice {voice:+0.0;-0.0;0.0} dB vs Antenna 2.");
    }
}

internal sealed record DiversityVoicePower(int BetterAntenna, double? QuietCoherenceSquared, double? WantedChangeDb,
    double? NoiseChangeDb, DiversityVoiceNullProbe? NoiseOnlyProbe);
internal sealed record DiversityVoiceNullProbe(double Gain, double PhaseDeg, double? WantedChangeDb, double? NoiseChangeDb);

internal sealed record DiversityCarrierRequest(long? CarrierHz, int? CarrierToleranceHz,
    bool OptimizeAttenuation = false, bool Voice = false, bool ReduceNoiseFloor = false, bool AutoSelectAntenna = false,
    bool AutoDiversity = false);
internal sealed record DiversityCompareRequest(int? Antenna);
internal sealed record DiversityCompareResult(int? Antenna, int? ExpiresInMs = null);

public partial class DspPipelineService
{
    private const int DiversityComparisonTimeoutMs = 30_000;
    private static readonly TimeSpan VoiceBaselineListenTime = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan VoiceRfSearchTime = TimeSpan.FromSeconds(32);
    // Physical levels need fresh peak telemetry. Only shortlisted combinations wait for speech.
    private static readonly TimeSpan VoiceRfSweepTime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan VoiceRfCandidateListenTime = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan VoiceRfConfirmationListenTime = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan VoiceReadoutInterval = TimeSpan.FromSeconds(7);
    private long? _lastVoiceReadoutStarted;
    private int _diversitySnrRequestActive;
    private readonly object _diversityComparisonGate = new();
    private bool _diversityNullInProgress;
    private sealed record DiversityComparison(int Antenna, long EndsAtMs, DiversityMeasurementContext Context);
    private DiversityComparison? _diversityComparison;
    private DiversityComparison? _diversityAutoSelection;
    private DiversityImpulseFit? _diversityImpulseFit;
    private long _divImpulseMonitoredFrames, _divProtectedAdc0Samples, _divProtectedAdc1Samples;
    private long _diversityTrackingGeneration;
    private CancellationTokenSource? _diversityTrackingTrial;
    private sealed record AutoNullRequest(long ShiftHz, Action<DiversityAutoNullReport> Report);
    private sealed record ActiveDiversitySnrCapture(DiversitySnrCapture Capture, DiversityMeasurementContext Context,
        DiversitySnrCapture.TrainNull? TrainNull);
    private ActiveDiversitySnrCapture? _diversitySnrCapture;
    internal string? DiversityTraceDirectory { get; set; }

    internal Task<DiversitySnrResult> MeasureDiversitySnrAsync(DiversitySnrAction action,
        CancellationToken token, long? carrierHz = null, int? carrierToleranceHz = null, bool optimizeAttenuation = false, bool searchPassband = false,
        bool voice = false, bool allowAntennaFallback = true, int? expectedReferenceRx = null, bool reduceNoiseFloor = false,
        bool autoSelectAntenna = false,
        Func<CancellationToken, Task<bool>>? adaptiveDiversity = null, bool autoDiversity = false)
    {
        Task<DiversitySnrResult> Run(VoiceMeasurement? shared) =>
            MeasureDiversitySnrCoreAsync(action, token, carrierHz, carrierToleranceHz, optimizeAttenuation,
                searchPassband, voice, allowAntennaFallback, expectedReferenceRx, reduceNoiseFloor,
                autoSelectAntenna, adaptiveDiversity, autoDiversity, shared);
        return voice && carrierHz is null && !searchPassband && action is DiversitySnrAction.Measure or DiversitySnrAction.Optimize
            ? ShareVoiceMeasurementAsync(action == DiversitySnrAction.Measure, Run, token)
            : Run(null);
    }

    private async Task<DiversitySnrResult> MeasureDiversitySnrCoreAsync(DiversitySnrAction action,
        CancellationToken token, long? carrierHz, int? carrierToleranceHz, bool optimizeAttenuation, bool searchPassband,
        bool voice, bool allowAntennaFallback, int? expectedReferenceRx, bool reduceNoiseFloor, bool autoSelectAntenna,
        Func<CancellationToken, Task<bool>>? adaptiveDiversity, bool autoDiversity, VoiceMeasurement? shared)
    {
        bool trackingVoice = voice && action == DiversitySnrAction.Optimize && !optimizeAttenuation && !allowAntennaFallback && !reduceNoiseFloor;
        bool voiceRequest = voice && action == DiversitySnrAction.Optimize && carrierHz is null;
        bool autoListening = autoSelectAntenna && voiceRequest && (trackingVoice || allowAntennaFallback);
        bool useAntennaFallback = allowAntennaFallback && voiceRequest && !autoListening;
        long generation = Interlocked.Read(ref _diversityTrackingGeneration);
        DiversitySnrResult Status(string outcome, string message) =>
            new(outcome, message, ComparisonAntenna: ReportedDiversityComparisonAntenna(), ListeningAntenna: ReportedListeningAntenna());
        DiversitySnrResult Comparing() => Status("busy", "Voice tracking is paused during antenna comparison.");
        DiversitySnrResult Overloaded() => Status("unavailable",
            "An ADC is overloading. Enable Auto-ATT or add input attenuation, then try again.");
        if (autoDiversity && (!autoListening || !trackingVoice))
            return Status("unavailable", "Auto Diversity requires unpinned SSB voice tracking.");
        if (Interlocked.Exchange(ref _diversitySnrRequestActive, 1) != 0)
            return Status("busy", "A diversity SNR measurement is already in progress.");

        DiversityRfSweepReport? sweepReport = null;
        DiversityVoiceTrace? trace = null;
        try
        {
            var (state, expected) = _radio.SnapshotDiversityMeasurement();
            if (shared is not null && (shared.Context != expected || shared.Generation != generation))
                return Status("stale", "Reception changed while waiting for the voice measurement.");
            if (!expected.CanMeasure)
                return Status("unavailable", "Enable RX Diversity on a supported radio while receiving.");
            if ((trackingVoice || autoListening) && ReportedDiversityComparisonAntenna().HasValue) return Comparing();
            if (action != DiversitySnrAction.Measure && (!autoListening || !trackingVoice))
            {
                Volatile.Write(ref _diversityAutoSelection, null);
                Volatile.Write(ref _diversityImpulseFit, null);
            }
            bool applying = action != DiversitySnrAction.Measure;
            if (applying && _radio.DiversityMeasurementInputOverloaded(expected))
                return Overloaded();
            if (action == DiversitySnrAction.NullCarrier && carrierHz is null or <= 0)
                return Status("unavailable", "Select the unwanted steady carrier on the spectrum before nulling.");
            if (expected.Config.Output != DiversityOutput.Combined)
            {
                if (action == DiversitySnrAction.Optimize)
                    return Status("unavailable", "Select the combined diversity output before optimizing.");
                if (action == DiversitySnrAction.NullCarrier)
                    return Status("unavailable", "Select the combined diversity output before nulling a carrier.");
            }
            if (action == DiversitySnrAction.NullCarrier)
            {
                lock (_diversityComparisonGate)
                {
                    if (ReportedDiversityComparisonAntenna().HasValue)
                        return Status("unavailable", "End the antenna comparison before nulling a carrier.");
                    _diversityNullInProgress = true;
                }
            }

            var mode = RadioService.EffectiveEngineMode(state.Mode, state.VfoHz, state.FreeDvForcesUsb);
            var (low, high) = RawDiversityPassbandHz(state, mode);
            long center = DiversityRfCenterHz(state);
            double? targetOffset = carrierHz is long selected ? (double)center - selected : null;
            if (carrierHz <= 0 || targetOffset < low || targetOffset > high)
                return Status("unavailable", "Select a carrier inside the current receive passband.");

            int windowSize = DiversitySnrCapture.WindowSizeFor(state.SampleRate, high - low);
            if ((high - low) * (double)windowSize / state.SampleRate < DiversitySnrEstimator.MinimumPassbandBins)
                return Status("insufficient-signal", "Use a wider receive passband to separate the tone from nearby noise.");
            bool canMeasureVoice = carrierHz is null && state.Mode is RxMode.LSB or RxMode.USB
                && (action == DiversitySnrAction.Optimize || (action == DiversitySnrAction.Measure && !searchPassband));
            if (voice && !canMeasureVoice)
                return Status("unavailable", "Voice optimization needs USB or LSB with no selected carrier.");
            // A product lookup may overlap a retune, manual edit or Stop. Use
            // the generation and radio snapshot from before that lookup.
            bool adaptive = autoListening && trackingVoice && adaptiveDiversity is not null
                && await adaptiveDiversity(token);
            if (autoDiversity && !adaptive) return DisableAutoDiversity();
            if (autoListening && trackingVoice)
            {
                token.ThrowIfCancellationRequested();
                if (generation != Interlocked.Read(ref _diversityTrackingGeneration)
                    || !_radio.DiversityMeasurementIsCurrent(expected))
                    return Status("stale", "Reception changed before automatic tracking could start.");
                if (ReportedDiversityComparisonAntenna().HasValue) return Comparing();
                if (!adaptive && Volatile.Read(ref _diversityImpulseFit) is { Adaptive: true } prior)
                    Interlocked.CompareExchange(ref _diversityImpulseFit, prior.Guard.LimitOnly ? null
                        : prior with { Session = null, Plan = null, Adaptive = false }, prior);
                lock (_diversityComparisonGate)
                    UpdateListeningAntenna(expected, generation, null);
            }
            if (autoListening && expectedReferenceRx.HasValue && expectedReferenceRx != expected.Config.ReferenceRx)
                return Status("stale", "The diversity reference changed before optimization.");
            var speechBand = RawDiversityBandHz(state, RadioService.SignedFilterForMode(mode, 300, 2700));

            List<DiversitySnrEstimator.VoiceRejection>? rejectedVoiceCaptures = null;
            DiversitySnrCapture? autoBaselineCapture = null;
            DiversityAutoNullReport? nullReport = null;
            var captured = voice ? await CaptureVoiceAsync()
                : await CaptureDiversityEstimateAsync(action, state.SampleRate, low, high,
                    expected, targetOffset, carrierToleranceHz, token, searchPassband: searchPassband);
            if (action == DiversitySnrAction.Measure && searchPassband && targetOffset.HasValue
                && captured.Estimate is { } discovered)
            {
                // A click may find one isolated peak anywhere inside the filter.
                // Confirm that same sub-bin frequency on fresh IQ before pinning it.
                double binHz = (double)state.SampleRate / windowSize;
                var confirmation = await CaptureDiversityEstimateAsync(action, state.SampleRate, low, high,
                    expected, discovered.CarrierOffsetHz, (int)Math.Ceiling(binHz), token);
                if (confirmation.Failure is { } failed) return failed;
                if (confirmation.Estimate is not { } stable || Math.Abs(stable.CarrierOffsetHz - discovered.CarrierOffsetHz) > binHz)
                    return Status("insufficient-signal", "The picked carrier did not persist at the same frequency on a second sample.");
                captured = (stable with { UsedPassbandFallback = discovered.UsedPassbandFallback }, null);
            }
            if (captured is { Estimate: null, Failure: null } && canMeasureVoice && !voice)
            {
                voice = true;
                captured = await CaptureVoiceAsync();
            }
            async Task<(DiversitySnrEstimator.Estimate? Estimate, DiversitySnrResult? Failure)> CaptureVoiceAsync()
            {
                if (action == DiversitySnrAction.Measure)
                {
                    // Space both explicit and fallback voice readouts across all windows.
                    if (_lastVoiceReadoutStarted is { } lastReadout && Stopwatch.GetElapsedTime(lastReadout) < VoiceReadoutInterval)
                        return (null, Status("stale", "Waiting for the next voice SNR measurement."));
                    _lastVoiceReadoutStarted = Stopwatch.GetTimestamp();
                }
                bool manual = action == DiversitySnrAction.Optimize && !trackingVoice;
                var baselinePair = new DiversityAttenuationPair(expected.Adc0Attenuation, expected.Adc1Attenuation);
                if (manual && reduceNoiseFloor && optimizeAttenuation)
                {
                    sweepReport = new();
                    trace = new(sweepReport, _log, DiversityTraceDirectory);
                }
                // Keep listening through a short pause without yielding the next
                // syllable to a meter. Never carry evidence across RF settings.
                if (manual || autoDiversity) rejectedVoiceCaptures = [];
                var history = rejectedVoiceCaptures is null ? null : new DiversitySnrEstimator.VoiceEvidenceHistory();
                DiversitySnrEstimator.VoiceRejection rejection = default;
                Action<DiversitySnrEstimator.VoiceRejection>? reportRejection =
                    manual || autoListening ? value => rejection = value : null;
                using var listening = manual ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
                listening?.CancelAfter(VoiceBaselineListenTime);
                var captureToken = listening?.Token ?? token;
                var capture = shared?.Capture ?? new DiversitySnrCapture(state.SampleRate, high - low, DiversitySnrCapture.VoiceWindowCount);
                if (shared is not null && action == DiversitySnrAction.Measure) shared.Capture = capture;
                if (autoDiversity) autoBaselineCapture = capture;
                // Bound both elapsed time and analyzed IQ. A fast replay can
                // deliver a whole window faster than the radio's sample clock.
                int captureLimit = manual ? (int)Math.Ceiling(VoiceBaselineListenTime.TotalSeconds
                    * state.SampleRate / (capture.WindowSize * DiversitySnrCapture.VoiceWindowCount)) : autoDiversity ? 3 : 1;
                try
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        captureToken.ThrowIfCancellationRequested();
                        if (autoDiversity && attempt > 1)
                        {
                            if (generation != Interlocked.Read(ref _diversityTrackingGeneration)
                                || !_radio.DiversityMeasurementIsCurrent(expected))
                                return (null, Status("stale", "Reception changed while waiting for speech."));
                            if (!await adaptiveDiversity!(captureToken)) return (null, DisableAutoDiversity());
                            autoBaselineCapture = capture;
                        }
                        rejection = default;
                        using var record = trace is null ? null : new DiversityVoiceTrace.Capture(trace, baselinePair, "baseline", attempt,
                            expected.Config.ReferenceRx, capture, token, captureToken);
                        var measurement = await CaptureDiversityEstimateAsync(action, state.SampleRate, low, high,
                            expected, null, null, captureToken, speechBand: speechBand, preparedCapture: capture, reportVoiceRejection: reportRejection,
                            voiceHistory: history, useAdjacentNoise: trackingVoice || (manual && reduceNoiseFloor), adaptiveBands: adaptive,
                            incumbentBands: adaptive && Volatile.Read(ref _diversityImpulseFit) is { } audible
                                && audible.Context == expected && ActiveBandPlan() == audible.Plan ? audible.Plan : null,
                            autoNull: autoDiversity ? new(DiversityShiftHz(state), value => nullReport = value) : null,
                            reportWeight: record is null ? null : record.Weight);
                        if (record is not null) record.Outcome = measurement.Failure?.Message ?? (measurement.Estimate is null
                            ? VoiceGate(rejection) : measurement.Estimate.VoicePrimaryRx.HasValue ? "single-observed" : "baseline-voice");
                        // A pause gives no new information. Conflicting phase
                        // or background evidence invalidates the previous path.
                        bool gap = ReferenceEquals(measurement.Failure, PairedInputGap);
                        if (autoListening && trackingVoice && (measurement.Failure is not null && !gap
                            || rejection.Gate is "PhaseDisagreement" or "ChangingBackground"))
                            Volatile.Write(ref _diversityImpulseFit, null);
                        if (adaptive && measurement is { Estimate: null, Failure: null })
                        {
                            // An inconclusive speech capture cannot calibrate a
                            // substitute antenna. It can still support limiting.
                            lock (_diversityComparisonGate)
                            {
                                captureToken.ThrowIfCancellationRequested();
                                if (!ReportedDiversityComparisonAntenna().HasValue)
                                    MonitorUncalibratedCrashes(expected, generation, state.SampleRate);
                            }
                        }
                        if (history?.JoinedCaptures == true && measurement.Estimate is not null)
                            _log.LogInformation("dsp.diversity.voice-baseline verified adjacent captures ending on attempt={Attempt}", attempt);
                        if (gap && attempt < captureLimit)
                        {
                            history?.Clear();
                            capture = capture.RestartIndependent();
                            continue;
                        }
                        if (rejectedVoiceCaptures is null || measurement.Estimate is not null || measurement.Failure is not null) return measurement;

                        rejectedVoiceCaptures.Add(rejection);
                        bool retrying = attempt < captureLimit;
                        _log.LogInformation("dsp.diversity.voice-baseline attempt={Attempt} gate={Gate} training={Training} validation={Validation} retrying={Retrying}",
                            attempt, rejection.Gate, rejection.Training, rejection.Validation, retrying);
                        if (!retrying) return measurement;
                        capture = capture.NextWindow();
                    }
                }
                catch (OperationCanceledException) when (listening?.IsCancellationRequested == true && !token.IsCancellationRequested)
                {
                    return (null, null);
                }
            }

            if (captured.Failure is { } failure)
                return failure with { ComparisonAntenna = ReportedDiversityComparisonAntenna(), Sweep = sweepReport,
                    ListeningAntenna = ReportedListeningAntenna() };
            var estimate = captured.Estimate;
            if (estimate is null)
                return Status("insufficient-signal", voice
                    ? trackingVoice || action == DiversitySnrAction.Measure
                        ? "Listening for speech and a quiet gap to compare voice SNR."
                        : ExplainRepeatedVoiceRejection(rejectedVoiceCaptures) ?? "Could not verify a better mix from these samples. Try the next phrase and pause, or select the interference with Null."
                    : carrierHz.HasValue
                        ? "No unique steady carrier was detected at the selected frequency."
                    : "Tune a steady, narrow signal into the receive passband.") with { Sweep = sweepReport, AutoNull = nullReport };
            long? measuredCarrierHz = voice ? null : center - (long)Math.Round(estimate.CarrierOffsetHz);
            bool canCompareRf = estimate.VoicePrimaryRx is null || TryGetNoiseReferenceTransfer(estimate, out _, out _);
            if (sweepReport is not null && !canCompareRf)
                sweepReport.StoppedReason = "The other antenna supplied too little stable shared noise for an attenuation trial.";

            if (optimizeAttenuation && canCompareRf && action is DiversitySnrAction.Optimize or DiversitySnrAction.NullCarrier)
            {
                var (result, restoredBaseline) = await SearchDiversityAttenuationAsync(action, state.SampleRate,
                    low, high, expected, estimate, center, measuredCarrierHz, token, voice ? speechBand : null, reduceNoiseFloor,
                    sweepReport, trace, autoListening ? generation : null);
                if (result is not null) return sweepReport?.Attach(result) ?? result;
                if (restoredBaseline is not null)
                {
                    estimate = restoredBaseline;
                    if (!voice) measuredCarrierHz = center - (long)Math.Round(estimate.CarrierOffsetHz);
                }
            }
            if (voice)
            {
                if (action == DiversitySnrAction.Measure)
                    return new("measured", "SNR estimated from voice in the receive passband.",
                        Antenna1SnrDb: estimate.Antenna1Db, Antenna2SnrDb: estimate.Antenna2Db, CombinedSnrDb: estimate.CombinedDb,
                        ComparisonAntenna: ReportedDiversityComparisonAntenna(), ListeningAntenna: ReportedListeningAntenna(), UsedVoice: true,
                        VoicePower: estimate.VoicePower?.Describe(expected.Config.ReferenceRx, expected.Config.Gain, expected.Config.PhaseDeg));
                if (trackingVoice || autoListening)
                {
                    DiversityAutoTrial? report = null;
                    if (autoDiversity)
                    {
                        var probe = await ProbeAutoDiversityAsync(expected, estimate, generation, state.SampleRate,
                            low, high, speechBand, center, DiversityShiftHz(state), autoBaselineCapture!, adaptiveDiversity!, token);
                        if (probe.Result is { } terminal) return terminal;
                        report = probe.Report;
                        if (report is not null && !await adaptiveDiversity!(token)) return DisableAutoDiversity();
                        // A fade or different speaker invalidates the pre-trial
                        // digital fit as well as the proposed RF settings.
                        if (report is { Outcome: "unverified" })
                            return Status("stale", "Waiting for another voice sample at the saved ADC settings.")
                                with { AutoTrial = report, UsedVoice = true, AutoNull = nullReport };
                    }
                    lock (_diversityComparisonGate)
                    {
                        if (ReportedDiversityComparisonAntenna().HasValue) return Comparing();
                        token.ThrowIfCancellationRequested();
                        if (generation != Interlocked.Read(ref _diversityTrackingGeneration)
                            || (expectedReferenceRx.HasValue && expectedReferenceRx != expected.Config.ReferenceRx))
                            return Status("stale", "Voice tracking stopped or the reference changed.");
                        var listeningResult = ApplyDiversityVoiceEstimate(estimate, expected, false, center, token, reduceNoiseFloor);
                        if (autoListening)
                        {
                            if (listeningResult.Outcome == "applied")
                                Volatile.Write(ref _diversityAutoSelection, null);
                            else if (listeningResult.Outcome == "no-improvement")
                                UpdateListeningAntenna(expected, generation, estimate.ListeningDecision);
                            if (listeningResult.Outcome is "applied" or "no-improvement")
                                UpdateImpulseFit(expected, generation, estimate, state.SampleRate, adaptive: adaptive);
                            if (adaptive && estimate.AdaptivePlan is { HeldOutAntenna1SnrDb: double soloA,
                                HeldOutAntenna2SnrDb: double soloB } plan && ActiveBandPlan() == plan)
                            {
                                listeningResult = listeningResult with
                                {
                                    Outcome = estimate.RetainedBandPlan ? "no-improvement" : "applied",
                                    Message = estimate.RetainedBandPlan ? "Kept the current adaptive filter after comparing it on the same voice."
                                        : $"Adaptive diversity reduced estimated noise by {plan.NoiseReductionDb:F1} dB compared with the broadband mix.",
                                    Antenna1SnrDb = plan.HeldOutAntenna1SnrDb, Antenna2SnrDb = plan.HeldOutAntenna2SnrDb,
                                    CombinedSnrDb = plan.CombinedSnrDb, OptimizedSnrDb = estimate.RetainedBandPlan ? null : plan.CombinedSnrDb,
                                    BaselineSnrDb = estimate.HeldOutIncumbentBandDb ?? plan.CombinedSnrDb - plan.SnrImprovementDb,
                                    EstimatedImprovementDb = estimate.RetainedBandPlan ? null
                                        : estimate.HeldOutIncumbentBandDb is double old ? plan.CombinedSnrDb - old : plan.SnrImprovementDb,
                                    VoiceNoiseReductionDb = plan.CombinedSnrDb - Math.Max(soloA, soloB),
                                    AdaptiveBands = plan.Bands.Length, VoicePower = null, ListeningAntenna = null
                                };
                            }
                            else if (listeningResult.Outcome is "applied" or "no-improvement"
                                && estimate.ScalarOverBands is { } scalar && estimate.HeldOutIncumbentBandDb is double bandSnr
                                && ActiveBandPlan() is null && ReportedListeningAntenna() is null)
                            {
                                listeningResult = listeningResult with { Outcome = "applied",
                                    Message = "Switched to the broadband mix after it beat the adaptive filter and both antennas.",
                                    CombinedSnrDb = scalar.CombinedDb, OptimizedSnrDb = scalar.CombinedDb,
                                    BaselineSnrDb = bandSnr, EstimatedImprovementDb = scalar.CombinedDb - bandSnr,
                                    Antenna1SnrDb = scalar.Antenna1Db, Antenna2SnrDb = scalar.Antenna2Db,
                                    VoiceNoiseReductionDb = scalar.CombinedDb - Math.Max(scalar.Antenna1Db, scalar.Antenna2Db) };
                            }
                            else if (ReportedListeningAntenna() is int solo)
                                listeningResult = listeningResult with
                                {
                                    ListeningAntenna = solo,
                                    Message = listeningResult.Outcome == "no-improvement" ? "Kept the saved mix." : listeningResult.Message
                                };
                        }
                        trace?.Write(new(expected.Adc0Attenuation, expected.Adc1Attenuation), "original-pair", 0,
                            expected.Config.ReferenceRx, "decision", listeningResult.Outcome);
                        if (nullReport is not null)
                            listeningResult = listeningResult with { AutoNull = nullReport.ForResult(estimate, listeningResult) };
                        if (report is not null) listeningResult = listeningResult with { AutoTrial = report };
                        return sweepReport?.Attach(listeningResult) ?? listeningResult;
                    }
                }
                bool referenceMatches = expectedReferenceRx is null || expectedReferenceRx == expected.Config.ReferenceRx;
                var result = ApplyDiversityVoiceEstimate(estimate, expected, useAntennaFallback && referenceMatches, center, token, reduceNoiseFloor);
                trace?.Write(new(expected.Adc0Attenuation, expected.Adc1Attenuation), "original-pair", 0,
                    expected.Config.ReferenceRx, "decision", result.Outcome);
                return sweepReport?.Attach(result) ?? result;
            }

            if (action == DiversitySnrAction.NullCarrier)
            {
                if (estimate.CarrierSuppressionDb is not double suppression)
                    return new("no-improvement", optimizeAttenuation
                        ? "Kept the ADC baselines, gain, and phase because no safe settings improved the carrier null."
                        : "No tested null suppressed this carrier beyond the current mix and either antenna alone.",
                        Antenna1SnrDb: estimate.Antenna1Db, Antenna2SnrDb: estimate.Antenna2Db,
                        CombinedSnrDb: estimate.CombinedDb, CarrierHz: measuredCarrierHz);
                token.ThrowIfCancellationRequested();
                if (!_radio.TryApplyDiversityOptimization(expected, estimate.Gain, estimate.PhaseDeg))
                    return _radio.DiversityMeasurementInputOverloaded(expected) ? Overloaded()
                        : Status("stale", "Reception changed before the carrier null could be applied.");

                return new("applied", optimizeAttenuation
                    ? "Suppressed the selected carrier with gain and phase. Kept the ADC baselines because no safe RF improvement was verified."
                    : "Suppressed the selected carrier with the measured diversity null.",
                    _radio.Snapshot(), estimate.Antenna1Db, estimate.Antenna2Db, estimate.NullCombinedDb,
                    estimate.CombinedDb, PreviousGain: expected.Config.Gain, PreviousPhaseDeg: expected.Config.PhaseDeg,
                    CarrierHz: measuredCarrierHz, CarrierSuppressionDb: suppression);
            }

            if (action == DiversitySnrAction.MatchAmplitude)
            {
                if (estimate.MatchedGain is not double gain)
                    return Status("insufficient-signal", "The signal level on both antennas must be stable and strong enough to match.");
                if (gain > 5)
                    return Status("unavailable", "The required gain exceeds the adjustment range. Try the other reference antenna.");
                if (Math.Abs(gain - expected.Config.Gain) < 0.005)
                    return Status("no-improvement", "The antenna signal amplitudes already match.");
                token.ThrowIfCancellationRequested();
                if (!_radio.TryApplyDiversityOptimization(expected, gain, expected.Config.PhaseDeg))
                    return _radio.DiversityMeasurementInputOverloaded(expected) ? Overloaded()
                        : Status("stale", "Reception changed before the gain could be applied.");
                return new DiversitySnrResult("applied", "Matched the antenna amplitudes for the steady signal.",
                    _radio.Snapshot(), estimate.Antenna1Db, estimate.Antenna2Db, estimate.MatchedSnrDb, estimate.CombinedDb,
                    PreviousGain: expected.Config.Gain, PreviousPhaseDeg: expected.Config.PhaseDeg,
                    CarrierHz: measuredCarrierHz, ComparisonAntenna: ReportedDiversityComparisonAntenna());
            }

            double? optimized = estimate.CandidateDb;
            var (outcome, message) = action == DiversitySnrAction.Optimize
                ? ("no-improvement", optimizeAttenuation
                    ? "Kept the ADC baselines, gain, and phase because no safe settings improved the measured SNR."
                    : "No tested gain and phase improved on both the current mix and the better antenna.")
                : ("measured", "SNR estimated from the steady signal in the passband.");
            if (action == DiversitySnrAction.Optimize && carrierHz.HasValue && !optimized.HasValue
                && !estimate.HasReliableCarrierOnBothAntennas)
            {
                message = "Found the selected carrier, but there was not enough signal on both antennas to verify an improvement.";
            }
            if (optimized.HasValue)
            {
                token.ThrowIfCancellationRequested();
                if (!_radio.TryApplyDiversityOptimization(expected, estimate.Gain, estimate.PhaseDeg))
                    return _radio.DiversityMeasurementInputOverloaded(expected) ? Overloaded()
                        : Status("stale", "Reception changed before the settings could be applied.");
                outcome = "applied";
                message = optimizeAttenuation
                    ? "Applied gain and phase that improved SNR. Kept the ADC baselines because no safe RF improvement was verified."
                    : "Applied diversity settings that improved the measured SNR.";
            }

            return new DiversitySnrResult(outcome, message, optimized.HasValue ? _radio.Snapshot() : null,
                estimate.Antenna1Db, estimate.Antenna2Db, optimized ?? estimate.CombinedDb,
                estimate.CombinedDb, optimized, optimized - estimate.CombinedDb,
                PreviousGain: optimized.HasValue ? expected.Config.Gain : null,
                PreviousPhaseDeg: optimized.HasValue ? expected.Config.PhaseDeg : null,
                CarrierHz: measuredCarrierHz, ComparisonAntenna: ReportedDiversityComparisonAntenna(),
                PassbandNoiseReductionDb: optimized.HasValue ? estimate.Passband?.NoiseReductionDb : null,
                UsedPassbandFallback: estimate.UsedPassbandFallback);
        }
        finally
        {
            trace?.Dispose();
            Volatile.Write(ref _diversitySnrCapture, null);
            if (action == DiversitySnrAction.NullCarrier)
            {
                lock (_diversityComparisonGate) _diversityNullInProgress = false;
            }
            Volatile.Write(ref _diversitySnrRequestActive, 0);
        }
    }

    private static string VoiceGate(DiversitySnrEstimator.VoiceRejection rejection) =>
        rejection.Gate is null ? "NoVoiceSteering" : string.Join("/", new[] { rejection.Gate, rejection.Training, rejection.Validation }
            .Where(part => part is not null));

    internal static string? ExplainRepeatedVoiceRejection(IReadOnlyList<DiversitySnrEstimator.VoiceRejection>? captures)
    {
        if (captures is not { Count: >= 2 }) return null;
        var first = captures[0];
        if (captures.Any(capture => capture != first) || (first.Gate == "SpeechEvidence" && first.Training != first.Validation))
        {
            // Each capture votes once, even when both partitions report the
            // same evidence. A single weak syllable cannot explain a run.
            bool RepeatedSpeechEvidence(string reason)
            {
                int count = captures.Count(c => c.Gate == "SpeechEvidence"
                    && (c.Training == reason || c.Validation == reason));
                return count >= 2 && count * 2 >= captures.Count;
            }
            if (RepeatedSpeechEvidence("UncertainPauses"))
                return "Several samples lacked a stable quiet interval to measure the noise floor. Try again across a phrase and a pause.";
            if (RepeatedSpeechEvidence("LowActivityContrast"))
                return "In several samples, the level varied too little to distinguish speech from background noise. Try again across a phrase and a pause.";
            return null;
        }
        if (first.Gate == "PhaseDisagreement")
            return "The phase between antennas changed during each capture. Retry during a steadier transmission.";
        if (first.Gate == "BroadbandActivity" || first is { Gate: "SpeechEvidence",
            Training: "FlatBroadbandActivity", Validation: "FlatBroadbandActivity" })
            return "Both antennas picked up broadband bursts. Kept your settings because the bursts could not be separated from speech.";
        if (first.Gate == "SpeechEvidence" && (first.Training == "UncertainPauses" || first.Validation == "UncertainPauses"))
            return "The gaps between words did not give a repeatable noise floor in RX1. Kept your settings.";
        if (first.Gate != "SpeechEvidence" || first.Training != first.Validation) return null;
        return first.Training switch
        {
            "LowActivityContrast" => "The receive level varied too little to distinguish speech from background noise. Try a different phrase.",
            "LowExcessAntenna1" => "Antenna 1 had too little speech above its background. A noise-reference null needs repeatable interference on both inputs during pauses.",
            "LowExcessAntenna2" => "Antenna 2 had too little speech above its background. A noise-reference null needs repeatable interference on both inputs during pauses.",
            "LowExcessBothAntennas" => "Too little signal rose above the background on both antennas. Try a stronger phrase.",
            "LowCoherence" => "The changing signal differed between antennas. Try again across a phrase and a pause, or use Null to select interference.",
            "NarrowFeature" => "Most of the changing signal was concentrated near one frequency. Check for a tone in the voice passband.",
            "MissingInputPower" => "At least one antenna had no measurable input in the speech band. Check both antennas using Reference only and Source only.",
            _ => null,
        };
    }

    private DiversitySnrResult ApplyDiversityVoiceEstimate(DiversitySnrEstimator.Estimate estimate,
        DiversityMeasurementContext expected, bool allowAntennaFallback, long center, CancellationToken token, bool reduceNoiseFloor = false)
    {
        var fallback = allowAntennaFallback && estimate.CandidateDb is null ? estimate.VoiceFallback : null;
        double? optimized = estimate.CandidateDb ?? fallback?.SnrDb;
        if (optimized.HasValue)
        {
            token.ThrowIfCancellationRequested();
            double gain = fallback is null ? estimate.Gain : 0;
            if (!_radio.TryApplyDiversityOptimization(expected, gain, estimate.PhaseDeg, referenceRx: fallback?.ReferenceRx))
            {
                return _radio.DiversityMeasurementInputOverloaded(expected)
                    ? new("unavailable", "An ADC is overloading. Enable Auto-ATT or add input attenuation, then try again.")
                    : new("stale", "Reception changed before the voice settings could be applied.");
            }
        }

        var snapshot = optimized.HasValue ? _radio.Snapshot() : null;
        if (fallback is { } accepted && (snapshot?.Diversity is not { } current
            || current.ReferenceRx != accepted.ReferenceRx || current.Gain != 0 || current.PhaseDeg != estimate.PhaseDeg
            || current.Output != DiversityOutput.Combined))
            return new("stale", "Diversity settings changed before the selected antenna could be confirmed.", UsedVoice: true);

        var sample = DiversityNoiseSample.From(estimate, center);
        string message = estimate.VoicePrimaryRx is int primary && estimate.VoiceNoiseReductionDb.HasValue && optimized.HasValue
            ? $"Used Antenna {2 - primary} to reduce shared noise during speech from Antenna {primary + 1}. Kept both ADC attenuation settings."
            : sample is not null && optimized.HasValue
            ? $"{sample.Describe()} Applied gain and phase. Kept both ADC attenuation settings."
            : fallback is { } solo
            ? $"Using Antenna {solo.ReferenceRx + 1}. It gave the best verified voice SNR. Kept the ADC attenuation settings."
            : optimized.HasValue
                ? "Applied gain and phase that improved the voice estimate over either antenna alone. Kept the ADC attenuation settings."
            : reduceNoiseFloor
                ? "Kept your settings. On separate samples, no mix verified a voice SNR gain over both the current mix and the better antenna."
                : "No tested mix improved the voice estimate over the current mix and the better antenna.";
        return new(optimized.HasValue ? "applied" : "no-improvement", message, snapshot,
            estimate.Antenna1Db, estimate.Antenna2Db, optimized ?? estimate.CombinedDb,
            estimate.CombinedDb, optimized, optimized - estimate.CombinedDb,
            PreviousGain: optimized.HasValue ? expected.Config.Gain : null,
            PreviousPhaseDeg: optimized.HasValue ? expected.Config.PhaseDeg : null,
            ComparisonAntenna: ReportedDiversityComparisonAntenna(), UsedVoice: true, VoiceNoiseReductionDb: estimate.VoiceNoiseReductionDb,
            VoicePower: estimate.VoicePower?.Describe(fallback?.ReferenceRx ?? expected.Config.ReferenceRx,
                fallback is not null ? 0 : estimate.Gain, estimate.PhaseDeg), NoiseSample: sample);
    }

    private async Task<(DiversitySnrEstimator.Estimate? Estimate, DiversitySnrResult? Failure)> CaptureDiversityEstimateAsync(
        DiversitySnrAction action, int sampleRate, long low, long high, DiversityMeasurementContext expected,
        double? targetOffset, int? carrierToleranceHz, CancellationToken token,
        DiversitySnrEstimator.PassbandNoiseMask? passbandMask = null, bool searchPassband = false,
        (long Low, long High)? speechBand = null, DiversitySnrCapture? preparedCapture = null,
        Action<DiversitySnrEstimator.VoiceRejection>? reportVoiceRejection = null,
        DiversitySnrEstimator.VoiceEvidenceHistory? voiceHistory = null, bool useAdjacentNoise = false,
        Action<DiversityVoiceWeightScore>? reportWeight = null, bool adaptiveBands = false,
        DiversityBandPlan? incumbentBands = null, AutoNullRequest? autoNull = null)
    {
        bool applying = action != DiversitySnrAction.Measure;
        try
        {
            // Both estimators see the same training IQ and run asynchronously.
            // Never carry a null across a gap, retune or physical pad change.
            using var wideband = autoNull is null ? null
                : WdspAutoNull.TryCreate(sampleRate, expected.Config.ReferenceRx, low, high);
            using var passband = autoNull is null ? null
                : WdspAutoNull.TryCreatePassbandAuto(sampleRate, expected.Config.ReferenceRx, low, high, autoNull.ShiftHz);
            void Feed(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
            {
                wideband?.Feed(a, b);
                passband?.Feed(a, b);
            }
            bool available = wideband is not null || passband is not null;
            bool borrowed = preparedCapture?.Completion.Task.IsCompletedSuccessfully == true;
            var (capture, failure) = await CaptureDiversitySamplesAsync(sampleRate, high - low, expected,
                applying, speechBand.HasValue ? DiversitySnrCapture.VoiceWindowCount : DiversitySnrCapture.WindowCount,
                token, preparedCapture, available ? Feed : null);
            if (capture is null) return (null, failure);

            // A concurrent SNR meter may have completed the entire capture
            // before tracking began. Reuse it without waiting for more speech.
            if (borrowed && available)
                await ReplayNullTrainingAsync(capture, sampleRate, wideband, passband, Feed, token);
            var floor = DiversityNullCandidate.Read(wideband);
            var channel = DiversityNullCandidate.Read(passband);
            if (!capture.NearPreviousWindow) voiceHistory?.Clear();
            var estimate = speechBand is { } band
                ? DiversitySnrEstimator.AnalyzeVoice(capture, sampleRate, low, high, expected.Config, token, band,
                    reportVoiceRejection, voiceHistory, useAdjacentNoise, reportWeight, adaptiveBands, incumbentBands,
                    floor?.Weight, channel?.Weight, allowShortPauses: autoNull is not null)
                : DiversitySnrEstimator.Analyze(capture, sampleRate, low, high, expected.Config,
                    action, token, targetOffset, carrierToleranceHz, passbandMask, searchPassband);
            failure = DiversityCaptureFailure(capture, expected, applying);
            if (failure is not null) return (null, failure);
            autoNull?.Report(DiversityAutoNullReport.Describe(estimate?.NoiseFitSource, floor, channel, available));
            return (estimate, null);
        }
        finally
        {
            if (speechBand.HasValue) Volatile.Write(ref _diversitySnrCapture, null);
        }
    }

    // ANULL drops a new FFT frame while its worker is busy. Pace only the
    // borrowed buffer, off the receive thread, for at most one frame period
    // per submission. Both learners use the same FFT size at a given rate.
    private static async Task ReplayNullTrainingAsync(DiversitySnrCapture capture, int sampleRate,
        WdspAutoNull? wideband, WdspAutoNull? passband, DiversitySnrCapture.TrainNull feed, CancellationToken token)
    {
        int frame = (wideband ?? passband!).FrameSamples;
        var duration = TimeSpan.FromSeconds((double)frame / sampleRate);
        int block = capture.TrainingBlockLength;
        for (int start = 0; start < capture.Antenna1.Length; start += 2 * block)
        {
            for (int i = start; i + 2 * frame <= start + block; i += 2 * frame)
            {
                token.ThrowIfCancellationRequested();
                int? floorCount = wideband?.ProcessedFrames, bandCount = passband?.ProcessedFrames;
                long sent = Stopwatch.GetTimestamp();
                feed(capture.Antenna1.AsSpan(i, 2 * frame), capture.Antenna2.AsSpan(i, 2 * frame));
                while (Stopwatch.GetElapsedTime(sent) < duration
                    && (wideband?.ProcessedFrames == floorCount && floorCount.HasValue
                        || passband?.ProcessedFrames == bandCount && bandCount.HasValue))
                    await Task.Delay(1, token);
            }
        }
    }

    private async Task<(DiversitySnrCapture? Capture, DiversitySnrResult? Failure)> CaptureDiversitySamplesAsync(
        int sampleRate, long width, DiversityMeasurementContext expected, bool applying, int windows,
        CancellationToken token, DiversitySnrCapture? preparedCapture = null, DiversitySnrCapture.TrainNull? trainNull = null)
    {
        var capture = preparedCapture ?? new DiversitySnrCapture(sampleRate, width, windows);
        Volatile.Write(ref _diversitySnrCapture, new(capture, expected, trainNull));
        bool complete;
        try
        {
            int seconds = windows == DiversitySnrCapture.WindowCount ? 2 : 6;
            complete = await capture.Completion.Task.WaitAsync(TimeSpan.FromSeconds(seconds), token);
        }
        catch (TimeoutException)
        {
            return (null, new("unavailable", "No synchronized antenna samples arrived."));
        }

        if (DiversityCaptureFailure(capture, expected, applying, complete) is { } failure)
            return (null, failure);
        if (capture.HasClippedInput(token))
            return (null, DiversityInputOverload());
        return (capture, null);
    }

    private DiversitySnrResult? DiversityCaptureFailure(DiversitySnrCapture capture,
        DiversityMeasurementContext expected, bool applying, bool complete = true)
    {
        if (applying && _radio.DiversityMeasurementInputOverloaded(expected))
            return DiversityInputOverload();
        if (capture.Invalidated || !_radio.DiversityMeasurementIsCurrent(expected))
            return new("stale", "The receiver settings or input changed during the measurement.");
        return complete ? null : PairedInputGap;
    }

    private static readonly DiversitySnrResult PairedInputGap = new("insufficient-signal",
        "The paired antenna sample stream was interrupted during this measurement.");

    private static DiversitySnrResult DiversityInputOverload() => new("unavailable",
        "An ADC is overloading. Enable Auto-ATT or add input attenuation, then try again.");

    private async Task<(DiversitySnrResult? Result, DiversitySnrEstimator.Estimate? RestoredBaseline)>
        SearchDiversityAttenuationAsync(DiversitySnrAction action,
        int sampleRate, long low, long high, DiversityMeasurementContext expected, DiversitySnrEstimator.Estimate baseline, long center,
        long? carrierHz, CancellationToken token, (long Low, long High)? speechBand, bool reduceNoiseFloor,
        DiversityRfSweepReport? sweepReport, DiversityVoiceTrace? trace, long? trackingGeneration)
    {
        bool voice = speechBand.HasValue;
        if (_radio.BeginDiversityAttenuationTrial(expected) is not { } trial)
        {
            _log.LogInformation("dsp.diversity.rf skipped action={Action} voice={Voice} reason=TrialUnavailable", action, voice);
            if (sweepReport is not null) sweepReport.StoppedReason = "A receive trial with both ADCs and fresh level telemetry was unavailable.";
            return default;
        }
        var original = trial.WirePair;
        List<DiversityAttenuationPair> eligible = [];
        List<DiversityAttenuationPair> measured = [];
        DiversityAttenuationPair? winner = null;
        bool committed = false;
        var callerToken = token;
        using var trackingTrial = trackingGeneration.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        try
        {
            if (trackingTrial is not null)
            {
                lock (_diversityComparisonGate)
                {
                    if (TrackingStopped()) return TrackingStoppedResult();
                    _diversityTrackingTrial = trackingTrial;
                    token = trackingTrial.Token;
                }
            }
            Volatile.Write(ref _diversityComparison, null);
            double baselineSnr = Math.Max(BestMeasuredSnr(baseline), Math.Max(
                baseline.Antenna1Db ?? double.NegativeInfinity, baseline.Antenna2Db ?? double.NegativeInfinity));
            double baselineHeldOut = Math.Max(BestMeasuredHeldOutSnr(baseline),
                baseline.HeldOutBestSoloDb ?? double.NegativeInfinity);
            bool nulling = action == DiversitySnrAction.NullCarrier;
            double baselineScore = nulling ? BestCarrierNullDepth(baseline) : voice ? baselineHeldOut : Math.Max(
                BestMeasuredPassbandSnr(baseline), baseline.Passband?.BestSoloDb ?? double.NegativeInfinity);
            double baselinePassbandHeldOut = Math.Max(BestMeasuredHeldOutPassbandSnr(baseline),
                baseline.Passband?.HeldOutBestSoloDb ?? double.NegativeInfinity);
            if (!double.IsFinite(baselineScore)
                || (!nulling && (!double.IsFinite(baselineHeldOut) || (!voice && !double.IsFinite(baselinePassbandHeldOut)))))
            {
                if (sweepReport is not null) sweepReport.StoppedReason = "The starting SNR could not be verified.";
                return default;
            }

            DiversitySnrEstimator.Estimate? winningVoice = null;
            bool noiseReference = baseline.VoicePrimaryRx.HasValue;
            double? inputRatio = noiseReference && TryGetNoiseReferenceTransfer(baseline, out _, out var noiseRatio)
                ? noiseRatio : baseline.AntennaSignalRatioDb;
            DiversitySnrEstimator.Estimate? voiceControl = null;
            DiversitySnrCapture? previousVoiceWindow = null;
            long searchStarted = Stopwatch.GetTimestamp();
            var sweep = sweepReport is null ? null : new DiversityAttenuationSweep(original,
                trial.Adc0HeadroomDb, trial.Adc1HeadroomDb, inputRatio);
            double bestScore = sweep is null ? baselineScore : double.NegativeInfinity;
            var searchTime = sweep is null ? VoiceRfSearchTime : VoiceRfSweepTime;
            if (sweep is not null)
            {
                sweepReport!.Minimum = sweep.Minimum;
                sweepReport.Anchor = sweep.Anchor;
                sweepReport.Baseline = original;
                sweepReport.PlannedLevels = sweep.PlannedLevels;
                _log.LogInformation("dsp.diversity.rf sweep begin max={Maximum} min0={Min0} min1={Min1} budgetSeconds={Seconds}",
                    DiversityAttenuationSweep.Maximum, sweep.Minimum.Adc0, sweep.Minimum.Adc1, searchTime.TotalSeconds);
            }
            var candidates = sweep?.Candidates() ?? DiversityAttenuationCandidates(trial, inputRatio, nulling, voice)
                .Distinct().Where(pair => pair != original);
            foreach (var pair in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (TrackingStopped()) return TrackingStoppedResult();
                if (voice && Stopwatch.GetElapsedTime(searchStarted) >= searchTime)
                {
                    if (sweepReport is not null) sweepReport.TimeLimitReached = true;
                    break;
                }
                var step = sweep is null ? null : new DiversityRfSweepStep(sweep.Stage, sweep.Adc, pair);
                var applied = await MoveTo(pair, "candidate");
                if (step is not null) sweepReport!.Steps.Add(step);
                if (applied != DiversityAttenuationTrialReadiness.Ready)
                {
                    trace?.Write(pair, step?.Stage ?? "candidate", 0, expected.Config.ReferenceRx, "rf", applied.ToString());
                    if (step is not null) step.Outcome = applied.ToString();
                    if (voice)
                    {
                        LogSkippedVoicePair(pair, applied.ToString());
                        // A rejected two-bank move can leave the companion at
                        // the previous axis endpoint. Skip that point. MoveTo
                        // checks BOTH banks again from the actual wire pair,
                        // so a safer joint finalist is still worth testing.
                        if (applied is DiversityAttenuationTrialReadiness.ContextChanged or DiversityAttenuationTrialReadiness.Overload
                            || (sweep is not null && (sweep.Stage == "anchor" || applied == DiversityAttenuationTrialReadiness.TelemetryUnavailable)))
                            return await RecoverOriginalPairAsync(applied, "candidate-step");
                    }
                    continue;
                }
                eligible.Add(pair);
                if (step is not null)
                {
                    step.Written = true;
                    step.Outcome = "unverified";
                    _log.LogInformation("dsp.diversity.rf sweep applied stage={Stage} axis={Adc} adc0={Adc0} adc1={Adc1}",
                        step.Stage, step.Adc, pair.Adc0, pair.Adc1);
                    if (step.Stage != "joint")
                    {
                        var ready = await WaitForDiversityTrialAsync(trial, token);
                        if (ready == DiversityAttenuationTrialReadiness.Ready)
                        {
                            ready = _radio.GetDiversityAttenuationTrialReadiness(trial, out double h0, out double h1);
                            if (ready == DiversityAttenuationTrialReadiness.Ready)
                            {
                                sweep!.RecordHardware(pair, h0, h1);
                                step.Outcome = "rf-measured";
                                step.Adc0HeadroomDb = h0;
                                step.Adc1HeadroomDb = h1;
                                trace?.Write(pair, step.Stage, 0, expected.Config.ReferenceRx, "rf", "rf-measured");
                                _log.LogInformation("dsp.diversity.rf screen axis={Axis} adc0={Adc0} adc1={Adc1} headroom0={H0:F1} headroom1={H1:F1}",
                                    step.Adc, pair.Adc0, pair.Adc1, h0, h1);
                                continue;
                            }
                        }
                        step.Outcome = ready.ToString();
                        trace?.Write(pair, step.Stage, 0, expected.Config.ReferenceRx, "rf", ready.ToString());
                        if (ready == DiversityAttenuationTrialReadiness.InsufficientHeadroom) continue;
                        return await RecoverOriginalPairAsync(ready, "rf-screen");
                    }
                }
                var measurement = await MeasureTrial("candidate");
                if (measurement.Failure is not null) return (measurement.Failure, null);
                if (measurement.Readiness != DiversityAttenuationTrialReadiness.Ready)
                {
                    if (step is not null) step.Outcome = measurement.Readiness.ToString();
                    if (!voice || measurement.Readiness != DiversityAttenuationTrialReadiness.InsufficientHeadroom)
                        return await RecoverOriginalPairAsync(measurement.Readiness, "candidate");
                    LogSkippedVoicePair(pair, measurement.Readiness.ToString());
                    continue;
                }
                if (measurement.Estimate is not { } estimate)
                {
                    if (step is not null) step.Outcome = measurement.VoiceChanged
                        ? (noiseReference ? "shared-noise-changed" : "voice-changed") : "no-matching-phrase";
                    if (voice) LogSkippedVoicePair(pair, measurement.VoiceChanged ? "VoiceChanged" : "NoStableVoice");
                    continue;
                }
                measured.Add(pair);
                if (step is not null)
                {
                    double advantage = VoiceAdvantage(estimate);
                    step.Outcome = "measured";
                    step.SnrAdvantageDb = double.IsFinite(advantage) ? advantage : null;
                    step.Gain = estimate.CandidateDb.HasValue ? estimate.Gain : expected.Config.Gain;
                    step.PhaseDeg = estimate.CandidateDb.HasValue ? estimate.PhaseDeg : expected.Config.PhaseDeg;
                    _log.LogInformation("dsp.diversity.rf voice-pair adc0={Adc0} adc1={Adc1} advantageDb={Advantage} gain={Gain} phaseDeg={Phase}",
                        pair.Adc0, pair.Adc1, step.SnrAdvantageDb, step.Gain, step.PhaseDeg);
                }
                // Rank approved voice settings by their gain over the better
                // solo on those same words. Absolute dB rewards louder phrases.
                double rank = sweep is null ? Score(estimate) : VoiceAdvantage(estimate);
                bool qualifies = ImprovesOnBaseline(estimate, pair, out string gate);
                trace?.Write(pair, "candidate", 0, expected.Config.ReferenceRx, "decision", !qualifies ? gate
                    : !double.IsFinite(rank) || rank <= bestScore ? "below-verified-leader" : "provisional-rf-leader");
                if (!qualifies || !double.IsFinite(rank) || rank <= bestScore) continue;
                bestScore = rank;
                winner = pair;
                winningVoice = estimate;
            }

            if (!_radio.DiversityAttenuationTrialIsActive(trial))
                return await RecoverOriginalPairAsync(_radio.GetDiversityAttenuationTrialReadiness(trial), "search");
            if (winner is not { } selected)
                return trial.LastStepUtc == default ? default
                    : await RecoverOriginalPairAsync(_radio.GetDiversityAttenuationTrialReadiness(trial), "no-winner");
            // Voice levels move between syllables. Verify the original
            // pair again before comparing the finalist.
            token.ThrowIfCancellationRequested();
            if (voice)
            {
                var controlMove = await MoveTo(original, "control");
                if (controlMove != DiversityAttenuationTrialReadiness.Ready)
                    return await RecoverOriginalPairAsync(controlMove, "voice-control-step");
                var control = await MeasureTrial("control");
                if (control.Failure is not null) return (control.Failure, null);
                if (control.Readiness != DiversityAttenuationTrialReadiness.Ready)
                    return await RecoverOriginalPairAsync(control.Readiness, "voice-control");
                if (control.Estimate is not { } recent)
                    return await RecoverOriginalPairAsync(control.Readiness, "voice-control-unverified");
                voiceControl = recent;
                baselineSnr = Math.Max(baselineSnr, Math.Max(BestMeasuredSnr(recent),
                    Math.Max(recent.Antenna1Db ?? double.NegativeInfinity, recent.Antenna2Db ?? double.NegativeInfinity)));
                baselineHeldOut = Math.Max(baselineHeldOut,
                    Math.Max(BestMeasuredHeldOutSnr(recent), recent.HeldOutBestSoloDb ?? double.NegativeInfinity));
            }

            // Re-send/settle and remeasure the winner to guard against a
            // single favorable fade or noise event during the search.
            token.ThrowIfCancellationRequested();
            var winnerMove = await MoveTo(selected, "winner");
            if (winnerMove != DiversityAttenuationTrialReadiness.Ready)
                return await RecoverOriginalPairAsync(winnerMove, "winner-step");
            var confirmed = await MeasureTrial("finalist");
            if (confirmed.Failure is not null) return (confirmed.Failure, null);
            if (confirmed.Readiness != DiversityAttenuationTrialReadiness.Ready)
                return await RecoverOriginalPairAsync(confirmed.Readiness, "winner");
            if (confirmed.Estimate is not { } final)
                return await RecoverOriginalPairAsync(_radio.GetDiversityAttenuationTrialReadiness(trial), "winner-not-verified");
            if (!ImprovesOnBaseline(final, selected, out string finalGate))
            {
                trace?.Write(selected, "finalist", 0, expected.Config.ReferenceRx, "decision", finalGate);
                return await RecoverOriginalPairAsync(_radio.GetDiversityAttenuationTrialReadiness(trial), "winner-not-verified");
            }

            token.ThrowIfCancellationRequested();
            bool updatedWeight = nulling ? final.CarrierSuppressionDb.HasValue : final.CandidateDb.HasValue;
            double gain = updatedWeight ? final.Gain : expected.Config.Gain;
            double phase = updatedWeight ? final.PhaseDeg : expected.Config.PhaseDeg;
            bool appliedTrial;
            lock (_diversityComparisonGate)
            {
                if (TrackingStopped()) return TrackingStoppedResult();
                appliedTrial = _radio.TryApplyDiversityOptimization(expected, gain, phase, trial);
                if (appliedTrial && voice && trackingGeneration is long activeGeneration)
                    UpdateImpulseFit(expected, activeGeneration, final, sampleRate, selected);
            }
            if (!appliedTrial)
            {
                var readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
                return await RecoverOriginalPairAsync(readiness == DiversityAttenuationTrialReadiness.Ready
                    ? DiversityAttenuationTrialReadiness.TelemetryUnavailable : readiness, "commit");
            }

            committed = true;
            trace?.Write(selected, "finalist", 0, expected.Config.ReferenceRx, "decision", "applied");
            double? optimized = nulling ? null : BestMeasuredSnr(final);
            var sample = DiversityNoiseSample.From(final, center);
            return (new("applied", nulling
                    ? "Applied attenuation and diversity settings that improved the selected carrier null."
                    : sample is not null ? $"{sample.Describe()} Applied ADC attenuation, gain and phase."
                    : voice ? "Applied ADC attenuation and diversity settings that improved the verified voice SNR."
                        : "Applied attenuation and diversity settings that improved the measured SNR.",
                _radio.Snapshot(), final.Antenna1Db, final.Antenna2Db,
                nulling ? (updatedWeight ? final.NullCombinedDb : final.CombinedDb) : optimized,
                baseline.CombinedDb, optimized, optimized - baseline.CombinedDb,
                PreviousGain: expected.Config.Gain, PreviousPhaseDeg: expected.Config.PhaseDeg, CarrierHz: carrierHz,
                PreviousAdc0AttenuationDb: original.Adc0, PreviousAdc1AttenuationDb: original.Adc1,
                Adc0AttenuationDb: selected.Adc0, Adc1AttenuationDb: selected.Adc1,
                CarrierSuppressionDb: nulling ? MeasuredCarrierReductionDb(baseline, final) : null,
                PassbandNoiseReductionDb: nulling || voice ? null
                    : BestMeasuredHeldOutPassbandSnr(final) - baseline.Passband?.HeldOutCombinedDb,
                UsedVoice: voice, VoicePower: final.VoicePower?.Describe(expected.Config.ReferenceRx, gain, phase),
                VoiceNoiseReductionDb: final.VoiceNoiseReductionDb, NoiseSample: sample), null);

            void LogSkippedVoicePair(DiversityAttenuationPair pair, string reason) =>
                _log.LogInformation("dsp.diversity.voice-rf skipped adc0={Adc0} adc1={Adc1} reason={Reason}",
                    pair.Adc0, pair.Adc1, reason);

            bool TrackingStopped() => trackingGeneration is long generation
                && generation != Interlocked.Read(ref _diversityTrackingGeneration);

            static (DiversitySnrResult?, DiversitySnrEstimator.Estimate?) TrackingStoppedResult() =>
                (new("stale", "Voice tracking stopped during the attenuation trial.", UsedVoice: true), null);

            async Task<DiversityAttenuationTrialReadiness> MoveTo(DiversityAttenuationPair target, string stage)
            {
                if (sweep is null)
                    return _radio.AdvanceDiversityAttenuationTrial(trial, target, null, allowIntermediate: false).Readiness;

                long started = Stopwatch.GetTimestamp();
                DateTimeOffset? lastSample = null;
                int rejectedSamples = 0;
                do
                {
                    token.ThrowIfCancellationRequested();
                    var from = trial.WirePair;
                    var next = _radio.AdvanceDiversityAttenuationTrial(trial, target, lastSample, allowIntermediate: true);
                    if (next.Written == target)
                        return DiversityAttenuationTrialReadiness.Ready;
                    if (next.Readiness is DiversityAttenuationTrialReadiness.Overload or DiversityAttenuationTrialReadiness.ContextChanged)
                        return next.Readiness;
                    if (next.SampleUtc is { } observed)
                    {
                        lastSample = observed;
                        _log.LogInformation("dsp.diversity.rf transition stage={Stage} from={From} target={Target} headroom0={H0:F1} headroom1={H1:F1} written={Written} reason={Reason}",
                            stage, ReportPair(from), ReportPair(target), next.Adc0HeadroomDb, next.Adc1HeadroomDb,
                            next.Written is { } wire ? ReportPair(wire) : null, next.Readiness);
                        if (next.Written is { } intermediate)
                        {
                            sweepReport!.Steps.Add(new("transition", null, intermediate) { Written = true, Outcome = "settling" });
                            rejectedSamples = 0;
                        }
                        else if (++rejectedSamples >= 3)
                            return DiversityAttenuationTrialReadiness.InsufficientHeadroom;
                    }
                    // Allow each bridged step to settle and fetch distinct hardware reports.
                    await Task.Delay(next.Written.HasValue ? RadioService.DiversityTrialSettleMs : 100, token);
                } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10));
                return DiversityAttenuationTrialReadiness.TelemetryUnavailable;
            }

            double Score(DiversitySnrEstimator.Estimate estimate) =>
                nulling ? BestCarrierNullDepth(estimate) : voice
                    ? BestMeasuredHeldOutSnr(estimate) : BestMeasuredPassbandSnr(estimate);

            bool ImprovesOnBaseline(DiversitySnrEstimator.Estimate estimate, DiversityAttenuationPair pair, out string gate)
            {
                gate = "passed";
                if (nulling)
                {
                    // Each residual is measured relative to that capture's
                    // weaker solo carrier power. Turning down both ADCs is
                    // not an improvement unless the coherent null deepens.
                    return estimate.HasReliableCarrierOnBothAntennas
                        && Score(estimate) >= Math.Max(3, baselineScore + 1)
                        && MeasuredCarrierReductionDb(baseline, estimate) >= 3;
                }
                if (voice)
                {
                    if ((reduceNoiseFloor || noiseReference) && !DiversitySnrEstimator.ConfirmsQuieterAttenuation(baseline, estimate, expected.Config, original, pair))
                    { gate = estimate.CandidateDb.HasValue ? "baseline-normalized-snr" : "no-validated-weight"; return false; }
                    if ((reduceNoiseFloor || noiseReference) && voiceControl is not null && !DiversitySnrEstimator.ConfirmsQuieterAttenuation(
                        voiceControl, estimate, expected.Config, original, pair))
                    { gate = "control-normalized-snr"; return false; }
                    double trialSolo = Math.Max(estimate.Antenna1Db ?? double.NegativeInfinity,
                        estimate.Antenna2Db ?? double.NegativeInfinity);
                    if (!(BestMeasuredSnr(estimate) >= Math.Max(baselineSnr, trialSolo) + 0.75))
                    { gate = "pooled-snr-margin"; return false; }
                    if (!(Score(estimate) >= Math.Max(baselineHeldOut, estimate.HeldOutBestSoloDb ?? double.NegativeInfinity) + 0.75))
                    { gate = "held-out-snr-margin"; return false; }
                    return true;
                }
                return Score(estimate) >= Math.Max(baselineScore,
                        estimate.Passband?.BestSoloDb ?? double.NegativeInfinity) + 0.75
                    && BestMeasuredHeldOutPassbandSnr(estimate) >= Math.Max(baselinePassbandHeldOut,
                        estimate.Passband?.HeldOutBestSoloDb ?? double.NegativeInfinity) + 0.75
                    && BestMeasuredSnr(estimate) >= baselineSnr - DiversitySnrEstimator.LocalSnrLossToleranceDb
                    && BestMeasuredHeldOutSnr(estimate) >= Math.Max(baselineHeldOut,
                        estimate.HeldOutBestSoloDb ?? double.NegativeInfinity) - DiversitySnrEstimator.LocalSnrLossToleranceDb
                    && BestMeasuredSnr(estimate) >= Math.Max(estimate.Antenna1Db ?? double.NegativeInfinity,
                        estimate.Antenna2Db ?? double.NegativeInfinity) - DiversitySnrEstimator.LocalSnrLossToleranceDb;
            }

            async Task<(DiversitySnrEstimator.Estimate? Estimate, DiversitySnrResult? Failure,
                DiversityAttenuationTrialReadiness Readiness, bool VoiceChanged)> MeasureTrial(string stage)
            {
                var readiness = await WaitForDiversityTrialAsync(trial, token);
                if (readiness != DiversityAttenuationTrialReadiness.Ready) return (null, null, readiness, false);

                var listenTime = VoiceRfConfirmationListenTime;
                if (stage == "candidate")
                {
                    var remaining = searchTime - Stopwatch.GetElapsedTime(searchStarted);
                    listenTime = remaining < VoiceRfCandidateListenTime ? remaining : VoiceRfCandidateListenTime;
                }
                var captured = await CaptureSameTarget(stage, listenTime);
                if (captured.Failure is not null) return (null, captured.Failure, readiness, false);
                readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
                if (readiness != DiversityAttenuationTrialReadiness.Ready) return (null, null, readiness, false);
                return (captured.Estimate, null, readiness, captured.VoiceChanged);
            }

            async Task<(DiversitySnrResult? Result, DiversitySnrEstimator.Estimate? RestoredBaseline)>
                RecoverOriginalPairAsync(DiversityAttenuationTrialReadiness reason, string stage)
            {
                trace?.Write(trial.WirePair, stage, 0, expected.Config.ReferenceRx, "decision", reason.ToString());
                if (sweepReport is not null && reason != DiversityAttenuationTrialReadiness.Ready)
                    sweepReport.StoppedReason = reason switch
                    {
                        DiversityAttenuationTrialReadiness.InsufficientHeadroom => "Live ADC headroom did not permit the next setting.",
                        DiversityAttenuationTrialReadiness.TelemetryUnavailable => "Fresh ADC telemetry was unavailable.",
                        DiversityAttenuationTrialReadiness.Overload => "An ADC reported overload.",
                        _ => "Reception changed."
                    };
                _log.LogInformation(
                    "dsp.diversity.rf interrupted action={Action} carrierHz={CarrierHz} stage={Stage} reason={Reason}",
                    action, carrierHz, stage,
                    reason == DiversityAttenuationTrialReadiness.Ready ? "NoVerifiedImprovement" : reason.ToString());
                if (reason == DiversityAttenuationTrialReadiness.Overload)
                    return (new("unavailable", "An ADC overloaded during the trial. No trial settings were saved."), null);
                if (reason == DiversityAttenuationTrialReadiness.ContextChanged
                    || !_radio.DiversityMeasurementIsCurrent(expected))
                    return (new("stale", "Reception changed during the attenuation trials."), null);
                if (!_radio.EndDiversityAttenuationTrial(trial))
                    return (new("stale", "Could not confirm restoration of the original ADC settings."), null);

                await Task.Delay(RadioService.DiversityTrialSettleMs, token);
                long restoreStarted = Stopwatch.GetTimestamp();
                var restored = await CaptureSameTarget("restored", VoiceRfConfirmationListenTime);
                if (restored.Failure is { } failure) return (failure, null);
                if (restored.Estimate is not { } verified)
                    return (new("insufficient-signal", voice
                        ? restored.VoiceChanged
                            ? noiseReference
                                ? "Restored both ADC settings. The shared noise or the antenna carrying the voice changed during the trial."
                                : "Restored both ADC settings. The phase between antennas changed too much to confirm the original signal."
                            : $"Restored both original ADC settings and checked {restored.Captures} paired captures for the next phrase ({Stopwatch.GetElapsedTime(restoreStarted).TotalSeconds:F1} s). The original voice could not be verified."
                        : "Kept the original ADC settings. Could not remeasure the selected carrier after the trial.",
                        UsedVoice: voice), null);
                return (null, verified);
            }

            async Task<(DiversitySnrEstimator.Estimate? Estimate, DiversitySnrResult? Failure, bool VoiceChanged, int Captures)>
                CaptureSameTarget(string stage, TimeSpan listenTime)
            {
                if (!voice)
                {
                    var tone = await CaptureDiversityEstimateAsync(action, sampleRate, low, high, expected,
                        (double)center - carrierHz, null, token, baseline.Passband?.Mask);
                    bool same = tone.Estimate is { } found && Math.Abs(center - found.CarrierOffsetHz - carrierHz!.Value) <= 4;
                    return (same ? tone.Estimate : null, tone.Failure, false, 1);
                }
                if (listenTime <= TimeSpan.Zero) return (null, null, false, 0);

                // Speech pauses routinely span an entire capture. Keep the RF
                // pair fixed and give the next phrase a chance to be measured.
                // Each new stage starts with fresh IQ and covariance history.
                var history = new DiversitySnrEstimator.VoiceEvidenceHistory();
                var capture = previousVoiceWindow?.RestartIndependent()
                    ?? new DiversitySnrCapture(sampleRate, high - low, DiversitySnrCapture.VoiceWindowCount);
                using var listening = CancellationTokenSource.CreateLinkedTokenSource(token);
                listening.CancelAfter(listenTime);
                int limit = (int)Math.Ceiling(listenTime.TotalSeconds * sampleRate /
                    (capture.WindowSize * DiversitySnrCapture.VoiceWindowCount));
                int completed = 0;
                bool heardOtherVoice = false;
                var pair = stage == "restored" ? original : trial.WirePair;
                try
                {
                    while (completed < limit)
                    {
                        listening.Token.ThrowIfCancellationRequested();
                        if (stage != "restored" && _radio.GetDiversityAttenuationTrialReadiness(trial) != DiversityAttenuationTrialReadiness.Ready)
                            break;
                        DiversitySnrEstimator.VoiceRejection rejection = default;
                        using var record = trace is null ? null : new DiversityVoiceTrace.Capture(trace, pair, stage, completed + 1,
                            expected.Config.ReferenceRx, capture, token, listening.Token);
                        var captured = await CaptureDiversityEstimateAsync(action, sampleRate, low, high, expected,
                            null, null, listening.Token, speechBand: speechBand, preparedCapture: capture, voiceHistory: history,
                            reportVoiceRejection: value => rejection = value, useAdjacentNoise: reduceNoiseFloor || noiseReference,
                            reportWeight: record is null ? null : record.Weight);
                        if (captured.Failure is { } failure)
                        {
                            if (record is not null) record.Outcome = failure.Message;
                            return (null, failure, false, completed);
                        }
                        completed++;
                        if (captured.Estimate is { } estimate && (estimate.VoiceSteeringPhaseDeg.HasValue || noiseReference))
                        {
                            bool Matches(DiversitySnrEstimator.Estimate prior, DiversityAttenuationPair priorPair) => noiseReference
                                ? SameNoiseReference(prior, estimate, priorPair, pair)
                                : DiversitySnrEstimator.SameVoiceSteering(prior.VoiceSteeringPhaseDeg, estimate.VoiceSteeringPhaseDeg);
                            bool same = Matches(baseline, original);
                            if (stage is "control" or "finalist")
                                same = same && winningVoice is not null && winner is { } selectedPair && Matches(winningVoice, selectedPair);
                            if (stage == "finalist")
                                same = same && voiceControl is not null && Matches(voiceControl, original);
                            _log.LogInformation("dsp.diversity.voice-rf phrase stage={Stage} adc0={Adc0} adc1={Adc1} captures={Captures} matched={Matched}",
                                stage, pair.Adc0, pair.Adc1, completed, same);
                            if (record is not null) record.Outcome = noiseReference
                                ? (same ? "shared-noise-matched" : "shared-noise-changed")
                                : (same ? "same-speaker" : "other-speaker");
                            if (same) return (estimate, null, false, completed);
                            heardOtherVoice = true;
                            history.Clear();
                        }
                        else
                        {
                            if (record is not null) record.Outcome = captured.Estimate?.VoicePrimaryRx is not null ? "single-observed" : VoiceGate(rejection);
                            _log.LogInformation("dsp.diversity.voice-rf listening stage={Stage} adc0={Adc0} adc1={Adc1} capture={Capture} gate={Gate} training={Training} validation={Validation}",
                                stage, pair.Adc0, pair.Adc1, completed, rejection.Gate ?? "NoVoiceSteering", rejection.Training, rejection.Validation);
                        }
                        capture = capture.NextWindow();
                    }
                }
                catch (OperationCanceledException) when (listening.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    // Only the local listening budget expired. Operator cancellation
                    // still unwinds the trial and restores the original hardware.
                }
                finally
                {
                    previousVoiceWindow = capture;
                }
                token.ThrowIfCancellationRequested();
                if (!_radio.DiversityMeasurementIsCurrent(expected))
                    return (null, new("stale", "Reception changed while waiting for the next voice phrase."), false, completed);
                if (_radio.DiversityMeasurementInputOverloaded(expected))
                    return (null, DiversityInputOverload(), false, completed);
                return (null, null, heardOtherVoice, completed);
            }
        }
        catch (OperationCanceledException) when (trackingTrial?.IsCancellationRequested == true && !callerToken.IsCancellationRequested)
        {
            return (new("stale", "Voice tracking stopped during the attenuation trial.", UsedVoice: true), null);
        }
        finally
        {
            if (trackingTrial is not null)
            {
                lock (_diversityComparisonGate) _diversityTrackingTrial = null;
            }
            _radio.EndDiversityAttenuationTrial(trial);
            _log.LogInformation(
                "dsp.diversity.rf completed action={Action} voice={Voice} baseline={BaselinePair} eligible={EligiblePairs} measured={MeasuredPairs} winner={WinningPair} committed={Committed}",
                action, voice, ReportPair(original), string.Join(",", eligible.Select(ReportPair)),
                string.Join(",", measured.Select(ReportPair)), winner is { } selected ? ReportPair(selected) : null, committed);
        }

        // ADC0/ADC1 order is fixed, independent of the mix's phase reference.
        static string ReportPair(DiversityAttenuationPair pair) => $"{pair.Adc0}/{pair.Adc1}";
    }

    private async Task<DiversityAttenuationTrialReadiness> WaitForDiversityTrialAsync(
        DiversityAttenuationTrial trial, CancellationToken token)
    {
        await Task.Delay(RadioService.DiversityTrialSettleMs, token);
        var readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
        for (int attempt = 0; attempt < 6 && readiness == DiversityAttenuationTrialReadiness.TelemetryUnavailable; attempt++)
        {
            await Task.Delay(100, token);
            readiness = _radio.GetDiversityAttenuationTrialReadiness(trial);
        }
        return readiness;
    }

    private static double? MeasuredCarrierReductionDb(DiversitySnrEstimator.Estimate baseline,
        DiversitySnrEstimator.Estimate trial)
    {
        // Keep the displayed suppression on the radio's actual output scale.
        // The separate solo-normalized requirement guards the RF selection.
        double? after = trial.CandidateCarrierBinPower ?? trial.CurrentCarrierBinPower;
        if (baseline.CurrentCarrierBinPower is not > 0 || after is not > 0) return null;
        double reduction = 10 * Math.Log10(baseline.CurrentCarrierBinPower.Value / after.Value);
        return double.IsFinite(reduction) ? reduction : null;
    }

    private static double BestCarrierNullDepth(DiversitySnrEstimator.Estimate estimate) =>
        estimate.CandidateCarrierNullDepthDb ?? estimate.CurrentCarrierNullDepthDb ?? double.NegativeInfinity;

    private static double BestMeasuredPassbandSnr(DiversitySnrEstimator.Estimate estimate) =>
        estimate.Passband?.CandidateDb ?? estimate.Passband?.CombinedDb ?? double.NegativeInfinity;

    private static double BestMeasuredHeldOutPassbandSnr(DiversitySnrEstimator.Estimate estimate) =>
        estimate.Passband?.HeldOutCandidateDb ?? estimate.Passband?.HeldOutCombinedDb ?? double.NegativeInfinity;

    private static double BestMeasuredSnr(DiversitySnrEstimator.Estimate estimate) =>
        estimate.CandidateDb ?? estimate.CombinedDb ?? double.NegativeInfinity;

    private static double BestMeasuredHeldOutSnr(DiversitySnrEstimator.Estimate estimate) =>
        estimate.HeldOutCandidateDb ?? estimate.HeldOutCombinedDb ?? double.NegativeInfinity;

    internal static double VoiceAdvantage(DiversitySnrEstimator.Estimate estimate) =>
        BestMeasuredHeldOutSnr(estimate) - (estimate.HeldOutBestSoloDb ?? double.PositiveInfinity);

    private static IEnumerable<DiversityAttenuationPair> DiversityAttenuationCandidates(
        DiversityAttenuationTrial trial, double? amplitudeRatioDb, bool nulling, bool voice)
    {
        var original = trial.WirePair;
        // With either input near its limit, first test enough extra
        // attenuation to give both branches safe measurement headroom.
        int extra0 = Math.Max(0, (int)Math.Ceiling(RadioService.DiversityTrialHeadroomDb - trial.Adc0HeadroomDb));
        int extra1 = Math.Max(0, (int)Math.Ceiling(RadioService.DiversityTrialHeadroomDb - trial.Adc1HeadroomDb));
        if (extra0 > 0 || extra1 > 0)
        {
            var protectedPair = new DiversityAttenuationPair(
                Math.Min(31, original.Adc0 + extra0 + (extra0 > 0 ? 1 : 0)),
                Math.Min(31, original.Adc1 + extra1 + (extra1 > 0 ? 1 : 0)));
            yield return protectedPair;
            // The other trials are relative to a receivable, protected pair,
            // so a near-limit branch won't prevent testing the other ADC.
            if (!nulling) original = protectedPair;
        }

        if (amplitudeRatioDb is double ratio && Math.Abs(ratio) >= 2)
        {
            int step = (int)Math.Round(Math.Clamp(Math.Abs(ratio), 3, 12));
            yield return ratio > 0
                ? original with { Adc1 = Math.Max(0, original.Adc1 - step) }
                : original with { Adc0 = Math.Max(0, original.Adc0 - step) };
            if (nulling || voice)
            {
                // Share a large mismatch across the inputs if the weaker
                // ADC cannot recover all of it without losing headroom.
                int weakBaseline = ratio > 0 ? original.Adc1 : original.Adc0;
                double weakHeadroom = ratio > 0 ? trial.Adc1HeadroomDb : trial.Adc0HeadroomDb;
                int safeReduction = Math.Max(0, (int)Math.Floor(weakHeadroom - RadioService.DiversityTrialHeadroomDb));
                int reduction = Math.Min(step, Math.Min(weakBaseline, safeReduction));
                int increase = (int)Math.Round(Math.Clamp(Math.Abs(ratio) - reduction, 0, 12));
                yield return ratio > 0
                    ? new(Math.Min(31, original.Adc0 + increase), original.Adc1 - reduction)
                    : new(original.Adc0 - reduction, Math.Min(31, original.Adc1 + increase));
            }
        }

        // Both directions can help: attenuation can recover dynamic range,
        // or removing a few dB can improve weak-signal noise figure.
        yield return original with { Adc0 = Math.Max(0, original.Adc0 - 3) };
        yield return original with { Adc1 = Math.Max(0, original.Adc1 - 3) };
        yield return original with { Adc0 = Math.Min(31, original.Adc0 + 3) };
        yield return original with { Adc1 = Math.Min(31, original.Adc1 + 3) };
    }

    internal static (long Low, long High) RawDiversityPassbandHz(StateDto state, RxMode engineMode) =>
        RawDiversityBandHz(state, SignedRxFilterFor(state, engineMode));

    private static (long Low, long High) RawDiversityBandHz(StateDto state, (int Low, int High) band)
    {
        long shift = DiversityShiftHz(state);
        // WDSP's receive modes use negative raw complex frequency for USB
        // and positive for LSB (NativeSidebandAndPassband_RetainWantedBeforeQualityComparison
        // in tests/Zeus.Dsp.Tests/NativeRxCalibrationTests.cs). Preserve raw Q
        // polarity so the fitted phase matches the real combiner.
        return (-band.High - shift, -band.Low - shift);
    }

    // Passband Auto needs the RF location of audio zero, even when
    // receive tuning and the sampled stream center differ.
    internal static long DiversityShiftHz(StateDto state) =>
        CwOffset.EffectiveLoHz(state.Mode, state.VfoHz) - DiversityRfCenterHz(state)
        + (state.RitEnabled ? state.RitHz : 0);

    private static long DiversityRfCenterHz(StateDto state) =>
        state.RadioLoHz > 0 ? state.RadioLoHz : state.VfoHz;

    internal DiversityCompareResult SetDiversityComparison(int? antenna)
    {
        lock (_diversityComparisonGate)
        {
            if (antenna is not (0 or 1))
            {
                Volatile.Write(ref _diversityComparison, null);
                return new(null);
            }
            if (_diversityNullInProgress) return new(null);

            var (_, context) = _radio.SnapshotDiversityMeasurement();
            if (!context.CanMeasure || !_divEnabled || _keyed || _radio.DiversityAttenuationTrialIsActive()
                || context.Config.Output != DiversityOutput.Combined)
                return new(null);
            var comparison = new DiversityComparison(antenna.Value,
                Environment.TickCount64 + DiversityComparisonTimeoutMs, context);
            Volatile.Write(ref _diversityComparison, comparison);
            if (!_radio.DiversityMeasurementIsCurrent(context) || _radio.DiversityAttenuationTrialIsActive())
            {
                Interlocked.CompareExchange(ref _diversityComparison, null, comparison);
                return new(null);
            }
            return new(antenna, DiversityComparisonTimeoutMs);
        }
    }

    internal void StopDiversityTracking()
    {
        lock (_diversityComparisonGate)
        {
            Interlocked.Increment(ref _diversityTrackingGeneration);
            Volatile.Write(ref _diversityAutoSelection, null);
            Volatile.Write(ref _diversityImpulseFit, null);
            _diversityTrackingTrial?.Cancel();
        }
    }

    // Called under the tracking gate only after an enabled adaptive check.
    // Renew only the limiter lease. Never extend an earlier speech calibration.
    private void MonitorUncalibratedCrashes(DiversityMeasurementContext context, long generation, int sampleRate)
    {
        if (!context.CanMeasure || context.Config.Output != DiversityOutput.Combined || _keyed
            || generation != Interlocked.Read(ref _diversityTrackingGeneration)
            || !_radio.DiversityMeasurementIsCurrent(context) || _radio.DiversityMeasurementInputOverloaded(context)) return;

        long now = Environment.TickCount64;
        var previous = Volatile.Read(ref _diversityImpulseFit);
        if (previous is not null && previous.Context == context && previous.Guard.SampleRate == sampleRate
            && previous.EndsAtMs > now)
        {
            if (previous.Guard.LimitOnly)
                Interlocked.CompareExchange(ref _diversityImpulseFit, previous with { EndsAtMs = now + 12_000 }, previous);
            return;
        }
        var fit = new DiversityImpulseFit(context, new DiversityImpulseGuard(sampleRate, null), now + 12_000, Adaptive: true);
        Volatile.Write(ref _diversityImpulseFit, fit);
        if (_keyed || !_radio.DiversityMeasurementIsCurrent(context))
            Interlocked.CompareExchange(ref _diversityImpulseFit, null, fit);
        else _log.LogInformation("dsp.diversity.impulse outcome=limit-only context={Context} rateHz={RateHz}",
            context.TuningGeneration, sampleRate);
    }

    // Calibration belongs to the exact post-ATT input pair that yielded the
    // two independent voice measurements. A quiet poll never extends its life.
    private void UpdateImpulseFit(DiversityMeasurementContext context, long generation,
        DiversitySnrEstimator.Estimate estimate, int sampleRate, DiversityAttenuationPair? pair = null, bool adaptive = false)
    {
        if (estimate.CandidateDb.HasValue)
            context = context with { Config = context.Config with { Gain = estimate.Gain, PhaseDeg = estimate.PhaseDeg } };
        if (pair is { } pads)
            context = context with { Adc0Baseline = pads.Adc0, Adc1Baseline = pads.Adc1,
                Adc0Attenuation = pads.Adc0, Adc1Attenuation = pads.Adc1 };
        string? invalid = !context.CanMeasure ? "unavailable"
            : context.Config.Output != DiversityOutput.Combined ? "manual-output"
            : _keyed ? "tx" : generation != Interlocked.Read(ref _diversityTrackingGeneration) ? "stopped"
            : !_radio.DiversityMeasurementIsCurrent(context) ? "changed-context"
            : _radio.DiversityMeasurementInputOverloaded(context) ? "overload" : null;
        if (estimate.VoiceTransfer is not { } transfer || invalid is not null)
        {
            if (adaptive && invalid is null)
            {
                if (Volatile.Read(ref _diversityImpulseFit) is { Guard.LimitOnly: false })
                    Volatile.Write(ref _diversityImpulseFit, null);
                MonitorUncalibratedCrashes(context, generation, sampleRate);
            }
            else Volatile.Write(ref _diversityImpulseFit, null);
            LogFit(invalid ?? estimate.VoiceTransferRejection ?? "single-observed");
            return;
        }
        DiversityBandSession? session = null;
        var plan = estimate.AdaptivePlan;
        if (plan is not null)
        {
            var previous = Volatile.Read(ref _diversityImpulseFit);
            if (previous?.Session is { } running && previous.Context == context
                && previous.Guard.SampleRate == sampleRate && previous.EndsAtMs > Environment.TickCount64)
            {
                if (!ReferenceEquals(previous.Plan?.Bands, plan.Bands)) running.Update(plan);
                session = running;
            }
            else session = new DiversityBandSession(sampleRate, plan);
            _log.LogInformation("dsp.diversity.bands count={Bands} matchedNoiseReductionDb={Noise:F2} voiceChangeDb={Voice:F2} snrGainDb={Gain:F2}",
                plan.Bands.Length, plan.NoiseReductionDb, plan.VoiceChangeDb, plan.SnrImprovementDb);
        }
        var fit = new DiversityImpulseFit(context, new DiversityImpulseGuard(sampleRate, transfer),
            Environment.TickCount64 + 12_000, session, plan, adaptive);
        Volatile.Write(ref _diversityImpulseFit, fit);
        if (_keyed || generation != Interlocked.Read(ref _diversityTrackingGeneration)
            || !_radio.DiversityMeasurementIsCurrent(context))
        {
            Interlocked.CompareExchange(ref _diversityImpulseFit, null, fit);
            LogFit("changed-before-arming");
        }
        else LogFit("armed");

        void LogFit(string outcome) => _log.LogInformation(
            "dsp.diversity.impulse outcome={Outcome} voiceAdc0MinusAdc1Db={VoiceRatioDb:F2} phaseDeg={PhaseDeg:F1} fitReject={FitReject} context={Context} rateHz={RateHz} adc0={Adc0} adc1={Adc1} reference={Reference}",
            outcome, estimate.AntennaSignalRatioDb, estimate.VoiceSteeringPhaseDeg,
            estimate.VoiceTransferRejection ?? (estimate.VoicePrimaryRx.HasValue ? "single-observed" : "none"),
            context.TuningGeneration, sampleRate, context.Adc0Attenuation, context.Adc1Attenuation, context.Config.ReferenceRx);
    }

    // Only the post-capture output selector changes. Neither the radio's saved
    // weights nor the two synchronized input streams depend on this override.
    private void UpdateListeningAntenna(DiversityMeasurementContext context, long generation,
        DiversitySnrEstimator.VoiceListeningDecision? decision)
    {
        if (generation != Interlocked.Read(ref _diversityTrackingGeneration) || _keyed || !context.CanMeasure
            || context.Config.Output != DiversityOutput.Combined || !_radio.DiversityMeasurementIsCurrent(context)
            || _radio.DiversityMeasurementInputOverloaded(context) || CurrentSelection(ref _diversityComparison) is not null) return;
        int? previous = ReportedListeningAntenna();
        int? next = previous;
        if (decision is not null && (previous.HasValue ? decision.ClearSoloLead : decision.BeatsMix))
            next = decision.Antenna;
        var selection = next.HasValue ? new DiversityComparison(next.Value,
            Environment.TickCount64 + DiversityComparisonTimeoutMs, context) : null;
        Volatile.Write(ref _diversityAutoSelection, selection);
        if (selection is not null && (_keyed || !_radio.DiversityMeasurementIsCurrent(context)
            || generation != Interlocked.Read(ref _diversityTrackingGeneration)))
            Interlocked.CompareExchange(ref _diversityAutoSelection, null, selection);
    }

    private DiversityComparison? CurrentSelection(ref DiversityComparison? slot)
    {
        if (Volatile.Read(ref slot) is not { } comparison) return null;
        if (Environment.TickCount64 < comparison.EndsAtMs && !_keyed) return comparison;
        Interlocked.CompareExchange(ref slot, null, comparison);
        return null;
    }

    private DiversityBandPlan? ActiveBandPlan() =>
        Volatile.Read(ref _diversityImpulseFit) is { Plan: { } plan } fit
            && !_keyed && Environment.TickCount64 < fit.EndsAtMs && DiversityFitReady() ? plan : null;

    private int? ReportedListeningAntenna() =>
        ReportedDiversityComparisonAntenna().HasValue || ActiveBandPlan() is not null
            ? null : ReportedSelection(ref _diversityAutoSelection);

    private int? ReportedDiversityComparisonAntenna()
        => ReportedSelection(ref _diversityComparison);

    private int? ReportedSelection(ref DiversityComparison? slot)
    {
        if (CurrentSelection(ref slot) is not { } comparison) return null;
        if (_radio.DiversityMeasurementIsCurrent(comparison.Context)) return comparison.Antenna;
        Interlocked.CompareExchange(ref slot, null, comparison);
        return null;
    }

    internal DiversityOutput EffectiveDiversityOutput()
    {
        if (_divOutput != DiversityOutput.Combined) return _divOutput;
        var comparison = CurrentSelection(ref _diversityComparison);
        if (comparison is null && ActiveBandPlan() is null) comparison = CurrentSelection(ref _diversityAutoSelection);
        if (comparison is null) return _divOutput;
        return comparison.Antenna == _divReferenceRx ? DiversityOutput.Reference : DiversityOutput.Source;
    }

    private void ValidateDiversitySnrCapture()
    {
        if (Volatile.Read(ref _diversityImpulseFit) is { } fit && !_radio.DiversityMeasurementIsCurrent(fit.Context))
            Interlocked.CompareExchange(ref _diversityImpulseFit, null, fit);
        if (Volatile.Read(ref _diversitySnrCapture) is { } active
            && !_radio.DiversityMeasurementIsCurrent(active.Context))
            active.Capture.Invalidate();
        if (Volatile.Read(ref _diversityComparison) is { } comparison
            && !_radio.DiversityMeasurementIsCurrent(comparison.Context))
            Interlocked.CompareExchange(ref _diversityComparison, null, comparison);
        if (Volatile.Read(ref _diversityAutoSelection) is { } selection
            && !_radio.DiversityMeasurementIsCurrent(selection.Context))
            Interlocked.CompareExchange(ref _diversityAutoSelection, null, selection);
    }

    private void CaptureDiversitySnr(in Zeus.Protocol2.IqFrame frame)
    {
        if (Volatile.Read(ref _diversitySnrCapture) is not { } active) return;
        if (_keyed || !_divEnabled)
            active.Capture.Invalidate();
        else
            active.Capture.Capture(in frame, active.TrainNull);
    }
}
