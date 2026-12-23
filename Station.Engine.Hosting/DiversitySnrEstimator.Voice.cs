// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Contracts;
using Zeus.Server.Tdoa;

namespace Zeus.Server;

internal static partial class DiversitySnrEstimator
{
    internal readonly record struct VoiceRejection(string Gate, string? Training = null, string? Validation = null);

    // Keep only verified, full-passband covariance from one speech episode.
    // A manual listen may then validate it on a separate, later episode.
    internal sealed class VoiceEvidenceHistory
    {
        private (Power Signal, Power Noise)? _previous;
        private bool _previousWasTraining;
        internal bool JoinedCaptures { get; private set; }

        internal void Clear()
        {
            _previous = null;
            JoinedCaptures = false;
        }

        internal void JoinComplementaryPartitions(ref (Power Signal, Power Noise)? training,
            ref (Power Signal, Power Noise)? validation, string trainingGate, string validationGate)
        {
            var previous = _previous;
            Clear();
            if (training.HasValue == validation.HasValue) return;
            bool trainingPassed = training.HasValue;
            // A quiet half may have missed a syllable. An ambiguous tone or
            // conflicting spatial evidence must not be replaced by older data.
            if ((trainingPassed ? validationGate : trainingGate) != "LowActivityContrast") return;
            var current = training ?? validation;
            if (previous.HasValue && _previousWasTraining != trainingPassed)
            {
                training = previous;
                validation = current;
                JoinedCaptures = true;
                return;
            }
            _previous = current;
            _previousWasTraining = trainingPassed;
        }
    }

    internal static bool SameVoiceSteering(double? previous, double? next) =>
        previous is double before && next is double after
        && Math.Abs(Math.IEEERemainder(after - before, 360)) <= 30;

    internal sealed record VoiceSoloFallback(int ReferenceRx, double SnrDb);

    // Estimate the physical voltage ratio B/A from wanted speech above the
    // pause covariance. A noise-only input cannot stand in for a voice.
    private static (Complex? Transfer, string? Rejection) ReliableVoiceTransfer(Power fit, Power test, Power pooled)
    {
        static bool Coherent(Power p) => p.A > 0 && p.B > 0
            && p.Cross.Magnitude >= 0.65 * Math.Sqrt(p.A * p.B);
        if (!Coherent(fit) || !Coherent(test)) return (null, "low-coherence");
        if (!DiversityImpulseGuard.SupportsRatio(fit.B / fit.A) || !DiversityImpulseGuard.SupportsRatio(test.B / test.A))
            return (null, "outside-24dB");
        if (!SameVoiceSteering(fit.Cross.Phase * 180 / Math.PI, test.Cross.Phase * 180 / Math.PI))
            return (null, "phase-drift");
        if (Math.Abs(10 * Math.Log10((fit.B / fit.A) / (test.B / test.A))) > 3)
            return (null, "level-drift");
        return (Complex.FromPolarCoordinates(Math.Sqrt(pooled.B / pooled.A), pooled.Cross.Phase), null);
    }

    // A missing decision means the partitions disagree or are too close.
    // A decision with no antenna means the existing combined mix won.
    internal sealed record VoiceListeningDecision(int? Antenna, bool ClearSoloLead = true, bool BeatsMix = true);

    private static VoiceListeningDecision? VerifyVoiceOutput(
        (double? First, double? Second, double? Mix) fit,
        (double? First, double? Second, double? Mix) heldOut,
        (double? First, double? Second, double? Mix) pooled)
    {
        if (pooled.First is null && pooled.Second is null) return null;
        int better = (pooled.First ?? double.NegativeInfinity) >= (pooled.Second ?? double.NegativeInfinity) ? 0 : 1;
        bool clearLead = true;
        bool soloWins = true;
        bool mixWins = true;
        foreach (var scores in new[] { fit, heldOut, pooled })
        {
            if ((better == 0 ? scores.First : scores.Second) is not double solo) return null;
            double other = (better == 0 ? scores.Second : scores.First) ?? double.NegativeInfinity;
            clearLead &= solo >= other + MinimumImprovementDb;
            soloWins &= scores.Mix is null || solo > scores.Mix;
            mixWins &= scores.Mix >= Math.Max(solo, other) + MinimumImprovementDb;
        }
        if (mixWins) return new(Antenna: null);
        // Even when the mix and the better solo tie, the other antenna
        // may be far behind and should not remain the audible selection.
        return soloWins || clearLead ? new(better, clearLead, soloWins) : null;
    }

