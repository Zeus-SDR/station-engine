// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Numerics;
using Zeus.Contracts;
using Zeus.Protocol2;
using Zeus.Server.Tdoa;

namespace Zeus.Server;

internal sealed class DiversitySnrCapture
{
    internal const int WindowCount = 8;
    internal const int VoiceWindowCount = 48;
    internal static int WindowSizeFor(int sampleRateHz, double passbandWidthHz) =>
        (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(
            Math.Ceiling(sampleRateHz / Math.Clamp(passbandWidthHz / 24, 8, 24)), 256, 131072));

    private readonly int _sampleRateHz;
    internal int WindowSize { get; }
    internal double[] Antenna1 { get; }
    internal double[] Antenna2 { get; }

    internal DiversitySnrCapture(int sampleRateHz, double passbandWidthHz, int windowCount = WindowCount)
    {
        _sampleRateHz = sampleRateHz;
        WindowSize = WindowSizeFor(sampleRateHz, passbandWidthHz);
        Antenna1 = new double[2 * windowCount * WindowSize];
        Antenna2 = new double[Antenna1.Length];
    }

    // Only reuse the sample storage after the previous complete window has been
    // analyzed. A late packet still sees the old capture's completed task.
    private DiversitySnrCapture(DiversitySnrCapture previous, bool keepContinuity)
    {
        _sampleRateHz = previous._sampleRateHz;
        WindowSize = previous.WindowSize;
        Antenna1 = previous.Antenna1;
        Antenna2 = previous.Antenna2;
        if (keepContinuity)
        {
            _previousWindowEnded = previous._windowEnded;
            _previousSequence = previous._previousSequence;
        }
    }

    internal DiversitySnrCapture NextWindow() => new(this, keepContinuity: true);

    // A phrase timeout can leave a receive callback writing a partial capture.
    // Retire it under the writer lock before lending these arrays to another RF setting.
    internal DiversitySnrCapture RestartIndependent()
    {
        lock (_writer)
        {
            Completion.TrySetResult(false);
            return new(this, keepContinuity: false);
        }
    }
    private readonly object _writer = new();
    internal TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _samplesWritten;
    private volatile bool _invalidated;
    internal bool Invalidated => _invalidated;
    internal bool NearPreviousWindow { get; private set; }
    private long? _previousWindowEnded;
    private long _windowEnded;

    internal void Invalidate()
    {
        _invalidated = true;
        Completion.TrySetResult(false);
    }

    private uint _previousSequence;

    internal bool HasClippedInput(CancellationToken token)
    {
        // P2 samples are signed 24-bit values normalized by 2^23. Reject
        // samples at either exact rail without inferring clipping near it.
        const double positiveRail = 8388607.0 / 8388608.0;
        for (int i = 0; i < Antenna1.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (Antenna1[i] is <= -1 or >= positiveRail || Antenna2[i] is <= -1 or >= positiveRail)
                return true;
        }
        return false;
    }

    internal int TrainingBlockLength => 2 * WindowSize * 2; // two windows, interleaved I and Q
    internal delegate void TrainNull(ReadOnlySpan<double> antenna1, ReadOnlySpan<double> antenna2);

    internal void Capture(in IqFrame frame, TrainNull? trainNull = null)
    {
        lock (_writer) WriteFrame(in frame, trainNull);
    }

