// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Contracts;

namespace Zeus.Server;

internal static partial class DiversitySnrEstimator
{
    // Bin matrices use A = wanted antenna and B = auxiliary throughout this path.
    private sealed record NoiseReferenceSpeech(Power Speech, Power Background, Power[] Excess, Power[] Quiet);

    // A crash on the voice antenna can dominate the A/B activity ranking.
    // Detect it outside the passband, independently on each partition. Require
    // multiple tiles on each side on the same antenna so a nearby QSO or tone
    // cannot discard a window. Leave the original IQ and listening mix intact.
    private static SpectralBin[][] WithoutStatic(SpectralBin[][] partition, SpectralBin[][] wide, int wideFirst,
        (int First, int Last)[] tiles, int first, bool validation)
    {
        var hits = new (int LowerA, int UpperA, int LowerB, int UpperB)[partition.Length];
        var totals = new Power[partition.Length];
        foreach (var (lo, hi) in tiles)
        {
            for (int i = 0; i < partition.Length; i++)
            {
                var row = wide[4 * (i / 2) + i % 2 + (validation ? 2 : 0)];
                Power total = default;
                for (int k = lo - wideFirst; k <= hi - wideFirst; k++) total += row[k].Power;
                totals[i] = total;
            }
            double a = totals.Select(p => p.A).Order().ElementAt(totals.Length / 2);
            double b = totals.Select(p => p.B).Order().ElementAt(totals.Length / 2);
            for (int i = 0; i < partition.Length; i++)
            {
                if (a > 0 && totals[i].A > 4 * a)
                {
                    if (hi < first) hits[i].LowerA++;
                    else hits[i].UpperA++;
                }
                if (b > 0 && totals[i].B > 4 * b)
                {
                    if (hi < first) hits[i].LowerB++;
                    else hits[i].UpperB++;
                }
            }
        }
        var clean = partition.Where((_, i) => !(hits[i].LowerA >= 2 && hits[i].UpperA >= 2)
            && !(hits[i].LowerB >= 2 && hits[i].UpperB >= 2)).ToArray();
        // Do not cherry-pick evidence out of a sustained level change.
        return clean.Length * 4 >= partition.Length * 3 ? clean : partition;
    }