    // Physical antenna order, on the independent partition. Speech is the
    // excess in active windows above the quiet-window background.
    internal sealed record HeldOutVoicePower(Power Speech, Power Quiet, Power? TrainingQuiet, int BetterRx)
    {
        internal double? AntennaSnr(int antenna) => antenna == 0 ? ToDb(Speech.A, Quiet.A) : ToDb(Speech.B, Quiet.B);

        internal DiversityVoicePower Describe(int referenceRx, double gain, double phaseDeg)
        {
            double correlation = Quiet.Cross.Magnitude / Math.Sqrt(Quiet.A) / Math.Sqrt(Quiet.B);
            double? coherenceSquared = double.IsFinite(correlation) ? Math.Clamp(correlation * correlation, 0, 1) : null;
            // Hold the better antenna's coefficient at unity so changing the
            // gain convention alone cannot make both voice and noise look quieter.
            var speech = BetterRx == 0 ? Speech : Speech.Swap();
            var quiet = BetterRx == 0 ? Quiet : Quiet.Swap();
            // Fit the attainable minimum quiet power using training pauses alone.
            // Report the predicted noise and voice effects on the held-out IQ.
            DiversityVoiceNullProbe? probe = null;
            if (TrainingQuiet is { } training)
            {
                var fit = BetterRx == 0 ? training : training.Swap();
                var subtraction = -Complex.Conjugate(fit.Cross) / fit.B;
                if (double.IsFinite(subtraction.Magnitude) && subtraction.Magnitude > 0)
                {
                    double amplitude = referenceRx == BetterRx ? Math.Min(MaximumGain, subtraction.Magnitude)
                        : Math.Max(1 / MaximumGain, subtraction.Magnitude);
                    var corrected = Complex.FromPolarCoordinates(amplitude, subtraction.Phase);
                    var programmed = referenceRx == BetterRx ? corrected : Complex.One / corrected;
                    probe = new(programmed.Magnitude, programmed.Phase * 180 / Math.PI,
                        ToDb(speech.WithWeight(corrected), speech.A), ToDb(quiet.WithWeight(corrected), quiet.A));
                }
            }
            if (referenceRx != BetterRx && gain == 0)
                return new(BetterRx + 1, coherenceSquared, null, null, probe);
            var weight = Complex.FromPolarCoordinates(gain, phaseDeg * Math.PI / 180);
            if (referenceRx != BetterRx) weight = Complex.One / weight;
            return new(BetterRx + 1, coherenceSquared, ToDb(speech.WithWeight(weight), speech.A),
                ToDb(quiet.WithWeight(weight), quiet.A), probe);
        }
    }

