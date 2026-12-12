// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Contracts;

namespace Zeus.Server;

internal static partial class DiversitySnrEstimator
{
    private readonly record struct BandEvidence(Power Speech, Power Quiet);

    // The training voice defines a blocking signal U = B - t A. Adding z U
    // changes the contribution of correlated noise but leaves this voice's
    // complex response unchanged. Learn z from pauses only, once per band.
    private static DiversityBandPlan? FitAdaptiveBands(int first, double hzPerBin, double lowHz, double highHz,
        DiversityConfig config, Estimate scalar, SpectralBin[][] training, int[] active, int[] quiet,
        SpectralBin[][] validation, int[] testActive, int[] testQuiet)
    {
        var train = Evidence(training, active, quiet);
        var signal = train.Aggregate(default(Power), (sum, bin) => sum + bin.Speech);
        if (!(signal.A > 0 && signal.B > 0)) return null;
        var t = Complex.FromPolarCoordinates(Math.Sqrt(signal.B / signal.A), signal.Cross.Phase);
        var weight = Complex.FromPolarCoordinates(scalar.Gain, scalar.PhaseDeg * Math.PI / 180);
        var (a, b) = config.ReferenceRx == 0 ? (Complex.One, weight) : (weight, Complex.One);
        var bands = new DiversityBand[(int)Math.Round((highHz - lowHz) / 400)];
        double width = (highHz - lowHz) / bands.Length;
        for (int i = 0; i < bands.Length; i++)
        {
            double low = lowHz + i * width;
            double high = i + 1 == bands.Length ? highHz : lowHz + (i + 1) * width;
            Power q = default;
            for (int k = 0; k < train.Length; k++)
            {
                double hz = (first + k) * hzPerBin;
                if (hz >= low && hz < high) q += train[k].Quiet;
            }
            if (!(q.A > 0 && q.B > 0)) return null;

            // E[conj(X) U] for the scalar output X = a A + b B. Regularize
            // near-singular noise and limit corrections on mismatched inputs.
            var cross = Complex.Conjugate(a) * (q.Cross - t * q.A)
                + Complex.Conjugate(b) * (q.B - t * Complex.Conjugate(q.Cross));
            double scale = q.B + Norm(t) * q.A;
            double denominator = scale - 2 * (Complex.Conjugate(t) * q.Cross).Real + 0.05 * scale;
            var z = -Complex.Conjugate(cross) / denominator;
            double limit = 2 * Math.Max(a.Magnitude, b.Magnitude) / Math.Max(1, t.Magnitude);
            if (z.Magnitude > limit) z *= limit / z.Magnitude;
            bands[i] = new(low, high, -t * z, z);
        }

        // Freeze the whole filter before opening the held-out partition.
        // Never pick individual bands or alter their weights from validation.
        if (Score(train) is null) return null;
        return Score(Evidence(validation, testActive, testQuiet));

        DiversityBandPlan? Score(BandEvidence[] data)
        {
            double speech = 0, quietPower = 0;
            Power nativeSpeech = default, nativeQuiet = default;
            var localSpeech = new double[bands.Length];
            var localOriginal = new double[bands.Length];
            for (int k = 0; k < data.Length; k++)
            {
                double hz = (first + k) * hzPerBin;
                int index = Math.Clamp((int)((hz - lowHz) / width), 0, bands.Length - 1);
                var (x, y) = BandWeights(hz, bands, a, b);
                var bin = data[k];
                nativeSpeech += bin.Speech;
                nativeQuiet += bin.Quiet;
                double wanted = Output(bin.Speech, x, y);
                localSpeech[index] += wanted;
                localOriginal[index] += Output(bin.Speech, a, b);
                speech += wanted;
                quietPower += Output(bin.Quiet, x, y);
            }
            double scalarSpeech = Output(nativeSpeech, a, b);
            double scalarQuiet = Output(nativeQuiet, a, b);
            if (ToDb(speech, quietPower) is not double after
                || ToDb(nativeSpeech.A, nativeQuiet.A) is not double soloA
                || ToDb(nativeSpeech.B, nativeQuiet.B) is not double soloB
                || ToDb(scalarSpeech, scalarQuiet) is not double before
                || ToDb(speech, scalarSpeech) is not double voiceChange
                || Math.Abs(voiceChange) > 0.2) return null;

            // Hold the better solo's programmed coefficient fixed. A change
            // of reference, a gain knob or a near-null cannot buy a win.
            bool firstWins = soloA >= soloB;
            double anchor = Norm(firstWins ? a : b);
            double soloSpeech = anchor * (firstWins ? nativeSpeech.A : nativeSpeech.B);
            double soloQuiet = anchor * (firstWins ? nativeQuiet.A : nativeQuiet.B);
            if (anchor < 1e-6 || speech < 0.955 * soloSpeech
                || !(quietPower < Math.Min(scalarQuiet, soloQuiet))) return null;
            for (int i = 0; i < bands.Length; i++)
                if (localOriginal[i] > 0.05 * scalarSpeech && localSpeech[i] < 0.84 * localOriginal[i])
                    return null;

            double improvement = after - Math.Max(before, Math.Max(soloA, soloB));
            if (improvement < MinimumImprovementDb) return null;
            return new(bands, 10 * Math.Log10(scalarQuiet / quietPower), voiceChange, improvement, after, soloA, soloB);
        }
    }

