// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Contracts;

namespace Zeus.Server;

internal static partial class DiversitySnrEstimator
{
    private const double MinimumRangeReductionDb = 3;
    private const double MaximumSpeechPowerLossDb = 0.5;
    private const double MaximumSpeechSnrLossDb = 0.25;

    internal sealed record DiversityRangeNullEstimate(double Gain, double PhaseDeg, double ReductionDb,
        RangeNullQuality Quality);
    internal sealed record RangeNullQuality(double DepthDb, double VoiceSnrDb, double VoiceToInterferenceDb,
        double? OriginalProtectedVoiceSnrDb, double? ReferenceSnrDb, double? SourceSnrDb);
    internal sealed record RangeNullMeasurement(DiversityRangeNullEstimate? Estimate, RangeNullQuality Current,
        double VoicePhaseDeg, double InterferencePhaseDeg, double? Adc0ToAdc1SignalDb,
        (double Low, double High)? IsolatedOffsets = null);

    internal enum RangeNullRejection
    {
        None,
        InvalidGeometry,
        NoProtectedVoice,
        IncoherentInterference,
        VoiceOverlapsSelection,
        InconsistentVoicePhase,
        InvalidQuality,
        IsolationUnverified,
    }

    private readonly record struct RangeNullEvidence(Power Target, Power[] Sections, Power Speech, Power Background);
    private readonly record struct RangeNullGuard(Power Voice, Power Background, Power[] QuietSections);
    private readonly record struct RangeNullBins(int First, int Last)
    {
        internal int Count => Last - First + 1;
    }

    internal static DiversityRangeNullEstimate? AnalyzeRangeNull(DiversitySnrCapture capture, int sampleRateHz,
        double passbandLow, double passbandHigh, double targetLow, double targetHigh,
        DiversityConfig config, CancellationToken token) =>
        MeasureRangeNull(capture, sampleRateHz, passbandLow, passbandHigh, targetLow, targetHigh, config, token)?.Estimate;

    internal static RangeNullMeasurement? MeasureRangeNull(DiversitySnrCapture capture, int sampleRateHz,
        double passbandLow, double passbandHigh, double targetLow, double targetHigh,
        DiversityConfig config, CancellationToken token) =>
        MeasureRangeNull(capture, sampleRateHz, passbandLow, passbandHigh, targetLow, targetHigh, config, token, out _);