    internal static Estimate? AnalyzeVoice(DiversitySnrCapture capture, int sampleRateHz,
        double lowHz, double highHz, DiversityConfig config, CancellationToken token,
        (long Low, long High) speechBand, Action<VoiceRejection>? reportRejection = null, VoiceEvidenceHistory? history = null,
        bool useAdjacentNoise = false, Action<DiversityVoiceWeightScore>? reportWeight = null, bool adaptiveBands = false,
        DiversityBandPlan? incumbentBands = null, Complex? autoNullWeight = null, Complex? passbandAutoWeight = null,
        bool allowShortPauses = false)
    {
        int n = capture.WindowSize;
        double hzPerBin = (double)sampleRateHz / n;
        int first = (int)Math.Clamp(Math.Ceiling(lowHz / hzPerBin), -n / 2, n / 2 - 1);
        int last = (int)Math.Clamp(Math.Floor(highHz / hzPerBin), -n / 2, n / 2 - 1);
        if (last - first + 1 < MinimumPassbandBins) return Reject("InsufficientBins");

        var tiles = useAdjacentNoise ? AdjacentNoiseTiles(first, last, n, hzPerBin) : [];
        int wideFirst = tiles.Length == 0 ? first : Math.Min(first, tiles.Min(tile => tile.First));
        int wideLast = tiles.Length == 0 ? last : Math.Max(last, tiles.Max(tile => tile.Last));
        var wideWindows = MeasureSpectralWindows(capture, wideFirst, wideLast, token);
        var windows = tiles.Length == 0 ? wideWindows : wideWindows.Select(row =>
            row[(first - wideFirst)..(last - wideFirst + 1)]).ToArray();
        if (windows.Length < DiversitySnrCapture.VoiceWindowCount) return Reject("InsufficientWindows");
        // In a wide SSB filter a strong signal near its skirt can mask the
        // difference between syllables and pauses. Use the portion carrying
        // speech to rank windows, then evaluate the mix across the whole filter.
        Range activityBins = Range.All;
        double start = Math.Max(first, Math.Ceiling(speechBand.Low / hzPerBin));
        double end = Math.Min(last, Math.Floor(speechBand.High / hzPerBin));
        if (end - start + 1 >= MinimumPassbandBins)
            activityBins = ((int)start - first)..((int)end - first + 1);
        var trainingWindows = windows.Where((_, i) => i / 2 % 2 == 0).ToArray();
        var validationWindows = windows.Where((_, i) => i / 2 % 2 != 0).ToArray();
        var train = MeasurePartition(trainingWindows, false, out var trainActive, out var trainQuiet, out var trainingGate);
        var test = MeasurePartition(validationWindows, true, out var testActive, out var testQuiet, out var validationGate);
        if (trainingGate == "BroadbandActivity" || validationGate == "BroadbandActivity")
            return Reject("BroadbandActivity");
        history?.JoinComplementaryPartitions(ref train, ref test, trainingGate, validationGate);
        // A joined episode uses the current capture for validation. Neither
        // nuller may propose weights learned from those samples.
        var nulls = useAdjacentNoise && history?.JoinedCaptures != true
            ? AutoNullCandidates(autoNullWeight, passbandAutoWeight) : [];
        if (train is not { } fit || test is not { } validation)
        {
            if (adaptiveBands && useAdjacentNoise)
            {
                trainingWindows = WithoutStatic(trainingWindows, wideWindows, wideFirst, tiles, first, validation: false);
                validationWindows = WithoutStatic(validationWindows, wideWindows, wideFirst, tiles, first, validation: true);
            }
            if (AnalyzeVoiceNoiseReference(trainingWindows, validationWindows, activityBins, hzPerBin, config, token,
                requireQuieterMix: useAdjacentNoise, reportWeight, nulls, allowShortPauses) is { } subtraction)
            {
                history?.Clear();
                if (incumbentBands is not null) return Reject("UnverifiedIncumbent");
                return subtraction;
            }
            return Reject("SpeechEvidence", trainingGate, validationGate);
        }

        // Reception of the same voice should produce consistent phase across
        // the two disjoint captures even when its syllables have different power.
        bool phaseDisagrees = history?.JoinedCaptures == true
            ? !SameVoiceSteering(fit.Signal.Cross.Phase * 180 / Math.PI, validation.Signal.Cross.Phase * 180 / Math.PI)
            : (fit.Signal.Cross * Complex.Conjugate(validation.Signal.Cross)).Real
                < 0.5 * fit.Signal.Cross.Magnitude * validation.Signal.Cross.Magnitude;
        if (phaseDisagrees) return Reject("PhaseDisagreement");

        // With stationary background, adding a voice cannot lower mean power
        // through a fixed linear mix. A changing antenna noise path can make
        // the excess covariance look strongly coherent but physically invalid.
        // Probe the fitted voice-null direction on both independent partitions
        // before projecting away a small covariance estimation error.
        var nullWeight = -Math.Sqrt(fit.Signal.A / fit.Signal.B)
            * Complex.Conjugate(fit.Signal.Cross) / fit.Signal.Cross.Magnitude;
        if (fit.Signal.WithWeight(nullWeight) < -0.12 * fit.Noise.WithWeight(nullWeight)
            && validation.Signal.WithWeight(nullWeight) < -0.12 * validation.Noise.WithWeight(nullWeight))
            return Reject("ChangingBackground");

        fit.Signal = BoundVoiceCross(fit.Signal);
        validation.Signal = BoundVoiceCross(validation.Signal);
        int betterRx = ToDb(validation.Signal.B, validation.Noise.B) > ToDb(validation.Signal.A, validation.Noise.A) ? 1 : 0;
        int betterOnFit = ToDb(fit.Signal.B, fit.Noise.B) > ToDb(fit.Signal.A, fit.Noise.A) ? 1 : 0;
        var heldOutPower = new HeldOutVoicePower(validation.Signal, validation.Noise,
            betterRx == betterOnFit ? fit.Noise : null, betterRx);
        var signal = fit.Signal + validation.Signal;
        var noise = fit.Noise + validation.Noise;
        var (transfer, transferRejection) = ReliableVoiceTransfer(fit.Signal, validation.Signal, signal);
        double? antenna1 = ToDb(signal.A, noise.A);
        double? antenna2 = ToDb(signal.B, noise.B);
        double? antennaSignalRatio = ToDb(signal.A, signal.B);
        double steeringPhase = signal.Cross.Phase * 180 / Math.PI;
        var current = Complex.FromPolarCoordinates(config.Gain, config.PhaseDeg * Math.PI / 180);
        if (config.ReferenceRx == 1)
        {
            (signal, noise) = (signal.Swap(), noise.Swap());
            fit = (fit.Signal.Swap(), fit.Noise.Swap());
            validation = (validation.Signal.Swap(), validation.Noise.Swap());
        }

        double? combined = Snr(signal, noise, current);
        double? testCombined = Snr(validation.Signal, validation.Noise, current);
        var testFirst = ToDb(validation.Signal.A, validation.Noise.A);
        var testSecond = ToDb(validation.Signal.B, validation.Noise.B);
        double testSolo = BestAvailable(null, testFirst, testSecond);
        double? fitCombined = Snr(fit.Signal, fit.Noise, current);
        var fitFirst = ToDb(fit.Signal.A, fit.Noise.A);
        var fitSecond = ToDb(fit.Signal.B, fit.Noise.B);
        var listening = VerifyVoiceOutput(
            config.ReferenceRx == 0 ? (fitFirst, fitSecond, fitCombined) : (fitSecond, fitFirst, fitCombined),
            config.ReferenceRx == 0 ? (testFirst, testSecond, testCombined) : (testSecond, testFirst, testCombined),
            (antenna1, antenna2, combined));
        var measurement = new Estimate(antenna1, antenna2, combined, null, config.Gain, config.PhaseDeg,
            AntennaSignalRatioDb: antennaSignalRatio, HeldOutCombinedDb: testCombined, HeldOutBestSoloDb: testSolo,
            VoiceSteeringPhaseDeg: steeringPhase, VoicePower: heldOutPower, ListeningDecision: listening,
            VoiceTransfer: transfer, VoiceTransferRejection: transferRejection);
        if (useAdjacentNoise)
        {
            ReportVoiceWeight(reportWeight, "incumbent", "comparison", current, fit, validation, config.ReferenceRx);
            // A joined fit came from an earlier capture. Only its own in-band
            // pauses can be used as training evidence for that speech episode.
            var guards = history?.JoinedCaptures == true ? [] : QuietAdjacentTiles(
                wideWindows, wideFirst, tiles, fit.Noise, trainQuiet.Length, config.ReferenceRx, last - first + 1, hzPerBin);
            return WithBands(FitQuietVoiceMix(guards, fit, validation, current, config.ReferenceRx, measurement,
                reportWeight, nulls) ?? measurement);
        }
        var weight = OptimizeWeight(fit.Signal, fit.Noise, current);
        double? fitAfter = Snr(fit.Signal, fit.Noise, weight);
        double? testAfter = Snr(validation.Signal, validation.Noise, weight);
        double? totalAfter = Snr(signal, noise, weight);
        double fitBefore = BestAvailable(fitCombined, fitFirst, fitSecond);
        if (!(fitAfter - fitBefore >= MinimumImprovementDb
            && testAfter - Math.Max(testSolo, testCombined ?? double.NegativeInfinity) >= MinimumImprovementDb
            && totalAfter - BestAvailable(combined, antenna1, antenna2) >= MinimumImprovementDb))
        {
            // Select one physical antenna only if it independently beats the
            // current mix and the other branch on both sample partitions.
            var fallback = config.ReferenceRx == 1
                ? FindSolo(1, fitFirst, fitSecond, testFirst, testSecond, antenna2, antenna1)
                    ?? FindSolo(0, fitSecond, fitFirst, testSecond, testFirst, antenna1, antenna2)
                : FindSolo(0, fitFirst, fitSecond, testFirst, testSecond, antenna1, antenna2)
                    ?? FindSolo(1, fitSecond, fitFirst, testSecond, testFirst, antenna2, antenna1);
            return WithBands(measurement with { VoiceFallback = fallback });
        }

        return WithBands(measurement with
        {
            CandidateDb = totalAfter,
            HeldOutCandidateDb = testAfter,
            Gain = weight.Magnitude,
            PhaseDeg = weight.Phase * 180 / Math.PI,
        });

        (Power Signal, Power Noise)? MeasurePartition(SpectralBin[][] partition, bool heldOut,
            out int[] active, out int[] quiet, out string gate)
        {
            // Select pauses independently on each half, before scoring any mix.
            // A short gap can leave speech in the bottom quartile. Only a failed
            // quiet floor permits one retry, with equally many active windows.
            int? retrySize = null;
            while (true)
            {
                var speech = MeasureSpeech(partition, hzPerBin, out active, out quiet, out gate,
                    activityBins, projectCross: false, rejectFlatBurst: useAdjacentNoise, retrySize);
                if (!useAdjacentNoise || speech is null) return speech;
                // A wideband burst can mimic speech. Check the same windows
                // outside the filter on both the original and shortened fit.
                if (TracksWidebandBurst(wideWindows, wideFirst, tiles, speech.Value.Signal,
                    last - first + 1, active, quiet, heldOut))
                {
                    gate = "BroadbandActivity";
                    return null;
                }
                if (HasQuietFloor(partition, quiet, activityBins, requireAll: retrySize.HasValue)) return speech;
                if (!allowShortPauses || quiet.Length <= MinimumPauseWindows)
                {
                    gate = "UncertainPauses";
                    return null;
                }
                retrySize = MinimumPauseWindows;
            }
        }

        Estimate? WithBands(Estimate scalar)
        {
            // Do not reuse the window indexes of a different speech episode.
            if (!adaptiveBands || history?.JoinedCaptures == true || transfer is null
                || lowHz < -6000 || highHz > 6000 || highHz - lowHz < 800
                || config.Output != DiversityOutput.Combined
                || (!useAdjacentNoise && (!HasQuietFloor(trainingWindows, trainQuiet, activityBins)
                    || !HasQuietFloor(validationWindows, testQuiet, activityBins))))
                return incumbentBands is null ? scalar : Reject("UnverifiedIncumbent");
            var plan = FitAdaptiveBands(first, hzPerBin, lowHz, highHz, config, scalar,
                trainingWindows, trainActive, trainQuiet, validationWindows, testActive, testQuiet);
            var proposed = plan is null ? scalar : scalar with { AdaptivePlan = plan };
            return incumbentBands is null ? proposed : CompareAudiblePlan(first, hzPerBin, config, measurement,
                incumbentBands, proposed, trainingWindows, trainActive, trainQuiet, validationWindows, testActive, testQuiet)
                ?? Reject("UnverifiedIncumbent");
        }

        Estimate? Reject(string gate, string? training = null, string? validation = null)
        {
            if (gate != "SpeechEvidence") history?.Clear();
            reportRejection?.Invoke(new(gate, training, validation));
            return null;
        }

        VoiceSoloFallback? FindSolo(int physical, double? fitSolo, double? otherFit, double? testSolo, double? otherTest,
            double? totalSolo, double? otherTotal) =>
            BeatsBoth(fitSolo, otherFit, fitCombined)
            && BeatsBoth(testSolo, otherTest, testCombined)
            && BeatsBoth(totalSolo, otherTotal, combined)
            && totalSolo is double verified ? new(physical, verified) : null;

        static bool BeatsBoth(double? solo, double? other, double? mixed) =>
            solo is double winner && other is double runnerUp && mixed is double currentMix
            && winner >= Math.Max(runnerUp, currentMix) + MinimumImprovementDb;
    }