    // Evaluate the audible filter and its proposed replacement on identical
    // speech and pause samples. Yesterday's best SNR cannot serve as today's baseline.
    private static Estimate? CompareAudiblePlan(int first, double hzPerBin, DiversityConfig config, Estimate baseline,
        DiversityBandPlan incumbent, Estimate proposed, SpectralBin[][] train, int[] active, int[] quiet,
        SpectralBin[][] test, int[] testActive, int[] testQuiet)
    {
        var trainData = Evidence(train, active, quiet);
        var testData = Evidence(test, testActive, testQuiet);
        var fit = Score(trainData);
        var held = Score(testData);
        if (!double.IsFinite(fit.Old) || !double.IsFinite(held.Old)) return null;
        if (fit.Accept && held.Accept)
            return proposed with { HeldOutIncumbentBandDb = held.Old, ScalarOverBands = proposed.AdaptivePlan is null
                ? new VoiceScalarAudition(held.Proposed, held.A, held.B) : null };
        if (fit.Keep && held.Keep)
        {
            // Only metrics change. Preserve the exact filter and scalar
            // coefficient that were just measured, regardless of the new fit.
            var retained = incumbent with { NoiseReductionDb = held.NoiseReduction, VoiceChangeDb = held.VoiceChange,
                SnrImprovementDb = held.Old - Math.Max(held.Scalar, Math.Max(held.A, held.B)), CombinedSnrDb = held.Old,
                HeldOutAntenna1SnrDb = held.A, HeldOutAntenna2SnrDb = held.B };
            return baseline with { AdaptivePlan = retained, RetainedBandPlan = true,
                HeldOutIncumbentBandDb = held.Old, ListeningDecision = new(null) };
        }
        // An independently verified solo can displace a deteriorating filter.
        if (fit.Solo is int winner && held.Solo == winner)
            return baseline with { HeldOutIncumbentBandDb = held.Old, ListeningDecision = new(winner) };
        return null;

        (double Old, double Proposed, double A, double B, double Scalar, bool Accept, bool Keep, int? Solo, double NoiseReduction, double VoiceChange) Score(BandEvidence[] bins)
        {
            (Complex A, Complex B) Coefficients(double gain, double phase)
            {
                var w = Complex.FromPolarCoordinates(gain, phase * Math.PI / 180);
                return config.ReferenceRx == 0 ? (Complex.One, w) : (w, Complex.One);
            }
            var before = Coefficients(config.Gain, config.PhaseDeg);
            var after = Coefficients(proposed.Gain, proposed.PhaseDeg);
            double os = 0, on = 0, ns = 0, nn = 0;
            Power signal = default, noise = default;
            var oldSpeech = new double[incumbent.Bands.Length];
            var baseSpeech = new double[oldSpeech.Length];
            double lo = incumbent.Bands[0].LowHz;
            double width = (incumbent.Bands[^1].HighHz - lo) / oldSpeech.Length;
            for (int k = 0; k < bins.Length; k++)
            {
                double hz = (first + k) * hzPerBin;
                var old = BandWeights(hz, incumbent.Bands, before.A, before.B);
                var next = BandWeights(hz, proposed.AdaptivePlan?.Bands ?? [], after.A, after.B);
                var bin = bins[k];
                signal += bin.Speech;
                noise += bin.Quiet;
                double oldVoice = Output(bin.Speech, old.A, old.B);
                int index = Math.Clamp((int)((hz - lo) / width), 0, oldSpeech.Length - 1);
                oldSpeech[index] += oldVoice;
                baseSpeech[index] += Output(bin.Speech, before.A, before.B);
                os += oldVoice;
                on += Output(bin.Quiet, old.A, old.B);
                ns += Output(bin.Speech, next.A, next.B);
                nn += Output(bin.Quiet, next.A, next.B);
            }
            double soloA = ToDb(signal.A, noise.A) ?? double.NaN, soloB = ToDb(signal.B, noise.B) ?? double.NaN;
            double oldSnr = ToDb(os, on) ?? double.NaN, newSnr = ToDb(ns, nn) ?? double.NaN;
            double scalarSpeech = Output(signal, before.A, before.B), scalarNoise = Output(noise, before.A, before.B);
            double scalarSnr = ToDb(scalarSpeech, scalarNoise) ?? double.NaN;
            double bestSolo = Math.Max(soloA, soloB);
            bool accept = newSnr >= Math.Max(oldSnr, bestSolo) + MinimumImprovementDb && ns >= 0.955 * os;
            double delta = ToDb(os, scalarSpeech) ?? double.NaN;
            bool firstWins = soloA >= soloB;
            double anchor = Norm(firstWins ? before.A : before.B);
            bool keep = oldSnr >= bestSolo + MinimumImprovementDb && Math.Abs(delta) <= 0.2 && anchor >= 1e-6
                && os >= 0.955 * anchor * (firstWins ? signal.A : signal.B)
                && on < Math.Min(scalarNoise, anchor * (firstWins ? noise.A : noise.B));
            for (int i = 0; keep && i < oldSpeech.Length; i++)
                if (baseSpeech[i] > 0.05 * scalarSpeech && oldSpeech[i] < 0.84 * baseSpeech[i]) keep = false;
            int? solo = soloA >= Math.Max(Math.Max(oldSnr, scalarSnr), soloB) + MinimumImprovementDb ? 0
                : soloB >= Math.Max(Math.Max(oldSnr, scalarSnr), soloA) + MinimumImprovementDb ? 1 : null;
            return (oldSnr, newSnr, soloA, soloB, scalarSnr, accept, keep, solo, ToDb(scalarNoise, on) ?? 0, delta);
        }
    }