    internal static RangeNullMeasurement? MeasureRangeNull(DiversitySnrCapture capture, int sampleRateHz,
        double passbandLow, double passbandHigh, double targetLow, double targetHigh,
        DiversityConfig config, CancellationToken token, out RangeNullRejection rejection, bool allowIsolation = false,
        (double Low, double High)? originalProtectedOffsets = null, double? protectedVoiceOffsetHz = null)
    {
        rejection = RangeNullRejection.InvalidGeometry;
        if (sampleRateHz <= 0 || !double.IsFinite(passbandLow) || !double.IsFinite(passbandHigh)
            || !double.IsFinite(targetLow) || !double.IsFinite(targetHigh)
            || passbandLow >= passbandHigh || targetLow >= targetHigh)
            return null;

        targetLow = Math.Max(passbandLow, targetLow);
        targetHigh = Math.Min(passbandHigh, targetHigh);
        if (targetLow >= targetHigh || passbandLow < -sampleRateHz / 2.0 || passbandHigh > sampleRateHz / 2.0)
            return null;

        int n = capture.WindowSize;
        double hzPerBin = (double)sampleRateHz / n;
        int first = (int)Math.Clamp(Math.Ceiling(passbandLow / hzPerBin), -n / 2, n / 2 - 1);
        int last = (int)Math.Clamp(Math.Floor(passbandHigh / hzPerBin), -n / 2, n / 2 - 1);
        var selected = GetBins(targetLow, targetHigh);
        if (!HasValidGeometry(selected) || capture.Antenna1.Length / (2 * n) < DiversitySnrCapture.VoiceWindowCount)
            return null;

        RangeNullBins? voiceBins = null;
        if (protectedVoiceOffsetHz is double wanted)
        {
            // Anchor the speech band around the pick, on its side of the
            // original drag even when isolation later narrows the target.
            (double Low, double High) interference = originalProtectedOffsets ?? (targetLow, targetHigh);
            if (!double.IsFinite(wanted) || wanted < passbandLow || wanted > passbandHigh
                || (wanted >= interference.Low && wanted <= interference.High)) return null;
            double lower = wanted < interference.Low ? passbandLow : interference.High + 3 * hzPerBin;
            double upper = wanted < interference.Low ? interference.Low - 3 * hzPerBin : passbandHigh;
            const double voiceWidthHz = 900;
            if (upper - lower < 450 || wanted < lower || wanted > upper) return null;
            if (upper - lower <= voiceWidthHz)
                voiceBins = GetBins(lower, upper);
            else
            {
                double start = Math.Clamp(wanted - voiceWidthHz / 2, lower, upper - voiceWidthHz);
                voiceBins = GetBins(start, start + voiceWidthHz);
            }
        }
        var windows = MeasureSpectralWindows(capture, first, last, token);
        var trainWindows = windows.Where((_, i) => i / 2 % 2 == 0).ToArray();
        var testWindows = windows.Where((_, i) => i / 2 % 2 != 0).ToArray();
        var current = Complex.FromPolarCoordinates(config.Gain, config.PhaseDeg * Math.PI / 180);
        var train = Collect(trainWindows, selected, out var trainRejection, out var originalTrainVoice);
        (double Low, double High)? isolatedOffsets = null;
        Complex? candidate = null;
        RangeNullGuard? originalTestVoice = null;
        if (originalProtectedOffsets is { } original)
        {
            var originalBins = GetBins(original.Low, original.High);
            if (!HasValidGeometry(originalBins)) return null;
            Collect(trainWindows, originalBins, out _, out originalTrainVoice);
            Collect(testWindows, originalBins, out _, out originalTestVoice);
            if (originalTrainVoice is null || originalTestVoice is null)
            {
                rejection = RangeNullRejection.NoProtectedVoice;
                return null;
            }
        }
        bool broadSelection = selected.Count * 2 >= last - first + 1;
        if (allowIsolation && broadSelection && trainRejection == RangeNullRejection.VoiceOverlapsSelection
            && originalTrainVoice is { } protectedTrain)
        {
            // Look only at training data when choosing a narrower span and
            // its weights. The validation windows can reject it once.
            (RangeNullBins Bins, RangeNullEvidence Evidence, Complex Weight)? winner = null;
            double bestRemoved = 0;
            const int divisions = 8;
            for (int left = 0; left < divisions; left++)
            {
                for (int width = 2; width <= 5 && left + width <= divisions; width++)
                {
                    token.ThrowIfCancellationRequested();
                    var bins = new RangeNullBins(selected.First + selected.Count * left / divisions,
                        selected.First + selected.Count * (left + width) / divisions - 1);
                    if (!HasValidGeometry(bins) || Collect(trainWindows, bins, out _, out _) is not { } fitSection
                        || FitWeights(fitSection, current, protectedTrain) is not { } weight
                        || !SuppressesTarget(fitSection.Target, current, weight))
                        continue;

                    double removed = fitSection.Target.WithWeight(current) - fitSection.Target.WithWeight(weight);
                    if (removed <= bestRemoved) continue;
                    bestRemoved = removed;
                    winner = (bins, fitSection, weight);
                }
            }
            if (winner is not { } isolated)
            {
                rejection = RangeNullRejection.VoiceOverlapsSelection;
                return null;
            }

            // Preserve the voice already detected outside the original range,
            // as well as any newly protected voice inside the drag.
            Collect(testWindows, selected, out _, out originalTestVoice);
            if (originalTestVoice is null)
            {
                rejection = RangeNullRejection.NoProtectedVoice;
                return null;
            }
            selected = isolated.Bins;
            train = isolated.Evidence;
            trainRejection = RangeNullRejection.None;
            candidate = isolated.Weight;
            // Place boundaries between bins so the locked subrange uses
            // identical bin indices in the subsequent ADC trial captures.
            isolatedOffsets = (Math.Max(targetLow, (selected.First - 0.5) * hzPerBin),
                Math.Min(targetHigh, (selected.Last + 0.5) * hzPerBin));
        }

        var test = Collect(testWindows, selected, out var testRejection, out _);
        if (train is not { } fit || test is not { } validation)
        {
            // A quiet training or validation slice can hide a structural
            // problem already identified in the other slice.
            rejection = (trainRejection, testRejection) switch
            {
                (RangeNullRejection.VoiceOverlapsSelection, _) or (_, RangeNullRejection.VoiceOverlapsSelection) =>
                    RangeNullRejection.VoiceOverlapsSelection,
                (RangeNullRejection.IncoherentInterference, _) or (_, RangeNullRejection.IncoherentInterference) =>
                    RangeNullRejection.IncoherentInterference,
                _ => RangeNullRejection.NoProtectedVoice,
            };
            return null;
        }
        if ((fit.Speech.Cross * Complex.Conjugate(validation.Speech.Cross)).Real
            < 0.5 * fit.Speech.Cross.Magnitude * validation.Speech.Cross.Magnitude)
        {
            rejection = RangeNullRejection.InconsistentVoicePhase;
            return null;
        }

        candidate ??= FitWeights(fit, current, originalProtectedOffsets.HasValue ? originalTrainVoice : null);
        if (Quality(validation, current, originalTestVoice) is not { } currentQuality)
        {
            rejection = RangeNullRejection.InvalidQuality;
            return null;
        }
        DiversityRangeNullEstimate? estimate = null;
        if (candidate is { } candidateWeight && PreservesVoice(validation.Speech, validation.Background, current, candidateWeight)
            && (originalTestVoice is not { } protectedTest
                || PreservesOriginalRange(protectedTest, current, candidateWeight))
            && PreservesTargetSections(validation.Sections, current, candidateWeight)
            && SuppressesTarget(fit.Target, current, candidateWeight)
            && SuppressesTarget(validation.Target, current, candidateWeight)
            && ToDb(validation.Target.WithWeight(current), validation.Target.WithWeight(candidateWeight)) is double reduction
            && Quality(validation, candidateWeight, originalTestVoice) is { } candidateQuality)
            estimate = new(candidateWeight.Magnitude, candidateWeight.Phase * 180 / Math.PI, reduction, candidateQuality);

        if (isolatedOffsets.HasValue && estimate is null)
        {
            rejection = RangeNullRejection.IsolationUnverified;
            return null;
        }

        double? adcRatio = config.ReferenceRx == 1
            ? ToDb(validation.Speech.B, validation.Speech.A) : ToDb(validation.Speech.A, validation.Speech.B);
        rejection = RangeNullRejection.None;
        return new(estimate, currentQuality, validation.Speech.Cross.Phase * 180 / Math.PI,
            validation.Target.Cross.Phase * 180 / Math.PI, adcRatio, isolatedOffsets);

        RangeNullBins GetBins(double low, double high) => new(Math.Max(first, (int)Math.Ceiling(low / hzPerBin)),
            Math.Min(last, (int)Math.Floor(high / hzPerBin)));

        (int Lower, int Upper) ProtectedEnds(RangeNullBins bins)
        {
            // Guard additional bins at both target edges for Hann-window leakage.
            const int guardBins = 2;
            return (Math.Max(0, bins.First - first - guardBins),
                Math.Min(last - first + 1, bins.Last - first + 1 + guardBins));
        }

        bool HasValidGeometry(RangeNullBins bins)
        {
            var (lower, upper) = ProtectedEnds(bins);
            return bins.Count >= MinimumPassbandBins && (lower + last - first + 1 - upper) * hzPerBin >= 450;
        }

        RangeNullEvidence? Collect(SpectralBin[][] group, RangeNullBins bins, out RangeNullRejection reason,
            out RangeNullGuard? protectedVoice)
        {
            var (protectedLower, protectedUpper) = ProtectedEnds(bins);
            var protectedWindows = voiceBins is { } picked
                ? group.Select(window => window[(picked.First - first)..(picked.Last - first + 1)]).ToArray()
                : group.Select(window => window[..protectedLower].Concat(window[protectedUpper..]).ToArray()).ToArray();
            var speech = MeasureSpeech(protectedWindows, hzPerBin, out var active, out var quiet, out _);
            var target = default(Power);
            var sections = new Power[3];
            var quietSections = new Power[3];
            var activeTarget = default(Power);
            var quietTarget = default(Power);
            int offset = bins.First - first;
            for (int k = offset; k < offset + bins.Count; k++)
            {
                var bin = default(Power);
                foreach (var window in group) bin += window[k].Power;
                target += bin;
                int section = (k - offset) * sections.Length / bins.Count;
                sections[section] += bin;
                foreach (int i in active) activeTarget += group[i][k].Power;
                foreach (int i in quiet)
                {
                    var power = group[i][k].Power;
                    quietTarget += power;
                    quietSections[section] += power;
                }
            }

            protectedVoice = speech is { } voiced
                ? config.ReferenceRx == 1
                    ? new(voiced.Signal.Swap(), voiced.Noise.Swap(), quietSections.Select(power => power.Swap()).ToArray())
                    : new(voiced.Signal, voiced.Noise, quietSections)
                : null;

            // Activity in the target that follows the voice outside it is
            // ambiguous, regardless of its phase between antennas. Refuse
            // such a stripe rather than fitting against possible speech.
            var excess = activeTarget - quietTarget;
            if (speech is { } observed && excess.A > 0.10 * observed.Signal.A && excess.B > 0.10 * observed.Signal.B
                && excess.Cross.Magnitude > 0.18 * observed.Signal.Cross.Magnitude)
            {
                reason = RangeNullRejection.VoiceOverlapsSelection;
                return null;
            }
            if (!HasCoherentPower(target) || sections.Count(HasCoherentPower) < 2)
            {
                reason = RangeNullRejection.IncoherentInterference;
                return null;
            }
            if (protectedVoice is not { } voice)
            {
                reason = RangeNullRejection.NoProtectedVoice;
                return null;
            }

            reason = RangeNullRejection.None;
            return config.ReferenceRx == 1
                ? new(target.Swap(), sections.Select(section => section.Swap()).ToArray(),
                    voice.Voice, voice.Background)
                : new(target, sections, voice.Voice, voice.Background);
        }
    }

