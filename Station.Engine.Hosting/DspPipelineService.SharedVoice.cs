// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace Zeus.Server;

public partial class DspPipelineService
{
    private readonly object _voiceMeasurementGate = new();
    private VoiceMeasurement? _voiceMeter, _voiceOptimizer;
    private VoiceReading? _lastOptimizedVoice;

    private sealed class VoiceMeasurement(DiversityMeasurementContext context, long generation)
    {
        public DiversityMeasurementContext Context { get; } = context;
        public long Generation { get; } = generation;
        public DiversitySnrCapture? Capture { get; set; }
        public TaskCompletionSource<VoiceReading?> Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Never cache a sweep, the mutable IQ buffers or an instruction to change the radio.
    private sealed record VoiceReading(DiversityMeasurementContext Context, long Generation, long At,
        DiversitySnrResult Meter);

    private async Task<DiversitySnrResult> ShareVoiceMeasurementAsync(bool readOnly,
        Func<VoiceMeasurement, Task<DiversitySnrResult>> run, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long generation = Interlocked.Read(ref _diversityTrackingGeneration);
        var (_, context) = _radio.SnapshotDiversityMeasurement();
        VoiceMeasurement? preceding;
        VoiceReading? cached;
        var owner = new VoiceMeasurement(context, generation);
        lock (_voiceMeasurementGate)
        {
            preceding = _voiceOptimizer ?? _voiceMeter;
            cached = _lastOptimizedVoice;
            if (readOnly)
            {
                if (preceding is null && (cached is null || cached.Context != context
                    || cached.Generation != generation || Stopwatch.GetElapsedTime(cached.At) >= VoiceReadoutInterval))
                {
                    cached = null;
                    _voiceMeter = owner;
                }
            }
            else
            {
                if (_voiceOptimizer is not null)
                    return new("busy", "Voice optimization is already in progress.");
                _voiceOptimizer = owner;
                _lastOptimizedVoice = null;
            }
        }

        if (readOnly && (preceding is not null || cached is not null))
        {
            // An HTTP disconnect only cancels this subscriber. A subsequent meter
            // must never own the optimizer's RF trial or receive its apply action.
            var reading = preceding is null ? cached : await preceding.Finished.Task.WaitAsync(token);
            if (reading is null || reading.Generation != Interlocked.Read(ref _diversityTrackingGeneration)
                || !_radio.DiversityMeasurementIsCurrent(reading.Context))
                return new("stale", "Waiting for the next voice SNR measurement.");
            return reading.Meter with { ComparisonAntenna = ReportedDiversityComparisonAntenna(),
                ListeningAntenna = ReportedListeningAntenna() };
        }

        VoiceReading? publication = null;
        try
        {
            if (preceding is not null)
            {
                // The meter started first. Let it finish analyzing the baseline before
                // lending its buffers to the optimizer, which may reuse them for RF trials.
                var prior = await preceding.Finished.Task.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (prior?.Context == context && prior.Generation == generation
                    && preceding.Capture is { Invalidated: false } capture
                    && capture.Completion.Task.IsCompletedSuccessfully && capture.Completion.Task.Result)
                    owner.Capture = capture;
            }

            var result = await run(owner);
            if (readOnly)
                publication = new(context, generation, Stopwatch.GetTimestamp(), result);
            else if (result is { UsedVoice: true, Outcome: "applied" or "no-improvement", CombinedSnrDb: not null })
            {
                var final = context with { Config = result.State?.Diversity ?? context.Config,
                    Adc0Baseline = result.Adc0AttenuationDb ?? context.Adc0Baseline,
                    Adc1Baseline = result.Adc1AttenuationDb ?? context.Adc1Baseline,
                    Adc0Attenuation = result.Adc0AttenuationDb ?? context.Adc0Attenuation,
                    Adc1Attenuation = result.Adc1AttenuationDb ?? context.Adc1Attenuation };
                publication = new(final, generation, Stopwatch.GetTimestamp(),
                    new("measured", "SNR estimated from voice in the receive passband.",
                        Antenna1SnrDb: result.Antenna1SnrDb, Antenna2SnrDb: result.Antenna2SnrDb,
                        CombinedSnrDb: result.CombinedSnrDb, UsedVoice: true, VoicePower: result.VoicePower,
                        NoiseSample: result.NoiseSample, AdaptiveBands: result.AdaptiveBands));
            }
            else if (result.Outcome == "insufficient-signal")
                publication = new(context, generation, Stopwatch.GetTimestamp(),
                    new(result.Outcome, result.Message, UsedVoice: true));
            return result;
        }
        finally
        {
            lock (_voiceMeasurementGate)
            {
                if (readOnly) _voiceMeter = null;
                else
                {
                    _voiceOptimizer = null;
                    _lastOptimizedVoice = publication;
                }
                owner.Finished.TrySetResult(publication);
            }
        }
    }
}
