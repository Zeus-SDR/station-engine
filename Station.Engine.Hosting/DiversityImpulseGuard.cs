// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Contracts;

namespace Zeus.Server;

internal sealed record DiversityImpulseFit(DiversityMeasurementContext Context, DiversityImpulseGuard Guard, long EndsAtMs,
    DiversityBandSession? Session = null, DiversityBandPlan? Plan = null, bool Adaptive = false);

// One instance per listening context. Only the paired IQ consumer mutates the
// short-term power estimates and the crossfade. All times are in complex samples.
internal sealed class DiversityImpulseGuard
{
    // ±24 dB of measured wanted voltage imbalance, including unequal RF pads.
    // The same bound applies at both calibration and point of use.
    private const double MaxPowerRatio = 251.18864315095823;
    internal static bool SupportsRatio(double powerRatio) =>
        powerRatio >= 1 / MaxPowerRatio && powerRatio <= MaxPowerRatio;

    private readonly Complex _bPerA;
    private readonly Complex _aPerB;
    private readonly double _bPowerPerA;
    private readonly int _warmup;
    private readonly int _maxBurst;
    private readonly double _adapt;
    private readonly double _attack;
    private readonly double _release;
    private double _meanA, _meanB, _meanMix;
    private int _seen, _age, _rearm;
    private int _bad = -1;
    private double _blend;
    internal int SampleRate { get; }

    internal bool LimitOnly { get; }

    internal DiversityImpulseGuard(int sampleRate, Complex? antenna2PerAntenna1)
    {
        SampleRate = sampleRate;
        LimitOnly = antenna2PerAntenna1 is null;
        _bPerA = antenna2PerAntenna1.GetValueOrDefault();
        _aPerB = LimitOnly ? Complex.Zero : Complex.One / _bPerA;
        _bPowerPerA = _bPerA.Magnitude * _bPerA.Magnitude;
        _warmup = Math.Max(1, sampleRate / 100);
        _maxBurst = Math.Max(1, sampleRate / 250);
        _adapt = 1.0 / Math.Max(1, sampleRate / 50);
        _attack = 1.0 / Math.Max(1, sampleRate / 20_000);
        _release = 1.0 / Math.Max(1, sampleRate / 4_000);
    }

    internal void Reset()
    {
        _seen = _age = _rearm = 0;
        _bad = -1;
        _meanA = _meanB = _meanMix = _blend = 0;
    }