    private static Complex? FitWeights(RangeNullEvidence fit, Complex current, RangeNullGuard? originalTrainVoice)
    {
        var cancel = -Complex.Conjugate(fit.Target.Cross) / fit.Target.B;
        var speechWeight = OptimizeWeight(fit.Speech, fit.Background, current);
        Complex? candidate = null;
        double bestPower = double.PositiveInfinity;
        // Search around the unconstrained null, old mix, and voice-favoring mix.
        foreach (var start in new[] { current, speechWeight })
        {
            for (int step = 1; step <= 32; step++)
            {
                var next = start + (cancel - start) * (step / 32.0);
                if (next.Magnitude > MaximumGain || !PreservesVoice(fit.Speech, fit.Background, current, next)
                    || (originalTrainVoice is { } original && !PreservesOriginalRange(original, current, next))
                    || !PreservesTargetSections(fit.Sections, current, next))
                    continue;
                double power = fit.Target.WithWeight(next);
                if (power >= bestPower) continue;
                candidate = next;
                bestPower = power;
            }
        }
        return candidate;
    }

    private static RangeNullQuality? Quality(RangeNullEvidence evidence, Complex weight, RangeNullGuard? original)
    {
        double? originalSnr = original is { } guard ? Snr(guard.Voice, guard.Background, weight) : null;
        if (original.HasValue && originalSnr is null) return null;
        var speech = original?.Voice ?? evidence.Speech;
        var background = original?.Background ?? evidence.Background;
        double residual = evidence.Target.WithWeight(weight);
        return ToDb(Math.Min(evidence.Target.A, evidence.Target.B), residual) is double depth
            && Snr(evidence.Speech, evidence.Background, weight) is double voiceSnr
            && ToDb(evidence.Speech.WithWeight(weight), residual) is double voiceToInterference
            ? new(depth, voiceSnr, voiceToInterference, originalSnr,
                ToDb(speech.A, background.A), ToDb(speech.B, background.B)) : null;
    }