    private static Estimate? AnalyzeVoiceNoiseReference(SpectralBin[][] training, SpectralBin[][] validation,
        Range activityBins, double hzPerBin, DiversityConfig config, CancellationToken token, bool requireQuieterMix,
        Action<DiversityVoiceWeightScore>? reportWeight, IEnumerable<AutoNullCandidate> nulls, bool allowShortPauses)
    {
        var first = Measure(0);
        var second = Measure(1);
        // Competing speech-like activity on both inputs is ambiguous.
        return first is null ? second : second is null ? first : null;

        Estimate? Measure(int primary)
        {
            var fit = MeasureNoiseReferenceSpeech(training, primary, activityBins, hzPerBin, token, requireQuieterMix, allowShortPauses);
            if (fit is null) return null;
            var test = MeasureNoiseReferenceSpeech(validation, primary, activityBins, hzPerBin, token, requireQuieterMix, allowShortPauses);
            if (test is null || !SameVoiceSteering(fit.Background.Cross.Phase * 180 / Math.PI,
                test.Background.Cross.Phase * 180 / Math.PI)) return null;

            // A broadband gain change creates the same signal-to-background
            // ratio in all bins. Select speech-rich bins on training only and
            // require the same spectral contrast on the independent partition.
            var (start, length) = activityBins.GetOffsetAndLength(fit.Excess.Length);
            var ranked = Enumerable.Range(start, length)
                .OrderByDescending(i => fit.Excess[i].A / Math.Max(fit.Quiet[i].A, double.Epsilon)).ToArray();
            var rich = ranked[..(length / 3)];
            var rest = ranked[(length / 3)..];
            if (!HasSpeechShape(fit) || !HasSpeechShape(test)) return null;

            // Least-squares subtraction of the correlated quiet background,
            // with unit gain on the physical wanted input.
            var quietMinimum = -Complex.Conjugate(fit.Background.Cross) / fit.Background.B;
            if (!(quietMinimum.Magnitude > 0) || !double.IsFinite(quietMinimum.Magnitude)) return null;
            bool wantedIsReference = config.ReferenceRx == primary;
            var current = Complex.FromPolarCoordinates(config.Gain, config.PhaseDeg * Math.PI / 180);
            double? fitSolo = ToDb(fit.Speech.A, fit.Background.A);
            var total = (Speech: fit.Speech + test.Speech, Background: fit.Background + test.Background);
            double? solo = ToDb(total.Speech.A, total.Background.A);
            double? testSolo = ToDb(test.Speech.A, test.Background.A);
            var before = CurrentSnr(total.Speech, total.Background);
            var fitBefore = CurrentSnr(fit.Speech, fit.Background);
            var testBefore = CurrentSnr(test.Speech, test.Background);
            Trace(current, "incumbent", "comparison");
            var listening = VerifyVoiceOutput(
                primary == 0 ? (fitSolo, null, fitBefore) : (null, fitSolo, fitBefore),
                primary == 0 ? (testSolo, null, testBefore) : (null, testSolo, testBefore),
                primary == 0 ? (solo, null, before) : (null, solo, before));
            var measured = new Estimate(primary == 0 ? solo : null, primary == 1 ? solo : null, before, null,
                config.Gain, config.PhaseDeg, HeldOutCombinedDb: testBefore, HeldOutBestSoloDb: testSolo,
                VoicePrimaryRx: primary, ListeningDecision: listening, VoicePower: primary == 0
                    ? new(test.Speech, test.Background, fit.Background, primary)
                    : new(test.Speech.Swap(), test.Background.Swap(), fit.Background.Swap(), primary));
            double minimumGainDb = requireQuieterMix ? MinimumImprovementDb : MinimumRangeReductionDb;
            (Complex Weight, Complex Correction, double Snr)? best = null;
            // The auxiliary's wanted response is unresolved. Search only the
            // quiet-noise subtraction direction, backing off its magnitude if
            // the observed voice would be attenuated. Freeze the best verified
            // training SNR before scoring a single weight on the held-out IQ.
            const int steps = 16;
            for (int i = steps; i > 0; i--)
            {
                var correction = quietMinimum * ((double)i / steps);
                var programmed = wantedIsReference ? correction : Complex.One / correction;
                if (programmed.Magnitude > MaximumGain) programmed *= MaximumGain / programmed.Magnitude;
                correction = wantedIsReference ? programmed : Complex.One / programmed;
                if (Snr(fit.Speech, fit.Background, correction) is not double score || !(score - fitSolo >= minimumGainDb))
                { Trace(programmed, "noise-reference-training", "snr-margin"); continue; }
                if (best.HasValue && score <= best.Value.Snr) { Trace(programmed, "noise-reference-training", "below-training-leader"); continue; }
                if (!PreservesWanted(fit, correction)) { Trace(programmed, "noise-reference-training", "speech-shape"); continue; }
                best = (programmed, correction, score);
                Trace(programmed, "noise-reference-training", "provisional-leader");
            }
            string? nullSource = null;
            foreach (var (proposed, source, stage) in nulls)
            {
                // Express the WDSP weight with unity response on the voiced
                // antenna before checking it against the quiet noise path.
                var correction = wantedIsReference ? proposed : Complex.One / proposed;
                if (SameVoiceSteering(quietMinimum.Phase * 180 / Math.PI, correction.Phase * 180 / Math.PI)
                    && Snr(fit.Speech, fit.Background, correction) is double score
                    && PreferAutoNull(score, BestAvailable(fitBefore, fitSolo, null), best?.Snr ?? double.NegativeInfinity, nullSource is not null)
                    && PreservesWanted(fit, correction))
                {
                    best = (proposed, correction, score);
                    nullSource = source;
                }
                Trace(proposed, stage, nullSource == source ? "provisional-leader" : "rejected");
            }
            if (best is not { } winner) return requireQuieterMix ? measured : null;
            var (weight, cancellation, fitSnr) = winner;
            var totalSnr = Snr(total.Speech, total.Background, cancellation);
            var testSnr = Snr(test.Speech, test.Background, cancellation);
            // Compare quiet power per unit of measured wanted speech power.
            // RX weights may change the wanted level as well as the noise.
            double? testReduction = ToDb(test.Background.A / test.Speech.A,
                test.Background.WithWeight(cancellation) / test.Speech.WithWeight(cancellation));
            if (!(testReduction >= minimumGainDb))
            { Trace(weight, "noise-reference-held-out", "held-out-snr-margin"); return requireQuieterMix ? measured : null; }
            if (!PreservesWanted(test, cancellation))
            { Trace(weight, "noise-reference-held-out", "speech-shape"); return requireQuieterMix ? measured : null; }
            if (!(fitSnr >= BestAvailable(fitBefore, fitSolo, null) + MinimumImprovementDb))
            { Trace(weight, "noise-reference-held-out", "training-snr-margin"); return measured; }
            if (!(testSnr >= BestAvailable(testBefore, testSolo, null) + MinimumImprovementDb))
            { Trace(weight, "noise-reference-held-out", "held-out-snr-margin"); return measured; }
            if (!(totalSnr >= BestAvailable(before, solo, null) + MinimumImprovementDb))
            { Trace(weight, "noise-reference-held-out", "pooled-snr-margin"); return measured; }
            Trace(weight, "noise-reference-held-out", "accepted-fit");

            return measured with { CandidateDb = totalSnr, HeldOutCandidateDb = testSnr,
                Gain = weight.Magnitude, PhaseDeg = weight.Phase * 180 / Math.PI,
                VoiceNoiseReductionDb = testReduction, NoiseFitSource = nullSource ?? (requireQuieterMix ? "passband-pauses" : null),
                NoiseFitAdc1VoiceDeltaDb = requireQuieterMix && primary == 1 ? ToDb(Programmed(test.Speech, weight), test.Speech.A) : null,
                NoiseFitAdc1NoiseDeltaDb = requireQuieterMix
                    ? ToDb(Programmed(test.Background, weight), primary == 1 ? test.Background.A : test.Background.B) : null };

            double Programmed(Power p, Complex w) => (wantedIsReference ? p : p.Swap()).WithWeight(w);

            void Trace(Complex w, string stage, string outcome)
            {
                if (reportWeight is null) return;
                Power Orient(Power p) => wantedIsReference ? p : p.Swap();
                ReportVoiceWeight(reportWeight, stage, outcome, w, (Orient(fit.Speech), Orient(fit.Background)),
                    (Orient(test.Speech), Orient(test.Background)), config.ReferenceRx, onlyPhysical: primary);
            }

            double? CurrentSnr(Power speech, Power noise) => !wantedIsReference && current == Complex.Zero ? null
                : wantedIsReference ? Snr(speech, noise, current) : Snr(speech.Swap(), noise.Swap(), current);

            bool HasSpeechShape(NoiseReferenceSpeech segment)
            {
                double richExcess = rich.Sum(i => segment.Excess[i].A) / rich.Sum(i => segment.Quiet[i].A);
                double restExcess = rest.Sum(i => segment.Excess[i].A) / rest.Sum(i => segment.Quiet[i].A);
                return double.IsFinite(richExcess) && double.IsFinite(restExcess)
                    && richExcess >= 1.5 * Math.Max(0, restExcess) + 0.12;
            }

            bool PreservesWanted(NoiseReferenceSpeech segment, Complex correction)
            {
                Power landmarks = default;
                foreach (int i in rich) landmarks += segment.Excess[i];
                if (requireQuieterMix)
                {
                    // The auxiliary has no reliable speech estimate of its own.
                    // At matched speech level the original voice-rich bins must
                    // still account for their share of the wanted signal.
                    double scale = segment.Speech.WithWeight(correction) / segment.Speech.A;
                    return scale > 0 && ToDb(landmarks.WithWeight(correction), landmarks.A * scale) >= -MaximumSpeechPowerLossDb;
                }
                // A single strong carrier can dominate integrated power while
                // the noise under the rest of the voice remains unchanged.
                int quieterBins = 0;
                foreach (var bin in segment.Quiet.AsSpan(activityBins))
                    if (ToDb(bin.A, bin.WithWeight(correction)) >= MinimumRangeReductionDb) quieterBins++;
                return quieterBins > length / 2
                    && ToDb(landmarks.WithWeight(correction), landmarks.A) >= -MaximumSpeechPowerLossDb
                    && ToDb(segment.Speech.WithWeight(correction), segment.Speech.A) >= -MaximumSpeechPowerLossDb
                    && ToDb(segment.Background.A, segment.Background.WithWeight(correction)) >= MinimumRangeReductionDb;
            }
        }
    }

