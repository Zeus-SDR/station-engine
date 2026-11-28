// SPDX-License-Identifier: GPL-2.0-or-later
using Zeus.Contracts;

namespace Zeus.Server;

/// <summary>
/// Receives demodulated audio frames produced by DspPipelineService.Tick.
/// Both the regular RX path and the TX-monitor path publish through this
/// seam, so an implementation handles whatever audio reaches the operator's
/// speakers.
///
/// Default registration is <see cref="WebSocketAudioSink"/>, which fans out
/// to connected WS clients via <c>StreamingHub.Broadcast(in AudioFrame)</c>.
/// Desktop mode swaps in a native miniaudio sink in place of the WebSocket
/// fan-out (Phase 2b).
///
/// Publish runs on the DSP tick thread and must not block or allocate
/// beyond what the existing Broadcast already does — see
/// <c>StreamingHub.Broadcast(in AudioFrame)</c> for the cost model.
/// </summary>
public interface IRxAudioSink
{
    // The P2 radio jack can already hear the FPGA keyer. Other destinations
    // need the complete host monitor, including the local paddle.
    bool UsesP2SpeakerMix => false;

    void Publish(in AudioFrame frame);

    /// <summary>
    /// Publish audible TX-monitor audio. The default preserves the ordinary
    /// output path used by browser and radio-speaker sinks. Native PC audio
    /// overrides this lane so monitor samples can bypass the RX anti-crackle
    /// prebuffer without changing RX buffering itself.
    /// </summary>
    void PublishTxMonitor(in AudioFrame frame) => Publish(in frame);

    /// <summary>
    /// Publish a CW sidetone-only frame. The default is a no-op because the
    /// ordinary audio frame still carries the sidetone to host outputs. Radio
    /// speaker sinks may override this lane when they must distinguish local
    /// sidetone from RX, TX-monitor, or external mixed audio while keyed.
    /// Runs on the DSP tick thread under the same cost model as
    /// <see cref="Publish"/>.
    /// </summary>
    void PublishCwSidetone(in AudioFrame frame) { }

    /// <summary>
    /// Publish a frame that is EXEMPT from the operator's RX master mute
    /// (<see cref="RxAudioMuteState"/>). Used only for local monitor audio the
    /// operator explicitly asked to hear — Recorder playback and TX Monitor
    /// preview — so a muted radio still lets them monitor their own audio on the
    /// PC output. The DEFAULT is a no-op so exempt audio never leaks to the
    /// WebSocket fan-out or the onboard-speaker sinks; only
    /// <see cref="NativeAudioSink"/> (the desktop PC output the operator hears)
    /// overrides it. Real RX audio never travels this lane — the pipeline keeps it
    /// on <see cref="Publish"/>, which stays muted. Runs on the DSP tick thread
    /// under the same cost model as <see cref="Publish"/>.
    /// </summary>
    void PublishExempt(in AudioFrame frame) { }

    /// <summary>
    /// Publish audible TX-monitor audio while exempt from RX master mute.
    /// The default preserves each sink's existing mute-exempt behavior;
    /// native PC audio overrides this to select its low-latency lane.
    /// </summary>
    void PublishTxMonitorExempt(in AudioFrame frame) => PublishExempt(in frame);

    /// <summary>
    /// Publish live receive audio that full duplex (DUP) carries through a
    /// keyed interval and its post-TX drain. The default is the ordinary lane,
    /// so host outputs are unchanged. Radio-speaker sinks, which reject the
    /// ordinary lane while transmitting, override this so DUP stays audible on
    /// the radio's own speaker/headphone jack.
    /// </summary>
    void PublishDuplexRx(in AudioFrame frame) => Publish(in frame);

    /// <summary>
    /// Publish the receive-only block of a MON + DUP tick. Host outputs already
    /// hear this audio inside the TX-monitor mix, so the default is a no-op.
    /// Radio-speaker sinks, which never play TX-monitor audio, override this so
    /// receive stays audible on the radio while MON is on.
    /// </summary>
    void PublishDuplexRxBesideTxMonitor(in AudioFrame frame) { }
}