    // Diagnostic scoring uses the same disjoint held-out speech and quiet matrices
    // for each visited coefficient. These values never feed the training objective.
    private static void ReportVoiceWeight(Action<DiversityVoiceWeightScore>? report, string stage, string outcome,
        Complex weight, (Power Signal, Power Noise) fit, (Power Signal, Power Noise) test, int referenceRx,
        int? onlyPhysical = null, int? lowHz = null, int? highHz = null)
    {
        if (report is null || !double.IsFinite(weight.Magnitude) || weight.Magnitude > MaximumGain + 1e-12) return;
        var a = ToDb(test.Signal.A, test.Noise.A);
        var b = ToDb(test.Signal.B, test.Noise.B);
        int? physical = onlyPhysical;
        if (physical is null && (a.HasValue || b.HasValue))
            physical = a == b ? 0 : a.HasValue && (!b.HasValue || a > b) ? referenceRx : 1 - referenceRx;
        double? solo = physical.HasValue ? physical == referenceRx ? a : b : null;
        bool excludesOnlyVoice = onlyPhysical is { } only && only != referenceRx && weight == Complex.Zero;
        double? combined = excludesOnlyVoice ? null : Snr(test.Signal, test.Noise, weight);
        string scope = !solo.HasValue ? "unavailable" : onlyPhysical.HasValue || !a.HasValue || !b.HasValue ? "single-observed" : "both";
        report(new(stage, outcome, weight.Magnitude, weight.Phase * 180 / Math.PI, solo.HasValue ? physical + 1 : null, solo,
            combined, combined - solo, excludesOnlyVoice ? null : Snr(fit.Signal, fit.Noise, weight),
            scope, lowHz, highHz));
    }