    private static NoiseReferenceSpeech? MeasureNoiseReferenceSpeech(SpectralBin[][] windows, int primary,
        Range activityBins, double hzPerBin, CancellationToken token, bool requireQuieterMix, bool allowShortPauses)
    {
        var scores = new double[windows.Length];
        for (int i = 0; i < windows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Power core = default;
            foreach (var bin in windows[i].AsSpan(activityBins)) core += bin.Power;
            if (!(core.A > 0 && core.B > 0)) return null;
            // Shared background that rises on both antennas is not evidence
            // of speech. Look for excess on the proposed wanted input.
            scores[i] = primary == 0 ? core.A / core.B : core.B / core.A;
        }
        var sorted = Enumerable.Range(0, windows.Length).OrderBy(i => scores[i]).ToArray();
        int count = windows.Length / 4;
        if (requireQuieterMix && !HasQuietFloor(windows, sorted[..count], activityBins))
        {
            if (!allowShortPauses || count <= MinimumPauseWindows) return null;
            count = MinimumPauseWindows;
            if (!HasQuietFloor(windows, sorted[..count], activityBins, requireAll: true)) return null;
        }
        double quietLimit = scores[sorted[count - 1]], activeLimit = scores[sorted[^count]];
        if (activeLimit < 1.22 * quietLimit) return null;

        // Require two activity episodes with a pause between them on each
        // partition. A single level change cannot identify wanted voice.
        bool heardActivity = false, heardPause = false, repeated = false;
        foreach (double score in scores)
        {
            if (score >= activeLimit)
            {
                if (heardPause) repeated = true;
                heardActivity = true;
            }
            else if (heardActivity && score <= quietLimit) heardPause = true;
        }
        if (!repeated) return null;

        var quiet = new Power[windows[0].Length];
        var excess = new Power[quiet.Length];
        Power speech = default, background = default;
        for (int k = 0; k < quiet.Length; k++)
        {
            if ((k & 255) == 0) token.ThrowIfCancellationRequested();
            Power low = default, high = default;
            for (int j = 0; j < count; j++)
            {
                low += windows[sorted[j]][k].Power;
                high += windows[sorted[^(j + 1)]][k].Power;
            }
            quiet[k] = primary == 0 ? low : low.Swap();
            excess[k] = (primary == 0 ? high : high.Swap()) - quiet[k];
            speech += excess[k];
            background += quiet[k];
        }
        // Verify a dominant speech branch and a usable, quieter-in-speech
        // auxiliary. Never report an SNR for an unverified auxiliary voice.
        if (!(speech.A >= 0.12 * background.A && Math.Abs(speech.B) <= 0.12 * background.B
            && background.A > 0 && background.B > 0
            && background.Cross.Magnitude >= 0.7 * Math.Sqrt(background.A * background.B))) return null;

        double narrowEnergy = 0;
        int narrowBins = Math.Max(1, (int)Math.Ceiling(110 / hzPerBin));
        for (int k = 0; k < excess.Length; k++)
        {
            narrowEnergy += Math.Max(0, excess[k].A);
            if (k >= narrowBins) narrowEnergy -= Math.Max(0, excess[k - narrowBins].A);
            if (narrowEnergy > 0.48 * speech.A) return null;
        }
        return new(speech, background, excess, quiet);
    }
}
