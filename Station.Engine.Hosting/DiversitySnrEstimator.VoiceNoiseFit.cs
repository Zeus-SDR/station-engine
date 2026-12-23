// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace Zeus.Server;

internal static partial class DiversitySnrEstimator
{
    private sealed record NoiseTrainingBand(Power Noise, int? LowHz = null, int? HighHz = null);

    private static (int First, int Last)[] AdjacentNoiseTiles(int first, int last, int n, double hzPerBin)
    {
        int gap = Math.Max(3, (int)Math.Ceiling(150 / hzPerBin));
        int width = Math.Max(12, (int)Math.Round(600 / hzPerBin));
        List<(int, int)> tiles = [];
        for (int i = 0; i < 4; i++)
        {
            int lowerEnd = first - gap - i * width;
            int upperStart = last + gap + i * width;
            Add(lowerEnd - width + 1, lowerEnd);
            Add(upperStart, upperStart + width - 1);
        }
        return tiles.ToArray();

        void Add(int lo, int hi)
        {
            lo = Math.Max(-n / 2, lo);
            hi = Math.Min(n / 2 - 1, hi);
            if (hi - lo + 1 >= 12 && (hi < -2 || lo > 2)) tiles.Add((lo, hi));
        }
    }

    private static List<NoiseTrainingBand> QuietAdjacentTiles(SpectralBin[][] windows, int wideFirst,
        (int First, int Last)[] tiles, Power passbandQuiet, int quietWindows, int referenceRx, int passbandBins, double hzPerBin)
    {
        List<NoiseTrainingBand> result = [];
        var training = windows.Where((_, i) => i / 2 % 2 == 0).ToArray();
        if (referenceRx == 1) passbandQuiet = passbandQuiet.Swap();
        var localDensity = passbandQuiet.Scale(1.0 / (quietWindows * passbandBins));
        foreach (var (first, last) in tiles)
        {
            int width = last - first + 1;
            var spectrum = new Power[width];
            var time = new Power[training.Length];
            for (int i = 0; i < training.Length; i++)
            {
                for (int k = 0; k < width; k++)
                {
                    var power = training[i][first - wideFirst + k].Power;
                    spectrum[k] += power;
                    time[i] += power;
                }
            }
            // A narrow persistent peak or synchronized bursts on either input
            // can belong to another station. Skip the entire occupied tile.
            if (!IsBackground(spectrum.Select(p => p.A), time.Select(p => p.A), localDensity.A)
                || !IsBackground(spectrum.Select(p => p.B), time.Select(p => p.B), localDensity.B))
                continue;
            var noise = time.Aggregate(default(Power), (sum, p) => sum + p);
            result.Add(new(referenceRx == 0 ? noise : noise.Swap(),
                (int)Math.Round(first * hzPerBin), (int)Math.Round(last * hzPerBin)));
        }
        return result;

        bool IsBackground(IEnumerable<double> bins, IEnumerable<double> windowsPower, double passbandDensity)
        {
            var spectrum = bins.Order().ToArray();
            var time = windowsPower.Order().ToArray();
            double median = spectrum[spectrum.Length / 2];
            // Compare spectral densities: quieter empty space across a DDC
            // skirt and a flat but occupied adjacent channel are poor proxies.
            double ratio = median / training.Length / passbandDensity;
            return ratio is >= 0.15 and <= 4 && spectrum[^1] <= 4 * median
                && time[time.Length * 4 / 5] <= 2.2 * time[time.Length / 5]
                && time[^1] <= 3.5 * time[time.Length / 2];
        }
    }

    private static bool TracksWidebandBurst(SpectralBin[][] windows, int wideFirst, (int First, int Last)[] tiles,
        Power signal, int passbandBins, int[] active, int[] quiet, bool validation)
    {
        if (tiles.Length < 3) return false;
        var density = signal.Scale(1.0 / passbandBins);
        int matching = 0;
        foreach (var (first, last) in tiles)
        {
            Power excess = default;
            for (int i = 0; i < active.Length; i++)
            {
                var high = windows[Window(active[i])];
                var low = windows[Window(quiet[i])];
                for (int k = first - wideFirst; k <= last - wideFirst; k++)
                    excess += high[k].Power - low[k].Power;
            }
            var tile = excess.Scale(1.0 / (last - first + 1));
            // Independent adjacent speech, a lone tone or a shared quiet
            // background need not follow the in-band burst on both receivers.
            var relative = tile.Cross / density.Cross;
            if (tile.A >= 0.35 * density.A && tile.B >= 0.35 * density.B
                && relative.Magnitude is >= 0.4 and <= 2.5 && relative.Real >= 0.85 * relative.Magnitude)
                matching++;
        }
        return matching >= Math.Max(3, (tiles.Length + 1) / 2);

        // Training and validation use alternating two-window blocks.
        int Window(int index) => 4 * (index / 2) + index % 2 + (validation ? 2 : 0);
    }

