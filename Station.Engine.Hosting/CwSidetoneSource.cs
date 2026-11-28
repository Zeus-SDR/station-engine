// SPDX-License-Identifier: GPL-2.0-or-later
//
// Zeus — OpenHPSDR Protocol-1 / Protocol-2 client.
// Copyright (C) 2025-2026 Douglas J. Cerrato (KB2UKA), Christian Suarez (N9WAR), and contributors.

namespace Zeus.Server;

/// <summary>
/// Host-side sidetone generator for CW keying. WDSP exports no sidetone
/// API in the libraries we ship (re-verified 2026-08-23: `nm -D libwdsp.so |
/// grep -i sidetone` is empty across linux-x64, linux-arm64, osx-arm64,
/// osx-x64), so
/// — like the carrier itself in <see cref="CwEngine"/> — we synthesise the
/// monitor tone in C# and mix it into the RX audio buffer just before the
/// pipeline publishes the block. Sinking through the existing RX audio bus
/// lets browser, native and TCI outputs hear both hardware and host keying.
/// A radio that monitors its paddle locally needs only the host-keyed mix.
///
/// Single instance per process — registered as a singleton. Multiple
/// keying sources can drive it concurrently:
/// <list type="bullet">
///   <item><see cref="CwEngine"/> for macro / cw_msg / cw_macros / raw-key</item>
///   <item><c>ExternalPttService</c> for the HL2 KEY-jack and any other
///         hardware key the radio reports via its C&amp;C status path</item>
/// </list>
/// Calls to <see cref="Down"/> and <see cref="Up"/> are idempotent — two
/// <c>Down</c> in a row do not double the envelope, and an <c>Up</c> with
/// no preceding <c>Down</c> is a no-op. P2 has independent inputs for
/// key status and the <see cref="HostIambicKeyer"/> that emulates legacy
/// Orion paddles. The PC hears one tone while any of these inputs is keyed.
/// </summary>
public sealed class CwSidetoneSource
{
    /// <summary>Mono RX audio output rate — matches
    /// <c>DspPipelineService.AudioOutputRateHz</c>. The render path is
    /// always called against the RX audio buffer so the rate has to track
    /// the WDSP RXA output.</summary>
    public const int OutputRateHz = 48_000;

    /// <summary>Raised-cosine attack / release length in samples. 5 ms at
    /// 48 kHz = 240 samples. Same envelope shape and length as the on-air
    /// CW envelope in <see cref="CwEngine"/> so the sidetone the operator
    /// hears matches what's actually being transmitted; shorter than 2 ms
    /// produces audible monitor clicks, longer than 10 ms starts to round
    /// off short dits at 30+ WPM.</summary>
    private const int RampSamples = 240;

    private const int MinPitchHz = 200;
    private const int MaxPitchHz = 1200;
    private const double MinGainDb = -60.0;
    private const double MaxGainDb = 0.0;
    private const double SilenceLinear = 1e-4; // < -80 dBFS — operator can't hear

    // --- Hot-path state — read/written only by RenderInto (DSP thread) ---

    private double _phase;
    private Envelope _monitorEnvelope = new();
    private Envelope _engineEnvelope = new();

    // P2 key-jack status and CwEngine may overlap. A release from one
    // source must not end the other's element.
    private volatile bool _keyed;
    private volatile bool _hardwareKeyed;

    // Pitch is a single 4-byte field — volatile read/write is atomic on
    // every platform we ship to.
    private volatile int _pitchHz = 600;
    private volatile bool _enabled = true;

    private volatile float _gainLinear = (float)Math.Pow(10.0, -10.0 / 20.0);

    // --- Paddle-emulator mailbox (P2 RX thread → DSP render thread) ---

    // One word so a render cannot observe a new jack level without the
    // rising edge that produced it, or a stale edge after the level has
    // already moved. Bits 0..1 are the live jacks; bits 2..3 are latched
    // rises. SetPaddles is the single level writer (P2 RX thread) and
    // publishes both halves with one CompareExchange.
    private const int LevelDotBit = 1 << 0;
    private const int LevelDashBit = 1 << 1;
    private const int PendingDotBit = 1 << 2;
    private const int PendingDashBit = 1 << 3;
    private const int LevelMask = LevelDotBit | LevelDashBit;
    private const int PendingMask = PendingDotBit | PendingDashBit;

    private int _paddleWord;
    // ReleasePaddles(reset: true) asks the render thread to Reset() the
    // emulator at the start of the next block.
    private int _resetRequested;
    // Immutable holder so the four-field config publishes as a single
    // atomic reference; the struct itself is larger than a pointer.
    private volatile PaddleConfigHolder? _paddleConfig;
    // DSP-thread-owned. Never touched from SetPaddles/ReleasePaddles.
    private readonly HostIambicKeyer _paddleKeyer = new();

