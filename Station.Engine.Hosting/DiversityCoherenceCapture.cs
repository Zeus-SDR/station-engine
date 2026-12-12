// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using Zeus.Protocol2;
using Zeus.Server.Tdoa;

namespace Zeus.Server;

// A single producer fills 21 disjoint 10.7 ms snapshots, spaced over ~440 ms.
// The HTTP reader owns a completed batch until it releases the slot. There is
// no queue of old antenna positions, even when the browser stops polling.
internal sealed class DiversityCoherenceCapture
{
    private const int Windows = 21;
    private const int MinimumBins = 8;
    private const int FreshMs = 1500;
    private const int LeaseMs = 4000;
    private const long Interrupted = -1;
    private readonly int _size;
    private readonly int[] _bins;
    private readonly double[] _a, _b, _hann;
    private readonly Complex[] _fftA, _fftB;
    private readonly Point[] _points;
    private readonly long _contextId;
    private long _expiresAt;
    private long _completedAt;
    // Producer only
    private int _offset;
    private uint? _previous;
    private long _startedAt;
    // Reader only
    private DiversityCoherenceReading? _last;
    private long _lastAt;

    internal CoherenceInput Input { get; }
    internal bool Expired(long now) => now >= Volatile.Read(ref _expiresAt);

    private static int Size(int rate) => (int)BitOperations.RoundUpToPowerOf2((uint)(rate / 94));

    private static IEnumerable<int> Bins(CoherenceInput input)
    {
        int size = Size(input.Rate);
        double hz = (double)input.Rate / size;
        // Leave a guard bin at each edge and around the receiver's DC spur.
        int first = (int)Math.Max(1 - size / 2, Math.Ceiling(input.Low / hz) + 1);
        int last = (int)Math.Min(size / 2 - 1, Math.Floor(input.High / hz) - 1);
        for (int i = first; i <= last; i++)
            if (Math.Abs(i) >= 2) yield return (i + size) % size;
    }

    internal static bool Supports(CoherenceInput input) => Bins(input).Take(MinimumBins).Count() == MinimumBins;