    private void WriteFrame(in IqFrame frame, TrainNull? trainNull)
    {
        if (Completion.Task.IsCompleted) return;
        var a = frame.InterleavedSamples.Span;
        var b = frame.DiversitySourceSamples.Span;
        if (b.IsEmpty)
        {
            if (_samplesWritten != 0) Completion.TrySetResult(false);
            return;
        }

        if (frame.SampleRateHz != _sampleRateHz || b.Length != a.Length || (a.Length & 1) != 0
            || (_samplesWritten != 0 && frame.Sequence != unchecked(_previousSequence + 1)))
        {
            Completion.TrySetResult(false);
            return;
        }

        // FFT processing leaves a short gap while the next capture is armed.
        // Bound it using both the receive clock and the radio packet sequence.
        if (_samplesWritten == 0 && _previousWindowEnded is long ended && a.Length >= 2)
        {
            uint skippedPackets = unchecked(frame.Sequence - _previousSequence - 1);
            NearPreviousWindow = Stopwatch.GetElapsedTime(ended) <= TimeSpan.FromSeconds(1)
                && skippedPackets <= _sampleRateHz / (a.Length / 2);
        }
        int length = Math.Min(a.Length, Antenna1.Length - _samplesWritten);
        a[..length].CopyTo(Antenna1.AsSpan(_samplesWritten));
        b[..length].CopyTo(Antenna2.AsSpan(_samplesWritten));
        if (trainNull is not null)
        {
            // Match AnalyzeVoice's alternating pairs of windows. A packet may
            // straddle a boundary. Never expose held-out IQ to the learner.
            int block = TrainingBlockLength;
            for (int i = 0; i < length;)
            {
                int offset = _samplesWritten + i;
                int count = Math.Min(length - i, block - offset % block);
                if (offset / block % 2 == 0)
                    trainNull(a.Slice(i, count), b.Slice(i, count));
                i += count;
            }
        }
        _samplesWritten += length;
        _previousSequence = frame.Sequence;
        if (_samplesWritten == Antenna1.Length)
        {
            _windowEnded = Stopwatch.GetTimestamp();
            Completion.TrySetResult(true);
        }
    }
}

internal enum DiversitySnrAction { Measure, Optimize, MatchAmplitude, NullCarrier }

internal static partial class DiversitySnrEstimator
{
    private const int ToneRadius = 2;
    private const int NoiseGuard = 4;
    private const int NoiseRadius = 32;
    internal const int MinimumPassbandBins = 17;
    private const double MinimumImprovementDb = 0.75;
    internal const double LocalSnrLossToleranceDb = 0.25;
    private const double MinimumCarrierSuppressionDb = 3;
    private const double MaximumGain = 5;
    private const double MinimumTargetToleranceBins = 1.5;
    internal sealed record Estimate(double? Antenna1Db, double? Antenna2Db, double? CombinedDb,
        double? CandidateDb, double Gain, double PhaseDeg, double? MatchedGain = null,
        double? MatchedSnrDb = null, double CarrierOffsetHz = 0, double? AntennaSignalRatioDb = null,
        double? HeldOutCombinedDb = null, double? HeldOutCandidateDb = null, double? HeldOutBestSoloDb = null,
        double? CarrierSuppressionDb = null, double? NullCombinedDb = null,
        double? CurrentCarrierNullDepthDb = null, double? CandidateCarrierNullDepthDb = null,
        bool HasReliableCarrierOnBothAntennas = false, double? CurrentCarrierBinPower = null,
        double? CandidateCarrierBinPower = null, PassbandSnr? Passband = null,
        bool UsedPassbandFallback = false, double? VoiceSteeringPhaseDeg = null,
        VoiceSoloFallback? VoiceFallback = null, int? VoicePrimaryRx = null, double? VoiceNoiseReductionDb = null,
        HeldOutVoicePower? VoicePower = null, string? NoiseFitSource = null,
        int? NoiseFitLowHz = null, int? NoiseFitHighHz = null,
        double? NoiseFitAdc1VoiceDeltaDb = null, double? NoiseFitAdc1NoiseDeltaDb = null,
        VoiceListeningDecision? ListeningDecision = null, Complex? VoiceTransfer = null,
        string? VoiceTransferRejection = null, DiversityBandPlan? AdaptivePlan = null,
        double? HeldOutIncumbentBandDb = null, bool RetainedBandPlan = false, VoiceScalarAudition? ScalarOverBands = null);

    internal sealed record VoiceScalarAudition(double CombinedDb, double Antenna1Db, double Antenna2Db);

    internal sealed record PassbandNoiseMask(int FirstBin, bool[] IncludedBins, int BandwidthBins);

    internal sealed record PassbandSnr(
        PassbandNoiseMask Mask, double? CombinedDb, double? HeldOutCombinedDb, double BestSoloDb, double HeldOutBestSoloDb,
        double? CandidateDb = null, double? HeldOutCandidateDb = null)
    {
        internal double? NoiseReductionDb => HeldOutCandidateDb - HeldOutCombinedDb;
    }

    private readonly record struct ToneLocation(int Bin, double FractionalBin);

    private readonly record struct SpectralBin(Complex A, Complex B)
    {
        internal Power Power => Power.From(A, B);
    }