    private const int MinimumPauseWindows = 4;

    private static bool HasQuietFloor(SpectralBin[][] windows, int[] quiet, Range activity, bool requireAll = false)
    {
        // A low-energy syllable or a weaker second speaker can fall into the
        // bottom quartile. Require repeatable, broadband pauses on both inputs.
        if (quiet.Length < MinimumPauseWindows || quiet.Max() - quiet.Min() < 5) return false;
        // With only four windows on a retry, each must look like background.
        int allowedOutliers = requireAll ? 0 : 1;
        var (first, count) = activity.GetOffsetAndLength(windows[0].Length);
        var bins = new Power[count];
        var totals = new Power[quiet.Length];
        int noiseLike = 0;
        for (int j = 0; j < quiet.Length; j++)
        {
            double logA = 0, logB = 0;
            for (int k = 0; k < count; k++)
            {
                var p = windows[quiet[j]][first + k].Power;
                bins[k] += p;
                totals[j] += p;
                logA += Math.Log(Math.Max(p.A, double.Epsilon));
                logB += Math.Log(Math.Max(p.B, double.Epsilon));
            }
            // Spectral flatness on each individual window detects narrow and
            // harmonic activity even when the feature moves between windows.
            if (Math.Exp(logA / count) >= 0.32 * totals[j].A / count
                && Math.Exp(logB / count) >= 0.32 * totals[j].B / count) noiseLike++;
        }
        if (noiseLike < quiet.Length - allowedOutliers || totals.Max(p => p.A) > 1.8 * totals.Min(p => p.A)
            || totals.Max(p => p.B) > 1.8 * totals.Min(p => p.B)) return false;
        // Correlated background can mask a quieter syllable on both inputs.
        // Check the supposed pauses again after projecting that background
        // out. This coefficient is only an evidence probe, never a mix choice.
        var background = totals.Aggregate(default(Power), (sum, p) => sum + p);
        // Equalize RMS first. A least-squares probe would back off cancellation
        // in proportion to the unrecognized speech contaminating these windows.
        double cross = background.Cross.Magnitude;
        if (cross > 0.3 * Math.Sqrt(background.A * background.B))
        {
            var residual = -Math.Sqrt(background.A / background.B) * Complex.Conjugate(background.Cross) / cross;
            int structured = 0;
            for (int j = 0; j < quiet.Length; j++)
            {
                double logPower = 0;
                foreach (var bin in windows[quiet[j]].AsSpan(activity))
                    logPower += Math.Log(Math.Max(bin.Power.WithWeight(residual), double.Epsilon));
                double remaining = totals[j].WithWeight(residual);
                if (remaining > 1e-10 * totals[j].A && Math.Exp(logPower / count) < 0.32 * remaining / count) structured++;
            }
            if (structured > allowedOutliers) return false;
        }
        // A persistent formant band can be smooth within each FFT yet much
        // stronger than the surrounding voice spectrum in every quiet window.
        int subbandWidth = Math.Max(3, count / 8);
        var subbands = bins.Chunk(subbandWidth).Where(b => b.Length == subbandWidth)
            .Select(b => b.Aggregate(default(Power), (sum, p) => sum + p)).ToArray();
        return subbands.Max(p => p.A) <= 4 * subbands.Min(p => p.A)
            && subbands.Max(p => p.B) <= 4 * subbands.Min(p => p.B);
    }

    private readonly record struct AutoNullCandidate(Complex Weight, string Source, string Stage);