    private static (Complex A, Complex B) BandWeights(double hz, DiversityBand[] bands, Complex a, Complex b)
    {
        foreach (var band in bands)
        {
            if (hz < band.LowHz - 150 || hz > band.HighHz + 150) continue;
            double response = Edge(hz - band.LowHz) - Edge(hz - band.HighHz);
            a += response * band.DeltaA;
            b += response * band.DeltaB;
        }
        return (a, b);
    }

    private static double Norm(Complex v) => v.Real * v.Real + v.Imaginary * v.Imaginary;
    private static double Output(Power p, Complex x, Complex y) =>
        Norm(x) * p.A + Norm(y) * p.B + 2 * (Complex.Conjugate(x) * y * p.Cross).Real;
    private static double Edge(double hz) => hz switch
    {
        <= -150 => 0,
        >= 150 => 1,
        _ => 0.5 + 0.5 * Math.Sin(Math.PI * hz / 300),
    };

    private static BandEvidence[] Evidence(SpectralBin[][] windows, int[] voice, int[] pauses)
    {
        var result = new BandEvidence[windows[0].Length];
        for (int k = 0; k < result.Length; k++)
        {
            Power on = default, off = default;
            foreach (int n in voice) on += windows[n][k].Power;
            foreach (int n in pauses) off += windows[n][k].Power;
            result[k] = new(on - off, off);
        }
        return result;
    }
}