    internal (int Adc0, int Adc1) Process(ReadOnlySpan<double> rx0, ReadOnlySpan<double> rx1,
        Span<double> destination, double weightI, double weightQ, int referenceRx, DiversityOutput output, bool adaptive = false)
    {
        if (rx0.Length != rx1.Length || destination.Length != rx0.Length || (rx0.Length & 1) != 0
            || (LimitOnly ? !adaptive : !SupportsRatio(_bPowerPerA))) return default;
        var weight = new Complex(weightI, weightQ);
        var reference = output == DiversityOutput.Source ? Complex.Zero : Complex.One;
        var source = output == DiversityOutput.Combined ? weight : output == DiversityOutput.Source ? Complex.One : Complex.Zero;
        var a = referenceRx == 0 ? reference : source;
        var b = referenceRx == 0 ? source : reference;
        // Reconstruct just the damaged contribution, including its current
        // digital weight. A solo output therefore keeps its original phase.
        var fromA = a + b * _bPerA;
        var fromB = b + a * _aPerB;
        // With a verified adaptive fit, the cleaner antenna may also hear
        // the crash. Require at least 12 dB separation after calibration.
        double partnerLimit = adaptive ? 16 : 6;
        double powerA = a.Real * a.Real + a.Imaginary * a.Imaginary;
        double powerB = b.Real * b.Real + b.Imaginary * b.Imaginary;
        int protectedA = 0, protectedB = 0;
        for (int i = 0; i < rx0.Length; i += 2)
        {
            double pa = rx0[i] * rx0[i] + rx0[i + 1] * rx0[i + 1];
            double pb = rx1[i] * rx1[i] + rx1[i + 1] * rx1[i + 1];
            double mix = LimitOnly ? destination[i] * destination[i] + destination[i + 1] * destination[i + 1] : 0;
            if (!double.IsFinite(pa) || !double.IsFinite(pb) || !double.IsFinite(mix)) continue;
            if (_seen < _warmup)
            {
                _seen++;
                _meanA += (pa - _meanA) / _seen;
                _meanB += (pb - _meanB) / _seen;
                if (LimitOnly) _meanMix += (mix - _meanMix) / _seen;
                continue;
            }

            double floorA = Math.Max(_meanA, 1e-14), floorB = Math.Max(_meanB, 1e-14);
            // Limit a crash's influence on its own detector. A continuous
            // change in reception still becomes the new normal over time.
            _meanA += _adapt * (Math.Min(pa, 8 * floorA) - _meanA);
            _meanB += _adapt * (Math.Min(pb, 8 * floorB) - _meanB);
            double floorMix = Math.Max(_meanMix, 1e-14);
            if (LimitOnly) _meanMix += _adapt * (Math.Min(mix, 8 * floorMix) - _meanMix);
            if (_rearm > 0)
            {
                _rearm = pa <= 64 * floorA && pb <= 64 * floorB ? _rearm - 1 : _maxBurst;
                continue;
            }
            if (LimitOnly)
            {
                // No measured speech transfer: use the other input only as
                // a veto. Compare excursions relative to each input's own
                // floor so unequal antenna levels do not mimic a crash.
                // Count elapsed samples across modulation troughs. Only a
                // sustained quiet interval may rearm a spent burst budget.
                if (_age > 0 && ++_age > _maxBurst)
                {
                    _age = 0;
                    _rearm = _maxBurst;
                    continue;
                }
                if (pa <= 64 * floorA && pb <= 64 * floorB) continue;
                if (mix <= 64 * floorMix || floorMix <= 1e-14 || floorA <= 1e-14 || floorB <= 1e-14
                    || pa <= 0 || pb <= 0) continue;
                bool first = pa > 64 * floorA;
                double peak = first ? pa / floorA : pb / floorB;
                double other = first ? pb / floorB : pa / floorA;
                if (other >= partnerLimit || peak <= 16 * other || (first ? powerA * pa : powerB * pb) < mix / 4)
                    continue;

                // Preserve the audible phase and cap short peaks at twice
                // the recent RMS voltage, with at most 26 dB attenuation.
                if (_age == 0) _age = 1;
                double scale = Math.Max(0.05, Math.Sqrt(4 * floorMix / mix));
                destination[i] *= scale;
                destination[i + 1] *= scale;
                if (first) protectedA++;
                else protectedB++;
                continue;
            }
            if (_bad < 0 && pa <= 64 * floorA && pb <= 64 * floorB) continue;

            // Require a dominant spike and a cleaner substitute after
            // referring the other bank's instantaneous and average power to it.
            bool hitA = pa > 64 * floorA && pb < partnerLimit * floorB && pb > 0 && floorB > 1e-14
                && pa * _bPowerPerA > 16 * Math.Max(pb, floorB) && a != Complex.Zero;
            bool hitB = pb > 64 * floorB && pa < partnerLimit * floorA && pa > 0 && floorA > 1e-14
                && pb > 16 * Math.Max(pa, floorA) * _bPowerPerA && b != Complex.Zero;
            if (_bad < 0)
            {
                if (!hitA && !hitB) continue;
                _bad = hitA ? 0 : 1;
                _age = 0;
                // Clamp the leading spike immediately, then ramp to full
                // substitution. A long attack would pass isolated impulses.
                _blend = 0.9;
            }
            bool usingB = _bad == 0;
            _age++;
            double clean = usingB ? pb : pa;
            double cleanFloor = usingB ? floorB : floorA;
            bool hit = usingB ? hitA : hitB;
            // Never fade onto an elevated partner once the calibrated
            // advantage disappears, even in the middle of a burst.
            if ((clean >= 6 * cleanFloor && !hit) || clean <= 0 || (usingB ? a : b) == Complex.Zero)
            {
                // Skip a coincident spike on the replacement input without
                // restarting the burst clock on every normal noise peak.
                if (_age >= _maxBurst || (usingB ? pa <= 64 * floorA : pb <= 64 * floorB))
                {
                    if (_age >= _maxBurst) _rearm = _maxBurst;
                    _bad = -1;
                }
                _blend = 0;
                continue;
            }
            if (_age < _maxBurst && hit)
                _blend = Math.Min(1, Math.Max(0.9, _blend) + _attack);
            else _blend = Math.Max(0, _blend - _release);
            if (_blend == 0)
            {
                if (_age >= _maxBurst) _rearm = _maxBurst;
                _bad = -1;
                continue;
            }
            var substitute = usingB ? fromB : fromA;
            var input = usingB ? rx1 : rx0;
            double real = substitute.Real * input[i] - substitute.Imaginary * input[i + 1];
            double imag = substitute.Imaginary * input[i] + substitute.Real * input[i + 1];
            // After a crash the good branch can return to a much lower level
            // than the noise of a boosted backup. Bound the entire fade by
            // both the original branch and the actual audible mix.
            if ((usingB ? pb > pa * _bPowerPerA : pa * _bPowerPerA > pb) ||
                real * real + imag * imag > destination[i] * destination[i] + destination[i + 1] * destination[i + 1])
            {
                // Stay dry until a new hit. Preserve the age of the current
                // burst so bypassing one sample cannot extend its time limit.
                _blend = 0;
                continue;
            }
            destination[i] += _blend * (real - destination[i]);
            destination[i + 1] += _blend * (imag - destination[i + 1]);
            if (usingB) protectedA++;
            else protectedB++;
        }
        return (protectedA, protectedB);
    }
}