    internal record struct Power(double A, double B, Complex Cross)
    {
        internal static Power From(Complex a, Complex b) =>
            new(a.Real * a.Real + a.Imaginary * a.Imaginary,
                b.Real * b.Real + b.Imaginary * b.Imaginary, Complex.Conjugate(a) * b);

        internal double WithWeight(Complex weight) =>
            A + (weight.Real * weight.Real + weight.Imaginary * weight.Imaginary) * B + 2 * (Cross * weight).Real;

        public static Power operator +(Power x, Power y) => new(x.A + y.A, x.B + y.B, x.Cross + y.Cross);

        internal Power Swap() => new(B, A, Complex.Conjugate(Cross));
        public static Power operator -(Power x, Power y) => new(x.A - y.A, x.B - y.B, x.Cross - y.Cross);
        internal Power Scale(double scale) => new(A * scale, B * scale, Cross * scale);
    }

    internal static Estimate? Analyze(DiversitySnrCapture capture, int sampleRateHz,
        double lowHz, double highHz, DiversityConfig config, DiversitySnrAction action, CancellationToken token,
        double? targetOffsetHz = null, int? targetToleranceHz = null, PassbandNoiseMask? passbandMask = null,
        bool searchPassband = false)
    {
        int n = capture.WindowSize;
        double hzPerBin = (double)sampleRateHz / n;
        int first = (int)Math.Clamp(Math.Ceiling(lowHz / hzPerBin), -n / 2, n / 2 - 1);
        int last = (int)Math.Clamp(Math.Floor(highHz / hzPerBin), -n / 2, n / 2 - 1);
        if (last - first + 1 < MinimumPassbandBins) return null;

        var bins = MeasureSpectralWindows(capture, first, last, token);

        int maximumToleranceHz = action == DiversitySnrAction.Measure ? 1000 : 150;
        double toleranceBins = Math.Max(MinimumTargetToleranceBins,
            Math.Clamp(targetToleranceHz ?? 0, 0, maximumToleranceHz) / hzPerBin);
        bool directedOptimize = action == DiversitySnrAction.Optimize && targetOffsetHz.HasValue;
        bool allowSingleAntenna = action == DiversitySnrAction.NullCarrier || directedOptimize
            || (action == DiversitySnrAction.Measure && targetOffsetHz.HasValue);
        var selected = FindTone(bins, first, last, targetOffsetHz / hzPerBin, toleranceBins,
            allowSingleAntenna, strictPassband: false, out bool ambiguous);
        bool usedPassbandFallback = false;
        if (selected is null && !ambiguous && action == DiversitySnrAction.Measure && targetOffsetHz.HasValue && searchPassband)
        {
            selected = FindTone(bins, first, last, targetBin: null, toleranceBins, allowSingleAntenna: true,
                strictPassband: true, out _);
            usedPassbandFallback = selected.HasValue;
        }
        if (selected is not { } tone) return null;

        Power trainSignal = default, trainNoise = default, testSignal = default, testNoise = default;
        for (int w = 0; w < bins.Length; w++)
        {
            var (signal, noise) = MeasureWindow(bins[w], first, last, tone.Bin);
            if (w % 2 == 0) { trainSignal += signal; trainNoise += noise; }
            else { testSignal += signal; testNoise += noise; }
        }

        var signalAll = trainSignal + testSignal;
        var noiseAll = trainNoise + testNoise;
        double? antenna1 = ToDb(signalAll.A, noiseAll.A);
        double? antenna2 = ToDb(signalAll.B, noiseAll.B);
        double? antennaSignalRatio = ToDb(signalAll.A, signalAll.B);
        if ((action == DiversitySnrAction.NullCarrier || directedOptimize) && !antennaSignalRatio.HasValue)
        {
            // A clear carrier on only one branch can still guide RF trials.
            // Its counterpart's noise floor bounds the amplitude imbalance.
            antennaSignalRatio = signalAll.A > signalAll.B
                ? ToDb(signalAll.A, noiseAll.B)
                : ToDb(noiseAll.A, signalAll.B);
        }
        if (config.ReferenceRx == 1)
        {
            trainSignal = trainSignal.Swap();
            trainNoise = trainNoise.Swap();
            testSignal = testSignal.Swap();
            testNoise = testNoise.Swap();
            signalAll = signalAll.Swap();
            noiseAll = noiseAll.Swap();
        }

        var current = Complex.FromPolarCoordinates(config.Gain, config.PhaseDeg * Math.PI / 180);
        double? combined = Snr(signalAll, noiseAll, current);
        var measurement = new Estimate(antenna1, antenna2, combined, null, config.Gain, config.PhaseDeg,
            CarrierOffsetHz: tone.FractionalBin * hzPerBin, AntennaSignalRatioDb: antennaSignalRatio,
            HasReliableCarrierOnBothAntennas: AmplitudeGain(trainSignal, trainNoise).HasValue
                && AmplitudeGain(testSignal, testNoise).HasValue,
            UsedPassbandFallback: usedPassbandFallback);
        if (action == DiversitySnrAction.NullCarrier)
        {
            var heldOutCarrier = testSignal + testNoise;
            double weakerSoloPower = Math.Min(heldOutCarrier.A, heldOutCarrier.B);
            double currentPower = heldOutCarrier.WithWeight(current);
            measurement = measurement with
            {
                CurrentCarrierNullDepthDb = ToDb(weakerSoloPower, currentPower),
                CurrentCarrierBinPower = currentPower,
            };

            // Train on estimated signal power with the reference branch fixed
            // at unity, matching the actual combiner's scale and phase.
            if (!measurement.HasReliableCarrierOnBothAntennas) return measurement;
            var cancel = -Complex.Conjugate(trainSignal.Cross) / trainSignal.B;
            double gain = Math.Min(MaximumGain, cancel.Magnitude);
            var weight = Complex.FromPolarCoordinates(gain, cancel.Phase);

            // Use the measured power in the selected carrier's bins, including
            // its noise floor, for a conservative held-out suppression value.
            // It must also beat each solo branch at unity, ruling out a mere
            // gain reduction or selection of the quieter antenna.
            double candidatePower = heldOutCarrier.WithWeight(weight);
            double? suppression = ToDb(currentPower, candidatePower);
            double? reductionFromSolo = ToDb(weakerSoloPower, candidatePower);
            if (suppression < MinimumCarrierSuppressionDb || reductionFromSolo < MinimumCarrierSuppressionDb
                || !suppression.HasValue || !reductionFromSolo.HasValue)
                return measurement;

            return measurement with
            {
                Gain = gain,
                PhaseDeg = weight.Phase * 180 / Math.PI,
                CarrierSuppressionDb = suppression,
                CandidateCarrierNullDepthDb = reductionFromSolo,
                CandidateCarrierBinPower = candidatePower,
                NullCombinedDb = Snr(signalAll, noiseAll, weight),
            };
        }
        if (action == DiversitySnrAction.MatchAmplitude)
        {
            // Equalize the tone's voltage, after removing estimated noise from
            // each physical input. Each interleaved half must independently
            // support the ratio before it can affect the operator's gain.
            double? trainGain = AmplitudeGain(trainSignal, trainNoise);
            double? testGain = AmplitudeGain(testSignal, testNoise);
            if (trainGain is not double trained || testGain is not double tested
                || Math.Max(trained, tested) > 1.25 * Math.Min(trained, tested))
                return measurement;

            double matchedGain = Math.Sqrt(signalAll.A / signalAll.B);
            var matched = Complex.FromPolarCoordinates(matchedGain, config.PhaseDeg * Math.PI / 180);
            return measurement with
            {
                MatchedGain = matchedGain,
                MatchedSnrDb = Snr(signalAll, noiseAll, matched),
            };
        }
        if (action != DiversitySnrAction.Optimize) return measurement;

        passbandMask ??= BuildPassbandNoiseMask(bins, first, last, tone.Bin, token);
        if (passbandMask.FirstBin != first || passbandMask.IncludedBins.Length != last - first + 1)
            return null;
        var (passbandTrainNoise, passbandTestNoise) = MeasurePassbandNoise(bins, passbandMask);
        if (config.ReferenceRx == 1)
        {
            passbandTrainNoise = passbandTrainNoise.Swap();
            passbandTestNoise = passbandTestNoise.Swap();
        }
        var passbandNoise = passbandTrainNoise + passbandTestNoise;
        var passband = new PassbandSnr(passbandMask,
            Snr(signalAll, passbandNoise, current), Snr(testSignal, passbandTestNoise, current),
            BestAvailable(null, ToDb(signalAll.A, passbandNoise.A), ToDb(signalAll.B, passbandNoise.B)),
            BestAvailable(null, ToDb(testSignal.A, passbandTestNoise.A), ToDb(testSignal.B, passbandTestNoise.B)));

        double? heldOutCurrent = Snr(testSignal, testNoise, current);
        double? heldOutAntenna1 = ToDb(testSignal.A, testNoise.A);
        double? heldOutAntenna2 = ToDb(testSignal.B, testNoise.B);
        double testBefore = BestAvailable(heldOutCurrent, heldOutAntenna1, heldOutAntenna2);
        double allBefore = BestAvailable(combined, antenna1, antenna2);
        measurement = measurement with
        {
            HeldOutCombinedDb = heldOutCurrent,
            HeldOutBestSoloDb = heldOutAntenna1 is double aSnr && heldOutAntenna2 is double bSnr
                ? Math.Max(aSnr, bSnr) : heldOutAntenna1 ?? heldOutAntenna2,
            Passband = passband,
        };

        // Fit the wider noise covariance first. A locally fitted weight is a
        // fallback only if it also passes the full-band and local safeguards.
        var wideWeight = OptimizeWeight(trainSignal, passbandTrainNoise, current);
        return Validate(wideWeight) ?? Validate(OptimizeWeight(trainSignal, trainNoise, current)) ?? measurement;

        Estimate? Validate(Complex weight)
        {
            double? testAfter = Snr(testSignal, testNoise, weight);
            double? candidateDb = Snr(signalAll, noiseAll, weight);
            if (!(testAfter - testBefore >= -LocalSnrLossToleranceDb
                && candidateDb - allBefore >= -LocalSnrLossToleranceDb))
                return null;

            double? bandCandidate = Snr(signalAll, passbandNoise, weight);
            double? bandHeldOutCandidate = Snr(testSignal, passbandTestNoise, weight);
            double wholeBandBefore = Math.Max(passband.CombinedDb ?? double.NegativeInfinity, passband.BestSoloDb);
            double heldOutBandBefore = Math.Max(passband.HeldOutCombinedDb ?? double.NegativeInfinity, passband.HeldOutBestSoloDb);
            if (!(bandCandidate - wholeBandBefore >= MinimumImprovementDb
                && bandHeldOutCandidate - heldOutBandBefore >= MinimumImprovementDb))
                return null;

            return measurement with
            {
                CandidateDb = candidateDb,
                HeldOutCandidateDb = testAfter,
                Gain = Math.Min(MaximumGain, weight.Magnitude),
                PhaseDeg = weight.Phase * 180 / Math.PI,
                Passband = passband with { CandidateDb = bandCandidate, HeldOutCandidateDb = bandHeldOutCandidate },
            };
        }
    }