    private static IEnumerable<AutoNullCandidate> AutoNullCandidates(Complex? wideband, Complex? passband)
    {
        if (wideband is { Magnitude: > 0 and <= MaximumGain } floor)
            yield return new(floor, "wdsp", "wdsp-training");
        if (passband is { Magnitude: > 0 and <= MaximumGain } band)
            yield return new(band, "wdsp-passband", "wdsp-passband-training");
    }

    // Allow a near tie against the analytic optimum only. Between the two
    // learned nulls, prefer the higher training SNR and keep wideband on ties.
    private static bool PreferAutoNull(double score, double before, double best, bool nativeLeader) =>
        score - before >= MinimumImprovementDb
        && (nativeLeader ? score > best : score >= best - LocalSnrLossToleranceDb);

    private static Estimate? FitQuietVoiceMix(List<NoiseTrainingBand> guards, (Power Signal, Power Noise) fit,
        (Power Signal, Power Noise) test, Complex incumbent, int referenceRx, Estimate measurement,
        Action<DiversityVoiceWeightScore>? reportWeight, IEnumerable<AutoNullCandidate> nulls)
    {
        // Use the quiet syllable windows even when all adjacent channels are
        // occupied. Freeze the winning training weight before viewing the
        // other partition; one held-out decision per capture.
        guards.Insert(0, new(fit.Noise));
        double fitBefore = Before(fit);
        double best = double.NegativeInfinity;
        Complex winner = default;
        NoiseTrainingBand? selected = null;
        foreach (var band in guards)
        {
            // Score the bounded analytic optimum even when both raw powers
            // rise. At a matched wanted level, the SNR gain is the noise drop.
            var optimal = OptimizeWeight(fit.Signal, band.Noise, incumbent,
                reportWeight is null ? null : (w, outcome) => Trace(w, "solver", outcome));
            Consider(optimal);
            // When the solo under comparison is the weighted branch, divide
            // the output by its complex coefficient. Parameterize from either
            // physical input so a partial subtraction remains representable.
            for (int anchor = 0; anchor < 2; anchor++)
            {
                Power model = anchor == 0 ? band.Noise : band.Noise.Swap();
                var nullWeight = -Complex.Conjugate(model.Cross) / model.B;
                if (!(nullWeight.Magnitude > 0 && double.IsFinite(nullWeight.Magnitude))) continue;
                for (int offset = -75; offset <= 75; offset += 15)
                {
                    var full = Complex.FromPolarCoordinates(nullWeight.Magnitude,
                        nullWeight.Phase + offset * Math.PI / 180);
                    for (int step = 1; step <= 8; step++)
                    {
                        var anchored = full * (step / 8.0);
                        var programmed = anchor == 0 ? anchored : Complex.One / anchored;
                        Consider(programmed);
                    }
                }
            }

            void Consider(Complex weight)
            {
                if (!(weight.Magnitude > 0 && weight.Magnitude <= MaximumGain + 1e-12)) return;
                if (weight.Magnitude > MaximumGain) weight *= MaximumGain / weight.Magnitude;
                double? snr = Snr(fit.Signal, fit.Noise, weight);
                if (!(snr - fitBefore >= MinimumImprovementDb)) { Trace(weight, "training", "snr-margin"); return; }
                if (!(snr > best)) { Trace(weight, "training", "below-training-leader"); return; }
                best = snr.Value;
                winner = weight;
                selected = band;
                Trace(weight, "training", "provisional-leader");
            }

            void Trace(Complex weight, string stage, string outcome) =>
                ReportVoiceWeight(reportWeight, stage, outcome, weight, fit, test, referenceRx, lowHz: band.LowHz, highHz: band.HighHz);
        }
        string? nullSource = null;
        foreach (var (proposed, source, stage) in nulls)
        {
            double score = Snr(fit.Signal, fit.Noise, proposed) ?? double.NegativeInfinity;
            bool accepted = PreferAutoNull(score, fitBefore, best, nullSource is not null);
            ReportVoiceWeight(reportWeight, stage, accepted ? "provisional-leader" : "rejected",
                proposed, fit, test, referenceRx);
            if (!accepted) continue;
            best = score;
            winner = proposed;
            nullSource = source;
            selected = null;
        }
        if (nullSource is null && selected is null) return null;
        var after = Snr(test.Signal, test.Noise, winner);
        var total = Snr(fit.Signal + test.Signal, fit.Noise + test.Noise, winner);
        if (!(after - Before(test) >= MinimumImprovementDb)) { Final("held-out-snr-margin"); return null; }
        if (!(total - BestAvailable(measurement.CombinedDb, measurement.Antenna1Db, measurement.Antenna2Db) >= MinimumImprovementDb))
        { Final("pooled-snr-margin"); return null; }
        Final("accepted-fit");
        return measurement with
        {
            Gain = winner.Magnitude, PhaseDeg = winner.Phase * 180 / Math.PI,
            CandidateDb = total, HeldOutCandidateDb = after,
            VoiceNoiseReductionDb = after - measurement.HeldOutBestSoloDb,
            NoiseFitSource = nullSource ?? (selected?.LowHz is not null ? "adjacent" : "passband-pauses"),
            NoiseFitLowHz = selected?.LowHz, NoiseFitHighHz = selected?.HighHz,
            NoiseFitAdc1VoiceDeltaDb = ToDb(test.Signal.WithWeight(winner), referenceRx == 1 ? test.Signal.A : test.Signal.B),
            NoiseFitAdc1NoiseDeltaDb = ToDb(test.Noise.WithWeight(winner), referenceRx == 1 ? test.Noise.A : test.Noise.B),
        };

        double Before((Power Signal, Power Noise) p) => BestAvailable(Snr(p.Signal, p.Noise, incumbent),
            ToDb(p.Signal.A, p.Noise.A), ToDb(p.Signal.B, p.Noise.B));

        void Final(string outcome) => ReportVoiceWeight(reportWeight, "held-out", outcome, winner, fit, test, referenceRx,
            lowHz: selected?.LowHz, highHz: selected?.HighHz);

    }