    private static bool HasCoherentPower(Power power) =>
        power.A > 0 && power.B > 0 && power.Cross.Magnitude >= 0.6 * Math.Sqrt(power.A * power.B);

    private static bool PreservesTargetSections(Power[] sections, Complex previous, Complex next) =>
        sections.Where(HasCoherentPower).All(section =>
            ToDb(section.WithWeight(previous), section.WithWeight(next)) is double reduction && reduction >= 0);

    private static bool PreservesOriginalRange(RangeNullGuard original, Complex previous, Complex next) =>
        PreservesVoice(original.Voice, original.Background, previous, next)
        && PreservesTargetSections(original.QuietSections, previous, next);

    private static bool PreservesVoice(Power speech, Power background, Complex previous, Complex next) =>
        ToDb(speech.WithWeight(next), speech.WithWeight(previous)) is double speechChange
        && speechChange >= -MaximumSpeechPowerLossDb
        && Snr(speech, background, next) is double newSnr
        && Snr(speech, background, previous) is double previousSnr
        && newSnr >= previousSnr - MaximumSpeechSnrLossDb;

    private static bool SuppressesTarget(Power target, Complex previous, Complex next) =>
        ToDb(Math.Min(target.WithWeight(previous), Math.Min(target.A, target.B)), target.WithWeight(next))
            is double reduction && reduction >= MinimumRangeReductionDb;
}
