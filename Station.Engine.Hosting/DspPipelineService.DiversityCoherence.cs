// SPDX-License-Identifier: GPL-2.0-or-later

using Zeus.Contracts;
using Zeus.Protocol2;

namespace Zeus.Server;

internal sealed record DiversityCoherenceReading(string Status, double? CoherenceSquared = null,
    double? PotentialDb = null, long? SampleId = null, long? ContextId = null, long? AgeMs = null,
    int? TrialAdc0Db = null, int? TrialAdc1Db = null);

internal readonly record struct CoherenceInput(long TuningGeneration, long OverloadGeneration,
    long TrialSettledAt, int Adc0, int Adc1, bool Preamp, int Rate, long Low, long High);

public partial class DspPipelineService
{
    private readonly object _coherenceReadGate = new();
    private DiversityCoherenceCapture? _coherenceCapture;
    private long _coherenceContextId;
    private long _coherenceSampleId;

    // Called on primary RX before the listening weights, fallback or impulse guard.
    // The packet producer never waits for a consumer, allocates or computes spectra.
    private void CaptureDiversityCoherence(in IqFrame frame)
    {
        if (Volatile.Read(ref _coherenceCapture) is not { } capture) return;
        long now = Environment.TickCount64;
        if (_keyed || !_divEnabled || capture.Expired(now))
            Interlocked.CompareExchange(ref _coherenceCapture, null, capture);
        else
            capture.Append(in frame, now);
    }

    private void ValidateCoherenceInput()
    {
        // Catch an ATT or preamp change followed by an immediate restore
        // between polls. Gain, phase and listening source are after this tap.
        if (Volatile.Read(ref _coherenceCapture) is { } capture
            && (ReadCoherenceInput(out var current) is not null || current != capture.Input))
            Interlocked.CompareExchange(ref _coherenceCapture, null, capture);
    }

    private string? ReadCoherenceInput(out CoherenceInput input)
    {
        input = default;
        var (state, context, settledAt, blocked) = _radio.SnapshotCoherenceInput();
        if (blocked is not null) return blocked;
        if (_keyed || !_divEnabled || state.Mode is not (RxMode.LSB or RxMode.USB)
            || state.SampleRate is < 48000 or > 1536000) return "unavailable";
        var mode = RadioService.EffectiveEngineMode(state.Mode, state.VfoHz, state.FreeDvForcesUsb);
        var (low, high) = RawDiversityPassbandHz(state, mode);
        input = new(context.TuningGeneration, context.OverloadGeneration, settledAt,
            context.Adc0Attenuation, context.Adc1Attenuation, context.PreampOn, state.SampleRate, low, high);
        return DiversityCoherenceCapture.Supports(input) ? null : "unavailable";
    }

    internal DiversityCoherenceReading ReadDiversityCoherence(bool enabled)
    {
        // Serialize readers only. Multiple open panels see the same completed batch.
        lock (_coherenceReadGate)
        {
            if (!enabled) return Stop("disabled");
            if (!_keyed && _radio.ActiveDiversityTrialPair() is { } pair)
                return Stop("busy") with { TrialAdc0Db = pair.Adc0, TrialAdc1Db = pair.Adc1 };
            if (ReadCoherenceInput(out var input) is { } blocked) return Stop(blocked);

            long now = Environment.TickCount64;
            var capture = Volatile.Read(ref _coherenceCapture);
            if (capture is null || capture.Input != input || capture.Expired(now))
            {
                capture = new(input, ++_coherenceContextId, now);
                Volatile.Write(ref _coherenceCapture, capture);
                return new("measuring", ContextId: _coherenceContextId);
            }

            var result = capture.Read(now, ref _coherenceSampleId);
            // A hardware change, TX edge or packet loss during FFT invalidates the result.
            if (ReadCoherenceInput(out var current) is { } changed) return Stop(changed);
            if (input != current || Volatile.Read(ref _coherenceCapture) != capture)
                return Stop("measuring");
            return result;
        }

        DiversityCoherenceReading Stop(string status)
        {
            Volatile.Write(ref _coherenceCapture, null);
            return new(status);
        }
    }
}