    private static PassbandNoiseMask BuildPassbandNoiseMask(SpectralBin[][] bins, int first,
        int last, int tone, CancellationToken token)
    {
        var strength = new double[last - first + 1];
        for (int k = first; k <= last; k++)
        {
            if (!IsNoiseBin(k)) continue;
            for (int w = 0; w < bins.Length; w += 2)
            {
                var power = bins[w][k - first].Power;
                strength[k - first] += power.A + power.B;
            }
        }

        // Mask strong isolated lines using only the training spectra. Use
        // one shared mask on both channels and on held-out data so a candidate
        // cannot manufacture suppression by changing which bins are counted.
        var excluded = new bool[strength.Length];
        for (int i = ToneRadius; i < strength.Length - ToneRadius; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (strength[i] <= 0 || !IsLocalPeak(strength, i)) continue;

            double neighborhood = 0;
            int neighbors = 0;
            for (int j = Math.Max(0, i - 8); j <= Math.Min(strength.Length - 1, i + 8); j++)
            {
                if (Math.Abs(j - i) <= ToneRadius || !IsNoiseBin(first + j)) continue;
                neighborhood += strength[j];
                neighbors++;
            }

            if (neighbors >= 4 && strength[i] * neighbors > 12 * neighborhood)
            {
                int start = Math.Max(0, i - NoiseGuard);
                Array.Fill(excluded, true, start, Math.Min(excluded.Length, i + NoiseGuard + 1) - start);
            }
        }

        var included = new bool[strength.Length];
        int available = 0, used = 0;
        for (int k = first; k <= last; k++)
        {
            if (!IsNoiseBin(k)) continue;
            available++;
            if (excluded[k - first]) continue;
            included[k - first] = true;
            used++;
        }

        // On a narrow filter, retain all non-guard bins rather than
        // extrapolating from a handful of samples.
        if (used < 8)
        {
            for (int k = first; k <= last; k++)
                included[k - first] = IsNoiseBin(k);
        }

        return new(first, included, available);

        bool IsNoiseBin(int k) => Math.Abs(k - tone) > NoiseGuard && Math.Abs(k) > NoiseGuard;
    }