    internal DiversityCoherenceCapture(CoherenceInput input, long contextId, long now)
    {
        Input = input;
        _contextId = contextId;
        _expiresAt = now + LeaseMs;
        _size = Size(input.Rate);
        _bins = Bins(input).ToArray();
        _a = new double[Windows * _size * 2];
        _b = new double[_a.Length];
        _hann = new double[_size];
        for (int i = 0; i < _size; i++) _hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / _size);
        _fftA = new Complex[_size];
        _fftB = new Complex[_size];
        _points = new Point[Windows * _bins.Length];
    }

    internal void Append(in IqFrame frame, long now)
    {
        var a = frame.InterleavedSamples.Span;
        var b = frame.DiversitySourceSamples.Span;
        bool gap = _previous is uint prev && unchecked(prev + 1) != frame.Sequence;
        _previous = frame.Sequence;
        if (gap || frame.SampleRateHz != Input.Rate || a.IsEmpty || a.Length != b.Length
            || a.Length != frame.SampleCount * 2 || (_offset != 0 && now - _startedAt > FreshMs))
        {
            _offset = 0;
            Volatile.Write(ref _completedAt, Interrupted);
            return;
        }
        if (Volatile.Read(ref _completedAt) != 0) return;
        if (_offset == 0) _startedAt = now;
        int width = 2 * _size;
        while (!a.IsEmpty)
        {
            int interval = _offset / width;
            int start = _offset % width;
            int count = Math.Min(a.Length, width - start);
            if ((interval & 1) == 0)
            {
                int dest = interval / 2 * width + start;
                a[..count].CopyTo(_a.AsSpan(dest));
                b[..count].CopyTo(_b.AsSpan(dest));
            }
            _offset += count;
            if (_offset == (2 * Windows - 1) * width)
            {
                _offset = 0;
                Volatile.Write(ref _completedAt, now);
                return;
            }
            a = a[count..];
            b = b[count..];
        }
    }

    internal DiversityCoherenceReading Read(long now, ref long sampleId)
    {
        Volatile.Write(ref _expiresAt, now + LeaseMs);
        long ready = Volatile.Read(ref _completedAt);
        if (ready != 0)
        {
            _last = null;
            if (ready != Interrupted && now - ready <= FreshMs)
            {
                double? squared = Estimate();
                _lastAt = ready;
                _last = squared is double c
                    ? new("measured", c, -10 * Math.Log10(Math.Max(.001, 1 - c)), ++sampleId, _contextId)
                    : new("interference", ContextId: _contextId);
            }
            // Invalidation while computing cannot race a new producer write.
            if (Interlocked.Exchange(ref _completedAt, 0) == Interrupted) _last = null;
        }
        long age = Environment.TickCount64 - _lastAt;
        return _last is not null && age <= FreshMs
            ? _last with { AgeMs = age } : new("measuring", ContextId: _contextId);
    }

    private readonly record struct Point(double A, double B, Complex Cross);

    private static double Power(Complex x) => x.Real * x.Real + x.Imaginary * x.Imaginary;

    // An uninterrupted voice may have no quiet lower quartile. Compare with
    // nearby DDC bins before accepting that apparent floor. Adjacent signals
    // never contribute to the measured covariance, only to this veto.
    private double NearbyFloor(Complex[] fft)
    {
        Span<double> power = stackalloc double[64];
        int n = 0;
        int first = _bins[0], last = _bins[^1];
        if (first >= _size / 2) first -= _size;
        if (last >= _size / 2) last -= _size;
        for (int i = 4; i < 36; i++)
        {
            int left = first - i, right = last + i;
            if (Math.Abs(left) >= 2 && left > -_size / 2) power[n++] = Power(fft[(left + _size) % _size]);
            if (Math.Abs(right) >= 2 && right < _size / 2) power[n++] = Power(fft[(right + _size) % _size]);
        }
        if (n < 16) return double.PositiveInfinity;
        power[..n].Sort();
        // Convert the median power of complex Gaussian noise to its mean.
        return power[n / 2] / Math.Log(2);
    }

    private double? Estimate()
    {
        int bins = _bins.Length;
        Span<double> nearbyA = stackalloc double[Windows];
        Span<double> nearbyB = stackalloc double[Windows];
        for (int w = 0; w < Windows; w++)
        {
            for (int i = 0; i < _size; i++)
            {
                int n = 2 * (w * _size + i);
                var a = new Complex(_a[n], _a[n + 1]);
                var b = new Complex(_b[n], _b[n + 1]);
                if (!(Power(a) < 1 && Power(b) < 1)) return null;
                _fftA[i] = a * _hann[i];
                _fftB[i] = b * _hann[i];
            }
            TdoaPairAnalyzer.Fft(_fftA, false, CancellationToken.None);
            TdoaPairAnalyzer.Fft(_fftB, false, CancellationToken.None);
            nearbyA[w] = NearbyFloor(_fftA);
            nearbyB[w] = NearbyFloor(_fftB);
            for (int j = 0; j < bins; j++)
            {
                var a = _fftA[_bins[j]];
                var b = _fftB[_bins[j]];
                _points[w * bins + j] = new(Power(a), Power(b), a * Complex.Conjugate(b));
            }
        }

        // Reject persistent lines and their Hann skirts on either antenna.
        // A strong single tone can otherwise masquerade as perfectly shared noise.
        var spectrumA = new double[bins];
        var spectrumB = new double[bins];
        Span<double> temp = stackalloc double[Windows];
        for (int j = 0; j < bins; j++)
        {
            for (int w = 0; w < Windows; w++) temp[w] = _points[w * bins + j].A;
            temp.Sort();
            spectrumA[j] = temp[Windows / 2];
            for (int w = 0; w < Windows; w++) temp[w] = _points[w * bins + j].B;
            temp.Sort();
            spectrumB[j] = temp[Windows / 2];
        }
        double floorA = spectrumA.Order().ElementAt(bins / 2);
        double floorB = spectrumB.Order().ElementAt(bins / 2);
        if (Math.Min(floorA, floorB) < 1e-16) return null;
        var excluded = new bool[bins];
        for (int j = 0; j < bins; j++)
        {
            double peak = Math.Max(spectrumA[j] / floorA, spectrumB[j] / floorB);
            if (peak > 1000) return null;
            if (peak > 5) Array.Fill(excluded, true, Math.Max(0, j - 1), Math.Min(bins, j + 2) - Math.Max(0, j - 1));
        }
        int usable = excluded.Count(x => !x);
        if (usable < MinimumBins || usable < bins * .6) return null;

        // Use quiet snapshots on BOTH antennas. Speech bursts and static
        // crashes must not set the covariance used for positioning the loop.
        Span<Point> totals = stackalloc Point[Windows];
        Span<double> peaks = stackalloc double[Windows];
        for (int w = 0; w < Windows; w++)
        {
            Point total = default;
            double peak = 0;
            for (int j = 0; j < bins; j++)
            {
                if (excluded[j]) continue;
                var p = _points[w * bins + j];
                total = new(total.A + p.A, total.B + p.B, total.Cross + p.Cross);
                peak = Math.Max(peak, Math.Max(p.A / floorA, p.B / floorB));
            }
            totals[w] = total;
            peaks[w] = peak;
            temp[w] = total.A;
        }
        temp.Sort();
        double quietA = temp[Windows / 4];
        for (int w = 0; w < Windows; w++) temp[w] = totals[w].B;
        temp.Sort();
        double quietB = temp[Windows / 4];
        nearbyA.Sort();
        nearbyB.Sort();
        if (quietA > 4 * usable * nearbyA[Windows / 2] || quietB > 4 * usable * nearbyB[Windows / 2])
            return null;
        int kept = 0;
        double aa = 0, bb = 0;
        Complex cross = Complex.Zero;
        for (int w = 0; w < Windows; w++)
        {
            var p = totals[w];
            if (peaks[w] > 16 || p.A > 2 * quietA || p.B > 2 * quietB) continue;
            kept++;
            aa += p.A;
            bb += p.B;
            cross += p.Cross;
        }
        if (kept < 8 || kept * usable < 144 || !(aa > 0 && bb > 0)) return null;

        // Pool complex correlations before squaring: this is the ideal noise
        // projection for ONE complex weight across the band, not an SNR promise.
        return Math.Clamp(Power(cross) / (aa * bb), 0, 1);
    }
}
