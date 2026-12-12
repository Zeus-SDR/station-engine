// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace Zeus.Server;

// RX-only additive correction. The normal scalar output (including any impulse
// repair) is delayed by the two resampler delays plus the band FIR delay. Only
// the correction travels through the narrow, decimated path. No FFT-sized work
// or plan construction runs on the packet thread.
internal sealed class DiversityBandProcessor
{
    private const int ResamplerHalf = 8;
    private const int BandHalf = 128;
    private const int BandTaps = 2 * BandHalf + 1;
    internal const int MaxOffsetHz = 8_000;
    private readonly int _step, _rate;
    private readonly double[] _lowPass;
    private readonly Complex[] _rawA, _rawB, _historyA = new Complex[2 * BandTaps], _historyB = new Complex[2 * BandTaps];
    private readonly Complex[] _output = new Complex[2 * (2 * ResamplerHalf + 1)];
    private readonly Complex[] _dry;
    private int _phase, _rawIndex, _historyIndex, _outputIndex, _dryIndex, _warmup, _fade;
    private readonly int _fadeLength;
    private Kernel? _requested, _current, _previous;

    private sealed record Kernel(Complex[] A, Complex[] B);

    internal int LatencySamples => _dry.Length;

    internal DiversityBandProcessor(int sampleRate, DiversityBandPlan plan)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 24_000);
        _rate = sampleRate;
        _step = sampleRate / 24_000;
        _dry = new Complex[(2 * ResamplerHalf + BandHalf) * _step];
        _fadeLength = Math.Max(1, sampleRate / _step / 100);
        _lowPass = LowPass(_step);
        _rawA = new Complex[2 * _lowPass.Length];
        _rawB = new Complex[_rawA.Length];
        SetPlan(plan);
        Reset();
    }

    // Called on the optimizer thread. Each band's real rectangular response
    // is shifted to signed raw IQ frequency and scaled by its complex delta.
    // The linear-phase Hann FIR smooths boundaries over about 300 Hz.
    internal void SetPlan(DiversityBandPlan? plan)
    {
        if (plan is null || plan.Bands.Length == 0)
        {
            Volatile.Write(ref _requested, null);
            return;
        }
        var a = new Complex[BandTaps];
        var b = new Complex[BandTaps];
        double rate = (double)_rate / _step;
        foreach (var band in plan.Bands)
        {
            if (!(band.LowHz >= -MaxOffsetHz && band.HighHz <= MaxOffsetHz && band.LowHz < band.HighHz)
                || !Complex.IsFinite(band.DeltaA) || !Complex.IsFinite(band.DeltaB))
            {
                Volatile.Write(ref _requested, null);
                return;
            }
            double width = (band.HighHz - band.LowHz) / rate;
            double omega = Math.PI * (band.HighHz + band.LowHz) / rate;
            for (int i = 0; i < BandTaps; i++)
            {
                int t = i - BandHalf;
                double sinc = t == 0 ? width : Math.Sin(Math.PI * width * t) / (Math.PI * t);
                double window = 0.5 + 0.5 * Math.Cos(Math.PI * t / BandHalf);
                var h = new Complex(Math.Cos(omega * t), Math.Sin(omega * t)) * (sinc * window);
                a[i] += h * band.DeltaA;
                b[i] += h * band.DeltaB;
            }
        }
        Volatile.Write(ref _requested, new Kernel(a, b));
    }

    // Only the IQ consumer owns signal history. Flush everything across a
    // discontinuity, including the delayed playback samples and old plan fade.
    internal void Reset()
    {
        Array.Clear(_rawA);
        Array.Clear(_rawB);
        Array.Clear(_historyA);
        Array.Clear(_historyB);
        Array.Clear(_output);
        Array.Clear(_dry);
        _current = Volatile.Read(ref _requested);
        _previous = null;
        _phase = _rawIndex = _historyIndex = _outputIndex = _dryIndex = _warmup = _fade = 0;
    }

    internal void Process(ReadOnlySpan<double> rx0, ReadOnlySpan<double> rx1, Span<double> destination,
        bool bypassCorrection = false)
    {
        if (rx0.Length != rx1.Length || rx0.Length != destination.Length || (rx0.Length & 1) != 0)
        {
            Reset();
            return;
        }
        for (int i = 0; i < rx0.Length; i += 2)
        {
            // A repaired packet must never leak its uncorrected spike back
            // through the longer FIR tail. Keep the two clocks synchronized.
            var a = bypassCorrection ? Complex.Zero : new Complex(rx0[i], rx0[i + 1]);
            var b = bypassCorrection ? Complex.Zero : new Complex(rx1[i], rx1[i + 1]);
            var dry = new Complex(destination[i], destination[i + 1]);
            if (!Complex.IsFinite(a) || !Complex.IsFinite(b) || !Complex.IsFinite(dry))
            {
                Reset();
                return;
            }
            if (--_rawIndex < 0) _rawIndex = _lowPass.Length - 1;
            _rawA[_rawIndex] = _rawA[_rawIndex + _lowPass.Length] = a;
            _rawB[_rawIndex] = _rawB[_rawIndex + _lowPass.Length] = b;
            if (_phase == 0) Step();
            var correction = Interpolate();
            if (++_phase == _step) _phase = 0;
            var delayed = _dry[_dryIndex];
            _dry[_dryIndex] = dry;
            if (++_dryIndex == LatencySamples) _dryIndex = 0;
            if (_warmup < 2 * LatencySamples)
            {
                // Do not insert a gap as the delay line first fills.
                if (++_warmup <= LatencySamples) continue;
                double blend = (double)(_warmup - LatencySamples) / LatencySamples;
                delayed = dry + blend * (delayed - dry);
                correction *= blend;
            }
            destination[i] = delayed.Real + correction.Real;
            destination[i + 1] = delayed.Imaginary + correction.Imaginary;
        }
    }

    private void Step()
    {
        int half = _lowPass.Length / 2;
        int middle = _rawIndex + half;
        var a = _rawA[middle] * _lowPass[half];
        var b = _rawB[middle] * _lowPass[half];
        for (int j = 0; j < half; j++)
        {
            int left = _rawIndex + j, right = middle + half - j;
            a += (_rawA[left] + _rawA[right]) * _lowPass[j];
            b += (_rawB[left] + _rawB[right]) * _lowPass[j];
        }
        if (--_historyIndex < 0) _historyIndex = BandTaps - 1;
        _historyA[_historyIndex] = _historyA[_historyIndex + BandTaps] = a;
        _historyB[_historyIndex] = _historyB[_historyIndex + BandTaps] = b;

        var requested = Volatile.Read(ref _requested);
        if (_fade == 0 && !ReferenceEquals(requested, _current))
        {
            _previous = _current;
            _current = requested;
            _fade = _fadeLength;
        }
        var y = Filter(_current);
        if (_fade > 0)
        {
            y += (Filter(_previous) - y) * ((double)_fade / _fadeLength);
            if (--_fade == 0) _previous = null;
        }
        const int count = 2 * ResamplerHalf + 1;
        if (--_outputIndex < 0) _outputIndex = count - 1;
        _output[_outputIndex] = _output[_outputIndex + count] = y;
    }

    private Complex Filter(Kernel? kernel)
    {
        if (kernel is null) return Complex.Zero;
        Complex sum = Complex.Zero;
        for (int j = 0; j < BandTaps; j++)
            sum += _historyA[_historyIndex + j] * kernel.A[j] + _historyB[_historyIndex + j] * kernel.B[j];
        return sum;
    }

    private Complex Interpolate()
    {
        Complex value = Complex.Zero;
        for (int j = _phase, i = _outputIndex; j < _lowPass.Length; j += _step, i++)
            value += _output[i] * _lowPass[j];
        return value * _step;
    }

    private static double[] LowPass(int step)
    {
        int half = ResamplerHalf * step;
        var h = new double[2 * half + 1];
        for (int i = -half; i <= half; i++)
        {
            double angle = Math.PI * i / half;
            double window = 0.42 + 0.5 * Math.Cos(angle) + 0.08 * Math.Cos(2 * angle);
            h[i + half] = i == 0 ? 1.0 / step : window * Math.Sin(Math.PI * i / step) / (Math.PI * i);
        }
        double sum = h.Sum();
        for (int i = 0; i < h.Length; i++) h[i] /= sum;
        return h;
    }
}