    private static (Power Train, Power Test) MeasurePassbandNoise(SpectralBin[][] bins, PassbandNoiseMask mask)
    {
        Power train = default, test = default;
        int used = 0;
        for (int i = 0; i < mask.IncludedBins.Length; i++)
        {
            if (!mask.IncludedBins[i]) continue;
            used++;
            for (int w = 0; w < bins.Length; w += 2)
            {
                train += bins[w][i].Power;
                test += bins[w + 1][i].Power;
            }
        }

        if (used == 0) return default;
        double bandwidthScale = (double)mask.BandwidthBins / used;
        return (train.Scale(bandwidthScale), test.Scale(bandwidthScale));
    }

    private static Complex OptimizeWeight(Power signal, Power noise, Complex current, Action<Complex, string>? iterationScore = null)
    {
        // Keep the training denominator positive even when the estimated
        // noise is indistinguishable from one perfectly correlated source.
        // Held-out scoring uses the unmodified observations.
        double loading = Math.Max(noise.A, noise.B) * 1e-8;
        if (!double.IsFinite(loading) || loading <= 0) return current;
        noise = noise with { A = noise.A + loading, B = noise.B + loading };

        var best = current;
        double ratio = Math.Max(0, signal.WithWeight(best) / noise.WithWeight(best));
        iterationScore?.Invoke(best, "starting-weight");
        if (!double.IsFinite(ratio)) return current;

        // Dinkelbach iteration: maximizing signal - ratio * noise over the
        // allowed gain disk reduces to one real quadratic after aligning the
        // phase with the residual cross term. Its maximum is at the clamped
        // stationary point or at the gain limit, including a correlated null.
        for (int iteration = 0; iteration < 24; iteration++)
        {
            Complex cross = signal.Cross - ratio * noise.Cross;
            double crossMagnitude = cross.Magnitude;
            double quadratic = signal.B - ratio * noise.B;
            double gain = quadratic < 0 ? Math.Min(MaximumGain, crossMagnitude / -quadratic) : MaximumGain;
            Complex candidate = crossMagnitude > 0
                ? Complex.Conjugate(cross) / crossMagnitude * gain
                : new Complex(gain, 0);
            double candidateRatio = signal.WithWeight(candidate) / noise.WithWeight(candidate);
            if (!double.IsFinite(candidateRatio) || candidateRatio <= ratio)
            {
                iterationScore?.Invoke(candidate, !double.IsFinite(candidateRatio) ? "nonfinite-objective" : "objective-did-not-increase");
                break;
            }

            best = candidate;
            iterationScore?.Invoke(candidate, "objective-increased");
            double improvement = candidateRatio - ratio;
            ratio = candidateRatio;
            if (improvement <= ratio * 1e-10) break;
        }

        return best;
    }