    private sealed class PaddleConfigHolder
    {
        public readonly HostIambicKeyerConfig Config;
        public PaddleConfigHolder(HostIambicKeyerConfig config) => Config = config;
    }

    /// <summary>Operator commanded key-down. Idempotent — repeated calls
    /// without an intervening <see cref="Up"/> are a no-op (do not
    /// re-trigger the attack ramp). Cheap; safe from any thread.</summary>
    public void Down() => _keyed = true;

    /// <summary>Operator commanded key-up. Idempotent — repeated calls
    /// without an intervening <see cref="Down"/> are a no-op. Cheap; safe
    /// from any thread. Does not cut a paddle-emulator element — the two
    /// keying inputs are OR'd.</summary>
    public void Up() => _keyed = false;

    internal void SetHardwareKey(bool down) => _hardwareKeyed = down;

    /// <summary>
    /// Publish the current raw paddle levels and keyer knobs. Callable from
    /// any thread (the Protocol-2 RX thread in production). Rising edges
    /// are latched so a tap that fits between two <see cref="RenderInto(Span{float})"/>
    /// calls still produces an element.
    /// </summary>
    public void SetPaddles(bool dot, bool dash, HostIambicKeyerConfig config)
    {
        // Hi-priority status arrives hundreds of times a second. The holder
        // is immutable, so an unchanged config keeps the published instance.
        var published = _paddleConfig;
        if (published is null || published.Config != config)
            _paddleConfig = new PaddleConfigHolder(config);
        int newLevels = (dot ? LevelDotBit : 0) | (dash ? LevelDashBit : 0);
        int word = Volatile.Read(ref _paddleWord);
        while (true)
        {
            int oldLevels = word & LevelMask;
            int rising = 0;
            if (dot && (oldLevels & LevelDotBit) == 0) rising |= PendingDotBit;
            if (dash && (oldLevels & LevelDashBit) == 0) rising |= PendingDashBit;
            // Keep edges already latched, add rises from this update, and
            // replace the live levels. One CAS, so the two halves publish
            // together.
            int updated = (word & PendingMask) | rising | newLevels;
            int seen = Interlocked.CompareExchange(ref _paddleWord, updated, word);
            if (seen == word) return;
            word = seen;
        }
    }

    /// <summary>
    /// Release both paddles. With <paramref name="reset"/> true, the render
    /// thread <see cref="HostIambicKeyer.Reset"/>s the emulator at the start
    /// of its next block (disconnect, or leaving legacy-iambic mode). The
    /// audible tone still ramps down through the raised-cosine envelope.
    /// </summary>
    public void ReleasePaddles(bool reset)
    {
        Interlocked.And(ref _paddleWord, reset ? ~(LevelMask | PendingMask) : ~LevelMask);
        if (reset)
            Volatile.Write(ref _resetRequested, 1);
    }

    /// <summary>Set the sidetone pitch. Clamped to a sane operator range
    /// (200..1200 Hz — narrower than WDSP's CW bandpass even at extremes
    /// so the sidetone always sits where the receiver expects it).</summary>
    public void SetPitchHz(int hz) => _pitchHz = Math.Clamp(hz, MinPitchHz, MaxPitchHz);

    /// <summary>Mute the monitor without changing the saved gain or
    /// freezing the paddle keyer's timing state.</summary>
    public void SetEnabled(bool enabled) => _enabled = enabled;

    /// <summary>Set sidetone gain. -60..0 dB. Above 0 risks clipping the
    /// mix with band RX; below -60 is effectively silent.</summary>
    public void SetGainDb(double db)
    {
        double clamped = Math.Clamp(db, MinGainDb, MaxGainDb);
        float linear = (float)Math.Pow(10.0, clamped / 20.0);
        _gainLinear = linear;
    }

    /// <summary>Published paddle-config holder. Equal configs share one
    /// instance. Test seam.</summary>
    internal object? PublishedPaddleConfigForTest => _paddleConfig;

    /// <summary>True when a raw paddle level is still published. Test seam.</summary>
    internal bool PaddlesHeldForTest =>
        (Volatile.Read(ref _paddleWord) & LevelMask) != 0;

    /// <summary>True when the render thread has been asked to reset the
    /// emulator and has not consumed the request yet. Test seam.</summary>
    internal bool PaddleResetPendingForTest => Volatile.Read(ref _resetRequested) != 0;

    /// <summary>True when the generator is producing non-silence — either
    /// currently keyed, with an unprocessed release edge pending render,
    /// still inside the release ramp, or with the paddle emulator holding
    /// timing state / a pending press.</summary>
    internal bool IsActive =>
        _keyed
        || _hardwareKeyed
        || _monitorEnvelope.Active
        || (Volatile.Read(ref _paddleWord) & (LevelMask | PendingMask)) != 0
        || Volatile.Read(ref _resetRequested) != 0
        || !_paddleKeyer.IsIdle;