    internal static bool ConfirmsQuieterAttenuation(Estimate original, Estimate candidate, Zeus.Contracts.DiversityConfig config,
        DiversityAttenuationPair originalPair, DiversityAttenuationPair candidatePair)
    {
        if (original.VoicePower is not { } before || candidate.VoicePower is not { } after
            || candidate.NoiseFitSource is null || !candidate.CandidateDb.HasValue) return false;
        var incumbent = Complex.FromPolarCoordinates(config.Gain, config.PhaseDeg * Math.PI / 180);
        var winner = Complex.FromPolarCoordinates(candidate.Gain, candidate.PhaseDeg * Math.PI / 180);
        var originalWinner = original.CandidateDb.HasValue
            ? Complex.FromPolarCoordinates(original.Gain, original.PhaseDeg * Math.PI / 180) : incumbent;
        double? candidateSnr = ToDb(Mixed(after.Speech, winner), Mixed(after.Quiet, winner));
        if (!candidateSnr.HasValue) return false;
        if (!BeatsOriginal(before.Speech, before.Quiet)) return false;

        // Syllables can differ in strength during a hardware search. Undo the
        // nominal RF voltage changes on these SAME held-out samples and also
        // require the result to beat the original settings for this phrase.
        // The actual original-pair control above remains necessary because
        // receiver-generated noise need not follow the RF attenuators.
        double a = Math.Pow(10, (candidatePair.Adc0 - originalPair.Adc0) / 20.0);
        double b = Math.Pow(10, (candidatePair.Adc1 - originalPair.Adc1) / 20.0);
        return BeatsOriginal(UndoAttenuation(after.Speech), UndoAttenuation(after.Quiet));

        Power UndoAttenuation(Power p) => new(p.A * a * a, p.B * b * b, p.Cross * (a * b));
        double Mixed(Power p, Complex w) => (config.ReferenceRx == 1 ? p.Swap() : p).WithWeight(w);
        bool BeatsOriginal(Power s, Power q)
        {
            // Compare quiet power at equal wanted speech level. A lower raw
            // ADC level from extra padding supplies no SNR credit by itself.
            double best = BestAvailable(ToDb(Mixed(s, incumbent), Mixed(q, incumbent)), ToDb(s.A, q.A), ToDb(s.B, q.B));
            best = Math.Max(best, ToDb(Mixed(s, originalWinner), Mixed(q, originalWinner)) ?? double.NegativeInfinity);
            return double.IsFinite(best) && candidateSnr.Value >= best + MinimumImprovementDb;
        }
    }
}