    private static ToneLocation? FindTone(SpectralBin[][] bins, int first, int last, double? targetBin,
        double toleranceBins, bool allowSingleAntenna, bool strictPassband, out bool ambiguous)
    {
        ambiguous = false;
        var strength = new double[last - first + 1];
        for (int k = first; k <= last; k++)
            foreach (var window in bins)
            {
                var power = window[k - first].Power;
                strength[k - first] += power.A + power.B;
            }

        var candidates = new double[strength.Length];
        int candidateCount = 0;
        for (int k = first + NoiseGuard; k <= last - NoiseGuard; k++)
        {
            // The baseband DC spur is never a carrier candidate. A clicked
            // target narrows the search, but peaks just outside that search
            // still participate in the local-maximum check to avoid leakage.
            if (Math.Abs(k) <= NoiseGuard) continue;
            int index = k - first;
            if ((targetBin.HasValue || strictPassband) && !IsLocalPeak(strength, index)) continue;
            if (targetBin is double selected && Math.Abs(k - selected) > toleranceBins + 0.5) continue;

            candidates[index] = strength[index];
            if (candidates[index] > 0) candidateCount++;
        }

        // Limit the phase search to a few distinct aggregate peaks. A strong
        // competing coherent tone makes the identity of the target ambiguous.
        const int maxDirectedCandidates = 32;
        bool requireUnique = targetBin.HasValue || strictPassband;
        if (requireUnique && candidateCount > maxDirectedCandidates)
        {
            // Ordinary noise creates many positive local maxima. On a larger
            // scan keep peaks with spectral prominence before taking the more
            // expensive coherence test. Fail closed if even the prominent
            // candidate count exceeds the bounded search.
            for (int index = 0; index < candidates.Length; index++)
            {
                if (candidates[index] <= 0 || HasSpectralProminence(strength, index, first)) continue;
                candidates[index] = 0;
                candidateCount--;
            }
            if (candidateCount > maxDirectedCandidates)
            {
                ambiguous = true;
                return null;
            }
        }

        ToneLocation? best = null;
        double strongest = 0, runnerUp = 0;
        int candidateLimit = requireUnique ? candidateCount : 4;
        for (int candidate = 0; candidate < candidateLimit; candidate++)
        {
            int binIndex = 0;
            for (int i = 1; i < candidates.Length; i++)
                if (candidates[i] > candidates[binIndex]) binIndex = i;
            if (candidates[binIndex] <= 0) break;

            int tone = first + binIndex;
            // In targeted mode two distinct peaks within the requested
            // neighborhood are ambiguous; give each candidate its own test.
            int suppression = requireUnique ? 0 : NoiseGuard;
            int clearFrom = Math.Max(0, binIndex - suppression);
            Array.Clear(candidates, clearFrom,
                Math.Min(candidates.Length, binIndex + suppression + 1) - clearFrom);

            var (evidence, fraction) = CoherentTonePower(bins, first, last, tone, allowSingleAntenna);
            double measuredBin = tone + fraction;
            if (targetBin is double target && Math.Abs(measuredBin - target) > toleranceBins) continue;
            if (evidence > strongest)
            {
                runnerUp = strongest;
                strongest = evidence;
                best = new ToneLocation(tone, measuredBin);
            }
            else
            {
                runnerUp = Math.Max(runnerUp, evidence);
            }
        }

        ambiguous = requireUnique ? runnerUp > 0 : runnerUp > 0 && runnerUp * 2 >= strongest;
        return ambiguous ? null : best;
    }