    private static Power BoundVoiceCross(Power signal)
    {
        double crossMagnitude = signal.Cross.Magnitude;
        double physicalLimit = Math.Sqrt(signal.A * signal.B);
        return signal with { Cross = signal.Cross * (Math.Min(crossMagnitude, physicalLimit) / crossMagnitude) };
    }

    private static (Power Signal, Power Noise)? MeasureSpeech(SpectralBin[][] windows, double hzPerBin,
        out int[] active, out int[] quiet, out string gate, Range? activityBins = null, bool projectCross = true,
        bool rejectFlatBurst = false, int? retrySize = null)
    {
        active = [];
        quiet = [];
        var totals = new Power[windows.Length];
        var activity = activityBins ?? Range.All;
        for (int i = 0; i < windows.Length; i++)
        {
            foreach (var bin in windows[i].AsSpan(activity))
                totals[i] += bin.Power;
        }
        double typicalA = totals.Select(power => power.A).Order().ElementAt(totals.Length / 2);
        double typicalB = totals.Select(power => power.B).Order().ElementAt(totals.Length / 2);
        if (typicalA <= 0 || typicalB <= 0)
        {
            gate = "MissingInputPower";
            return null;
        }

        // Compare periods of speech and pauses. Rank both antennas on a
        // common scale so the louder RF input does not choose the windows.
        var sorted = Enumerable.Range(0, windows.Length)
            .OrderBy(i => totals[i].A / typicalA + totals[i].B / typicalB).ToArray();
        int groupSize = retrySize ?? windows.Length / 4;
        quiet = sorted[..groupSize];
        active = sorted[^groupSize..];
        double QuietScore(int i) => totals[i].A / typicalA + totals[i].B / typicalB;
        if (QuietScore(active[0]) < 1.22 * QuietScore(quiet[^1]))
        {
            gate = "LowActivityContrast";
            return null;
        }

        Power signal = default, noise = default;
        var excess = new Power[windows[0].Length];
        for (int k = 0; k < excess.Length; k++)
        {
            Power quietPower = default, activePower = default;
            for (int j = 0; j < groupSize; j++)
            {
                quietPower += windows[quiet[j]][k].Power;
                activePower += windows[active[j]][k].Power;
            }
            noise += quietPower;
            excess[k] = activePower - quietPower;
            signal += excess[k];
        }

        // Excess covariance can be indefinite because the background is
        // independently sampled. Require coherent energy on both branches,
        // then bound its cross term to the physical covariance limit.
        bool weakA = signal.A < 0.12 * noise.A, weakB = signal.B < 0.12 * noise.B;
        if (weakA || weakB)
        {
            gate = weakA && weakB ? "LowExcessBothAntennas" : weakA ? "LowExcessAntenna1" : "LowExcessAntenna2";
            return null;
        }
        double coherenceLimit = Math.Sqrt(signal.A * signal.B);
        double crossMagnitude = signal.Cross.Magnitude;
        if (!(coherenceLimit > 0 && crossMagnitude >= 0.55 * coherenceLimit))
        {
            gate = "LowCoherence";
            return null;
        }

        // Reject activity dominated by a single narrow feature or tones whose
        // phase agrees only after summing. Project onto the measured voice phase.
        var phase = Complex.Conjugate(signal.Cross) / crossMagnitude;
        if (rejectFlatBurst)
        {
            // Effective occupied fraction of the coherent excess, not the raw
            // spectrum. A flat common burst fills nearly every bin, even when
            // it is confined to the receive filter. Keep signed projections:
            // clipping low-SNR bins to zero would bias the flatness estimate.
            double sum = 0, squares = 0;
            var core = excess.AsSpan(activity);
            foreach (var power in core)
            {
                double value = (power.Cross * phase).Real;
                sum += value;
                squares += value * value;
            }
            if (sum > 0 && sum * sum >= 0.75 * core.Length * squares)
            {
                gate = "FlatBroadbandActivity";
                return null;
            }
        }
        var coherent = excess.Select(power => Math.Max(0, (power.Cross * phase).Real)).ToArray();
        int narrowBins = Math.Max(1, (int)Math.Ceiling(110 / hzPerBin));
        double narrowEnergy = 0, strongestNarrow = 0;
        for (int k = 0; k < coherent.Length; k++)
        {
            narrowEnergy += coherent[k];
            if (k >= narrowBins) narrowEnergy -= coherent[k - narrowBins];
            strongestNarrow = Math.Max(strongestNarrow, narrowEnergy);
        }
        if (strongestNarrow > 0.48 * crossMagnitude)
        {
            gate = "NarrowFeature";
            return null;
        }
        gate = "Passed";

        return (projectCross ? BoundVoiceCross(signal) : signal, noise);
    }

    private static SpectralBin[][] MeasureSpectralWindows(DiversitySnrCapture capture, int first, int last,
        CancellationToken token)
    {
        int n = capture.WindowSize;
        var bins = new SpectralBin[capture.Antenna1.Length / (2 * n)][];
        var a = new Complex[n];
        var b = new Complex[n];
        var window = new double[n];
        for (int i = 0; i < n; i++)
            window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));

        for (int w = 0; w < bins.Length; w++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < n; i++)
            {
                int sample = 2 * (w * n + i);
                a[i] = new Complex(capture.Antenna1[sample], capture.Antenna1[sample + 1]) * window[i];
                b[i] = new Complex(capture.Antenna2[sample], capture.Antenna2[sample + 1]) * window[i];
            }

            TdoaPairAnalyzer.Fft(a, inverse: false, token);
            TdoaPairAnalyzer.Fft(b, inverse: false, token);
            bins[w] = new SpectralBin[last - first + 1];
            for (int k = first; k <= last; k++)
                bins[w][k - first] = new(a[(k + n) % n], b[(k + n) % n]);
        }
        return bins;
    }
}
