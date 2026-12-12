// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace Zeus.Server;

// Signed raw-IQ frequencies. The two coefficients are corrections to the
// current scalar mix in physical ADC order, independent of the phase reference.
internal readonly record struct DiversityBand(double LowHz, double HighHz, Complex DeltaA, Complex DeltaB);
internal sealed record DiversityBandPlan(DiversityBand[] Bands, double NoiseReductionDb,
    double VoiceChangeDb, double SnrImprovementDb, double? CombinedSnrDb = null,
    double? HeldOutAntenna1SnrDb = null, double? HeldOutAntenna2SnrDb = null);

internal sealed class DiversityBandSession(int sampleRate, DiversityBandPlan plan)
{
    private readonly DiversityBandProcessor _processor = new(sampleRate, plan);
    private uint? _previousSequence;

    // Only the estimator thread prepares new coefficients. The packet thread
    // owns the delay line, including resets after gaps and manual comparison.
    internal void Update(DiversityBandPlan next) => _processor.SetPlan(next);

    internal void Reset()
    {
        if (_previousSequence.HasValue) _processor.Reset();
        _previousSequence = null;
    }

    internal void Process(uint sequence, ReadOnlySpan<double> first, ReadOnlySpan<double> second,
        Span<double> output, bool protectedSamples)
    {
        if (_previousSequence is uint previous && sequence != unchecked(previous + 1)) Reset();
        _previousSequence = sequence;
        _processor.Process(first, second, output, protectedSamples);
    }
}