    private static bool HasSpectralProminence(double[] strength, int index, int firstBin)
    {
        double surroundingPower = 0;
        int count = 0;
        for (int i = Math.Max(0, index - 12); i <= Math.Min(strength.Length - 1, index + 12); i++)
        {
            if (Math.Abs(i - index) <= NoiseGuard || Math.Abs(firstBin + i) <= NoiseGuard) continue;
            surroundingPower += strength[i];
            count++;
        }
        return count < 4 || strength[index] * count >= 1.6 * surroundingPower;
    }

    private static bool IsLocalPeak(double[] strength, int index)
    {
        // Cover the Hann main lobe and deterministic ties on a half bin.
        for (int offset = 1; offset <= ToneRadius; offset++)
            if (strength[index - offset] >= strength[index] || strength[index + offset] > strength[index])
                return false;
        return true;
    }

    private static (double Evidence, double FractionalBin) CoherentTonePower(
        SpectralBin[][] bins, int first, int last, int tone, bool allowSingleAntenna)
    {
        int midpoint = bins.Length / 2;
        double noiseEarly = 0, noiseLate = 0;
        for (int w = 0; w < bins.Length; w++)
        {
            var (_, noise) = MeasureWindow(bins[w], first, last, tone);
            if (w < midpoint) noiseEarly += noise.A + noise.B;
            else noiseLate += noise.A + noise.B;
        }

        // Window-local noise is reported for all tone bins. A coherent sum
        // at the candidate frequency has one bin of noise per window.
        const int toneBins = 2 * ToneRadius + 1;
        noiseEarly /= toneBins;
        noiseLate /= toneBins;
        if (noiseEarly <= 0 || noiseLate <= 0) return default;

        SpectralBin early = default, late = default;
        double bestPower = 0, fraction = 0;
        // A contiguous FFT window advances a tone by its fractional-bin phase.
        // Test sub-bin offsets, then check both chronological halves agree
        // without requiring the tone to win in every individual spectrum.
        for (int step = -8; step <= 8; step++)
        {
            var advance = Complex.FromPolarCoordinates(1, -2 * Math.PI * step / 16);
            var rotation = Complex.One;
            Complex earlyA = Complex.Zero, earlyB = Complex.Zero;
            Complex lateA = Complex.Zero, lateB = Complex.Zero;
            for (int w = 0; w < bins.Length; w++)
            {
                var bin = bins[w][tone - first];
                if (w < midpoint)
                {
                    earlyA += bin.A * rotation;
                    earlyB += bin.B * rotation;
                }
                else
                {
                    lateA += bin.A * rotation;
                    lateB += bin.B * rotation;
                }
                rotation *= advance;
            }

            var combined = Power.From(earlyA + lateA, earlyB + lateB);
            double weight = combined.A + combined.B;
            if (weight > bestPower)
            {
                bestPower = weight;
                fraction = step / 16d;
                early = new(earlyA, earlyB);
                late = new(lateA, lateB);
            }
        }

        var earlyPower = early.Power;
        var latePower = late.Power;
        double earlyEvidence = earlyPower.A + earlyPower.B - noiseEarly;
        double lateEvidence = latePower.A + latePower.B - noiseLate;
        if (bestPower < 7 * (noiseEarly + noiseLate)
            || earlyEvidence < 2 * noiseEarly || lateEvidence < 2 * noiseLate
            || Math.Min(earlyEvidence, lateEvidence) < 0.25 * Math.Max(earlyEvidence, lateEvidence))
            return default;

        var timeCoherence = Complex.Conjugate(early.A) * late.A + Complex.Conjugate(early.B) * late.B;
        if (timeCoherence.Real < 0.7 * Math.Sqrt(
                (earlyPower.A + earlyPower.B) * (latePower.A + latePower.B)))
            return default;

        var antennaCoherence = Complex.Conjugate(earlyPower.Cross) * latePower.Cross;
        bool bothAntennasVisible = Math.Min(earlyPower.A + latePower.A, earlyPower.B + latePower.B)
            >= 2 * (noiseEarly + noiseLate);
        if ((!allowSingleAntenna || bothAntennasVisible)
            && antennaCoherence.Real < 0.6 * earlyPower.Cross.Magnitude * latePower.Cross.Magnitude)
            return default;

        return (bestPower - noiseEarly - noiseLate, fraction);
    }