    /// <summary>
    /// Mix sidetone samples into <paramref name="dst"/> (additive, not
    /// overwrite — caller's existing audio survives). When neither
    /// currently keyed nor mid-release-ramp, returns immediately without
    /// touching <paramref name="dst"/>.
    ///
    /// Called from <c>DspPipelineService.Tick</c> on every audio block.
    /// Must be cheap when idle (the no-keying common case) and must not
    /// allocate.
    /// </summary>
    /// <returns>True if any non-zero samples were written. Useful for the
    /// caller to decide whether to skip a publish that would otherwise be
    /// pure silence.</returns>
    public bool RenderInto(Span<float> dst) => RenderInto(dst, default);

    // Both mixes use the same oscillator. The radio mix has its own envelope
    // so a paddle release cannot bleed into it, even across a CWX attack.
    internal bool RenderInto(Span<float> dst, Span<float> radio)
    {
        if (!radio.IsEmpty && radio.Length < dst.Length)
            throw new ArgumentException("The radio buffer must cover the full destination block.", nameof(radio));

        bool reset = Interlocked.Exchange(ref _resetRequested, 0) != 0;
        // And returns the word before the pending bits were cleared.
        int word = Interlocked.And(ref _paddleWord, ~PendingMask);
        if (reset) _paddleKeyer.Reset();
        bool latchedDot = (word & PendingDotBit) != 0;
        bool latchedDash = (word & PendingDashBit) != 0;
        bool liveDot = (word & LevelDotBit) != 0;
        bool liveDash = (word & LevelDashBit) != 0;
        var config = _paddleConfig?.Config ?? default;
        // Latch bits are physical jack edges. HostIambicKeyer swaps
        // internally when PaddleReverse is set, so a reversed dot tap
        // enters PREDASH and a physical-dot consumption test never
        // matches — the latch then looks held for the rest of the block.
        // Swap once into the keyer's logical space and step with the
        // swap already applied. Direct HostIambicKeyer callers still
        // pass PaddleReverse themselves.
        if (config.PaddleReverse)
        {
            (liveDot, liveDash) = (liveDash, liveDot);
            (latchedDot, latchedDash) = (latchedDash, latchedDot);
            config = config with { PaddleReverse = false };
        }
        bool paddleActive = !_paddleKeyer.IsIdle
            || latchedDot || latchedDash
            || liveDot || liveDash;

        bool engineKeyed = _keyed;
        bool hardwareKeyed = _hardwareKeyed;
        if (!paddleActive && !engineKeyed && !hardwareKeyed && !_monitorEnvelope.Active)
            return false;

        float gain = _gainLinear;
        if (gain < SilenceLinear && !paddleActive) return false;
        double phaseStep = 2.0 * Math.PI * _pitchHz / OutputRateHz;
        bool enabled = _enabled;
        bool wrote = false;
        for (int i = 0; i < dst.Length; i++)
        {
            bool paddleOut = false;
            if (paddleActive)
            {
                paddleOut = _paddleKeyer.Step(liveDot || latchedDot, liveDash || latchedDash, in config);
                if (latchedDot && (_paddleKeyer.InPredot || _paddleKeyer.DotMemory))
                    latchedDot = false;
                if (latchedDash && (_paddleKeyer.InPredash || _paddleKeyer.DashMemory))
                    latchedDash = false;
                engineKeyed = _keyed;
                hardwareKeyed = _hardwareKeyed;
            }

            double monitor = _monitorEnvelope.Advance(engineKeyed || hardwareKeyed || paddleOut);
            double engine = _engineEnvelope.Advance(engineKeyed);
            if (enabled && (monitor > 0 || engine > 0))
            {
                double sine = Math.Sin(_phase);
                if (monitor > 0)
                {
                    dst[i] += (float)(gain * monitor * sine);
                    wrote = true;
                }
                if (!radio.IsEmpty && engine > 0)
                    radio[i] += (float)(gain * engine * sine);
            }
            _phase += phaseStep;
            if (_phase > 2.0 * Math.PI) _phase -= 2.0 * Math.PI;
        }
        return wrote;
    }

    private struct Envelope()
    {
        private bool _keyed;
        private int _pos = RampSamples;
        private double _level;
        private double _edgeStart;

        public readonly bool Active => _keyed || _pos < RampSamples;

        public double Advance(bool down)
        {
            if (down != _keyed)
            {
                // An edge can arrive before the preceding ramp completes.
                _edgeStart = _level;
                _keyed = down;
                _pos = 0;
            }
            double target = down ? 1.0 : 0.0;
            double progress = _pos < RampSamples
                ? 0.5 * (1.0 - Math.Cos(Math.PI * _pos / RampSamples))
                : 1.0;
            _level = _edgeStart + (target - _edgeStart) * progress;
            if (_pos < RampSamples) _pos++;
            return _level;
        }
    }
}
