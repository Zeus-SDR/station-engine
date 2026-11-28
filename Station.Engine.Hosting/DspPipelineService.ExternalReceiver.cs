// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Douglas J. Cerrato (KB2UKA) and contributors.

using Zeus.Contracts;

namespace Zeus.Server;

// External receiver audio (docs/designs/external-receiver-audio-port.md).
// A product-operated radio's finished receive audio enters here, and only
// here, while the engine has no radio of its own. It reaches only the
// per-receiver ReceiverAudioAvailable event (CW decoder, WSPR decoder, TCI)
// and the product capture leases on both RX taps: external audio has no
// local DSP or plugin chain, so the processed and data taps get the same
// block. It never raises
// RxAudioAvailable and never reaches the speaker/browser broadcast, the
// recorder's monitor injection, plugins, VSTs or WDSP. Nothing in the tick
// calls this method.
public partial class DspPipelineService
{
    internal IAudioModemPort ExternalAudioModem => _audioModem;

    // Apply only to DSP configuration, never to persisted radio preferences.
    internal StateDto ExternalModemTxState(StateDto state) =>
        _externalReceiverPort?.TryGetContext(0, out var context) == true
            && context.Mode == RxMode.FreeDv && context.ModemTransmit
            ? state with { Mode = RxMode.FreeDv, VfoHz = context.VfoHz, TxReceiverIndex = 0, SplitEnabled = false }
            : state;

    private bool _externalModemConfigured;
    private void OnExternalModemContextChanged()
    {
        bool freeDv = _externalReceiverPort?.TryGetContext(0, out var context) == true && context.Mode == RxMode.FreeDv;
        // The external receiver owns the modem, not a local receiver, so the
        // RADE status reports no LSB band convention (a value left by an
        // earlier local radio would otherwise hold) and AUTO omits its RADE V2
        // on USB step: on a Flex that step would re-command the slice from
        // DIGL to DIGU and back on every scan pass.
        if (freeDv) _radio.PublishFreeDvOwner(-1, conventionLsb: false);
        bool apply = freeDv || _externalModemConfigured;
        _externalModemConfigured = freeDv;
        if (apply) OnRadioStateChanged(_radio.Snapshot());
    }

    private readonly ExternalReceiverPort? _externalReceiverPort;

    /// <summary>
    /// True while a product-operated radio's receiver owns receiver 0's capture
    /// taps: <see cref="PublishExternalReceiverAudio"/> feeds them from the
    /// port's receive thread. A tick block then holds only engine-side audio
    /// (the Kiwi, sidetone, local playback) and goes to the operator's output
    /// alone; publishing it to the same receiver-0 taps would splice it into
    /// that radio's capture. The port refuses a source whenever the engine owns
    /// a radio, so this is always false on an HPSDR station.
    /// </summary>
    private bool ExternalReceiverOwnsReceiverZeroTaps => _externalReceiverPort?.IsActive == true;
    private readonly object _externalReceiverAudioGate = new();
    private readonly float[] _externalReceiverAudioBuf =
        new float[ExternalReceiverPort.MaxSamplesPerBlock];

    /// <summary>
    /// Publishes one block of external receiver audio (48 kHz mono float32).
    /// Does nothing unless the external receiver port is active for
    /// <paramref name="receiver"/> and its context is not transmitting.
    /// </summary>
    public void PublishExternalReceiverAudio(int receiver, ReadOnlySpan<float> samples)
    {
        var port = _externalReceiverPort;
        if (port is null
            || samples.IsEmpty
            || samples.Length > _externalReceiverAudioBuf.Length
            || !port.TryGetContext(receiver, out var context)
            || context.Transmitting)
            return;

        lock (_externalReceiverAudioGate)
        {
            samples.CopyTo(_externalReceiverAudioBuf);
            var block = new ReadOnlyMemory<float>(_externalReceiverAudioBuf, 0, samples.Length);
            ReceiverAudioAvailable?.Invoke(receiver, AudioOutputRateHz, block);
            _productPluginAudio?.PublishRxAudio(receiver, AudioOutputRateHz, block.Span);
            _productPluginAudio?.PublishRxDataAudio(receiver, AudioOutputRateHz, block.Span);
        }
    }
}