    private static (Power Signal, Power Noise) MeasureWindow(SpectralBin[] bins, int first, int last, int tone)
    {
        Power tonePower = default, noisePower = default;
        int noiseBins = 0;
        for (int k = Math.Max(first, tone - NoiseRadius); k <= Math.Min(last, tone + NoiseRadius); k++)
        {
            int offset = Math.Abs(k - tone);
            if (offset <= ToneRadius)
                tonePower += bins[k - first].Power;
            else if (offset > NoiseGuard && Math.Abs(k) > NoiseGuard)
            {
                noisePower += bins[k - first].Power;
                noiseBins++;
            }
        }

        if (noiseBins < 8) return default;
        double scale = (2 * ToneRadius + 1d) / noiseBins;
        var noise = new Power(noisePower.A * scale, noisePower.B * scale, noisePower.Cross * scale);
        return (new Power(tonePower.A - noise.A, tonePower.B - noise.B, tonePower.Cross - noise.Cross), noise);
    }

    private static double? AmplitudeGain(Power signal, Power noise) =>
        noise.A > 0 && noise.B > 0 && signal.A >= 2 * noise.A && signal.B >= 2 * noise.B
            ? Math.Sqrt(signal.A / signal.B)
            : null;

    private static double BestAvailable(double? a, double? b, double? c) =>
        Math.Max(a ?? double.NegativeInfinity,
            Math.Max(b ?? double.NegativeInfinity, c ?? double.NegativeInfinity));

    private static double? Snr(Power signal, Power noise, Complex weight) =>
        ToDb(signal.WithWeight(weight), noise.WithWeight(weight));

    private static double? ToDb(double signal, double noise)
    {
        double ratio = signal / noise;
        return noise > 0 && ratio > 0 && double.IsFinite(ratio) ? 10 * Math.Log10(ratio) : null;
    }
}
