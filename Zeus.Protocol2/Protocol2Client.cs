// SPDX-License-Identifier: GPL-2.0-or-later
//
// Zeus — OpenHPSDR Protocol-1 / Protocol-2 client.
// Copyright (C) 2025-2026 Douglas J. Cerrato (KB2UKA),
//                         Christian Suarez (N9WAR), and contributors.
//
// This program is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 2 of the License, or (at your
// option) any later version. See the LICENSE file at the root of this
// repository for the full text, or https://www.gnu.org/licenses/.
//
// Zeus is an independent reimplementation in .NET — not a fork. Its
// Protocol-1 / Protocol-2 framing, WDSP integration, meter pipelines, and
// TX behaviour were informed by studying the Thetis project
// (https://github.com/ramdor/Thetis), the authoritative reference
// implementation in the OpenHPSDR ecosystem. Zeus gratefully acknowledges
// the Thetis contributors whose work made this possible:
//
//   Richard Samphire (MW0LGE), Warren Pratt (NR0V),
//   Laurence Barker (G8NJJ),   Rick Koch (N1GP),
//   Bryan Rambo (W4WMT),       Chris Codella (W2PA),
//   Doug Wigley (W5WC),        FlexRadio Systems,
//   Richard Allen (W5SD),      Joe Torrey (WD5Y),
//   Andrew Mansfield (M0YGG),  Reid Campbell (MI0BOT),
//   Sigi Jetzlsperger (DH1KLM).
//
// Thetis itself continues the GPL-governed lineage of FlexRadio PowerSDR
// and the OpenHPSDR (TAPR/OpenHPSDR) ecosystem; that lineage is preserved
// here. See ATTRIBUTIONS.md at the repository root for the full provenance
// statement and per-component attribution.
//
// Protocol-2 / PureSignal / Saturn-class behaviour was additionally informed
// by pihpsdr (https://github.com/dl1ycf/pihpsdr), maintained by Christoph
// Wüllen (DL1YCF); and by DeskHPSDR
// (https://github.com/dl1bz/deskhpsdr), maintained by Heiko (DL1BZ).
// Both are GPL-2.0-or-later.
//
// WDSP — loaded by Zeus via P/Invoke — is Copyright (C) Warren Pratt
// (NR0V), distributed under GPL v2 or later.
//
// Zeus is distributed WITHOUT ANY WARRANTY; see the GNU General Public
// License for details.

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Zeus.Contracts;
using Zeus.Protocol2.Discovery;

namespace Zeus.Protocol2;

public readonly record struct Protocol2TxIqDiagnostics(
    long InputComplexSamples,
    long PacketsQueued,
    long PacketsSent,
    long QueuedPackets,
    long QueueWriteFailures,
    long SendFailures,
    long ResetDrainedPackets,
    int ScratchComplexSamples,
    uint NextSequence,
    int LastPacketsPerSecond,
    long LastFifoModelSamples,
    DateTimeOffset? LastRateTimestampUtc,
    bool SenderRunning);

/// <summary>
/// Protocol 2 (OpenHPSDR "new protocol" / Thetis "ETH") streaming client.
/// Mirrors Zeus.Protocol1.Protocol1Client's lifecycle surface where it
/// overlaps; Protocol-1-only methods (HL2 dither, N2ADR filter board) are
/// absent here. Wire format verified against Thetis ChannelMaster network.c.
/// </summary>
public sealed partial class Protocol2Client : IDisposable, IAsyncDisposable
{
    private const int SharedSendTimeoutMs = 10;
    private static readonly long SpeakerSendRetryTicks =
        Math.Max(1, Stopwatch.Frequency / 500); // 2 ms
    private const int BufLen = 1444;
    private const int DiscoverySamplesPerPacket = 238;
    private const int DiscoveryPort = 1024;
    private const int ReachabilityReplyBufferSize = 2048;
    // One parallel wave keeps multi-adapter disambiguation bounded by one
    // short wait rather than multiplying latency by the candidate count.
    private const int ReachabilityProbeTimeoutMs = 300;

    // Hi-priority status packet (radio → host on UDP 1025). Thetis treats it
    // as a 60-byte payload (network.c:683-756 reads up through byte 55), but
    // some firmwares pad to a longer length. Gate on "at least byte 19 valid"
    // — that's the highest offset the FWD/REV/exciter decode touches — so we
    // do not silently drop a short packet that still carries the meter ADCs.
    // 4-byte BE u32 P2 sequence header that prefixes every UDP packet, plus
    // the 20-byte hi-pri field range we actually decode (PTT/PLL @ +0,
    // exciter @ +2, FWD @ +10, REV @ +18). Real radios send 60-byte packets;
    // the guard is the minimum we need to safely read every field.
    private const int HiPriSeqHeaderBytes = 4;
    private const int HiPriStatusMinBytes = HiPriSeqHeaderBytes + 20;

    // Longest a coalesced hi-priority payload waits for the socket queue to
    // drain before it is dispatched anyway (see HiPriStatusCoalescer). At the
    // normal cadence (~1 ms keyed, ~200 ms idle) the RX loop keeps up, the
    // queue is empty after every packet and nothing is held at all; this cap
    // only bounds meter / PTT / overload latency during an overload flood.
    internal const int HiPriMaxHoldMs = 2;

    // On ANAN G2 MkII (Orion-II / Saturn) the first two DDC slots are wired
    // to the PureSignal / diversity feedback path. User-visible receivers
    // start at DDC2. pihpsdr's `new_protocol_receive_specific` and
    // `new_protocol_high_priority` both do `ddc = 2 + i` for these boards;
    // we follow the same convention. Firmware differs on whether the RX IQ
    // UDP source port is indexed by logical receiver stream or DDC slot; the
    // demux helper below accepts both forms for RX2.
    private const int G2RxDdc = 2;

    // Saturn implements ten physical DDCs. Its Receive-Specific packet reads
    // the little-endian enable word at bytes 7/8 (Saturn IncomingDDCSpecific.c).
    // Arrays cover the supported maximum; all runtime allocation and port
    // acceptance use the connected board/variant capacity. Reserved feedback
    // and diversity slots keep their existing ownership.
    public const int MaxRxDdc = Zeus.Contracts.WireContract.Protocol2MaxDdc;
    public const int StandardRxDdcCapacity = 8;

    public static int RxDdcCapacityFor(HpsdrBoardKind board, OrionMkIIVariant variant) =>
        board == HpsdrBoardKind.OrionMkII &&
        variant is OrionMkIIVariant.G2 or OrionMkIIVariant.G2_1K ? 10 : StandardRxDdcCapacity;

    public int RxDdcCapacity => RxDdcCapacityFor(_boardKind, _variant);

    // RX IQ data arrives on UDP source ports RxDataPortBase + ddcIndex, i.e.
    // 1035 (DDC0) .. 1044 (DDC9); acceptance uses the connected board capacity.
    private const int RxDataPortBase = 1035;
    private const int RxSilenceBeforeRecoveryMs = 3000;
    private const int RxRecoveryAttemptSpacingMs = 2000;
    private const int RxRecoveryMaxAttempts = 2;
    // Long enough for a displaced Zeus to run out its own recovery (under 30 s
    // in the worst simulated case), short enough to bound relay chatter if the
    // other controller never lets go.
    private const int TakeoverHoldMs = 30_000;
    // Upper bound on how long KeepaliveLoop may skip sends while a recovery
    // restart is in flight. The burst itself lasts ~200 ms; if the queued
    // restart task is delayed past this window (thread-pool saturation), the
    // keepalive must resume so the radio's ~1 s hardware watchdog is never
    // starved by our own recovery machinery — a late burst still toggles
    // run 0→1 and remains effective.
    private const int RxRecoveryKeepaliveSkipMaxMs = 600;

    // Protocol-2 wideband ADC snapshots arrive on source ports 1027..1034.
    // CmdGeneral below enables ADC0 only for the display mode; the firmware
    // emits frame-local sequence numbers 0..profile.PacketsPerFrame-1.
    private const int WidebandDataPortBase = 1027;
    private const int WidebandAdcCount = 8;
    public const int ClassicWidebandSamplesPerPacket = 512;
    public const int ClassicWidebandPacketsPerFrame = 32;
    public const int ClassicWidebandFrameSamples =
        ClassicWidebandSamplesPerPacket * ClassicWidebandPacketsPerFrame;
    // Saturn's wideband FIFO is 8,192 x 64-bit words. Its firmware requests
    // eight extra words around each capture, leaving 8,184 words (32,736
    // int16 samples) for useful ADC data. 528 samples x 62 packets consumes
    // that capacity exactly and produces 1,060-byte UDP payloads, comfortably
    // below the Ethernet MTU after IPv4/UDP headers are added.
    public const int SaturnWidebandSamplesPerPacket = 528;
    public const int SaturnWidebandPacketsPerFrame = 62;
    public const int SaturnWidebandFrameSamples =
        SaturnWidebandSamplesPerPacket * SaturnWidebandPacketsPerFrame;
    public const int WidebandMaxFrameSamples = SaturnWidebandFrameSamples;
    public const int WidebandAdcSampleRateHz = 122_880_000;
    // Snapshot pacing is per-geometry. Saturn's period register accepts any
    // integer millisecond (saturnregisters.c SetWidebandUpdateRate converts
    // ms to 122.88 MHz ticks), and 50 ms stays far inside the FIFO/network
    // budget while doubling the display estimator's averaging rate. Classic
    // gateware pacing is less documented, so it keeps Thetis' 100 ms.
    internal const int ClassicWidebandUpdateRateMs = 100;
    internal const int SaturnWidebandUpdateRateMs = 50;

    internal readonly record struct WidebandCaptureGeometry(
        int SamplesPerPacket,
        int PacketsPerFrame,
        int UpdateRateMs)
    {
        public int FrameSamples => SamplesPerPacket * PacketsPerFrame;
        public int PayloadBytes => SamplesPerPacket * sizeof(short);
    }

    private static readonly WidebandCaptureGeometry ClassicWidebandGeometry =
        new(ClassicWidebandSamplesPerPacket, ClassicWidebandPacketsPerFrame, ClassicWidebandUpdateRateMs);
    private static readonly WidebandCaptureGeometry SaturnWidebandGeometry =
        new(SaturnWidebandSamplesPerPacket, SaturnWidebandPacketsPerFrame, SaturnWidebandUpdateRateMs);

    // Hermes-class radios (Brick2 is the live consumer) use a single ADC
    // and have no PureSignal feedback DDCs reserved at the front of the pool.
    // The user-visible RX maps to DDC0 directly. Radio sends DDC0 IQ from
    // port 1035. Reference: deskhpsdr src/new_protocol.c:1692-1698 — Hermes
    // sets `receiver[i].ddc = i` (not `i + 2` as for Orion/Angelia/MkII).
    private const int HermesRxDdc = 0;

    // Converts Hz to a 32-bit phase-increment word modulo the 122.88 MHz
    // mixer clock.
    // The HPSDR Protocol-2 receiver mixers always operate on phase-word
    // input: the upstream HDL wires the host-supplied 32-bit phase
    // straight into the receiver cores (see `C122_phase_word` in
    // `Hermes.v:1135` and `Hermes.v:1284`, identical pattern in
    // `Orion.v`). The "bit 3 of CmdGeneral[37]" mode-select pihpsdr and
    // Thetis both set has no decoder in `General_CC.v` (and no
    // secondary decoder elsewhere in `Hermes.v` / `Orion.v` —
    // verified). Kept for parity with pihpsdr; this constant is the
    // unconditional Hz→phase conversion. Issue #416.
    //
    // Retained for the PureSignal feedback DDC write below, which stays on the
    // develop-side floating-point scale so this merge changes no PureSignal
    // wire value. Every non-PS site uses FrequencyHzToPhaseWord instead.
    private const double HzToPhase = 34.952533333333333;

    /// <summary>
    /// Convert a frequency to the exact unsigned 32-bit phase increment used
    /// by the 122.88 MHz DDC/DUC mixer clock. Reducing before the integer
    /// multiply preserves the NCO's natural modulo behavior above one clock
    /// while avoiding out-of-range floating-point-to-uint conversions.
    /// </summary>
    internal static uint FrequencyHzToPhaseWord(uint frequencyHz)
    {
        ulong remainderHz = frequencyHz % (uint)WidebandAdcSampleRateHz;
        return (uint)((remainderHz << 32) / (uint)WidebandAdcSampleRateHz);
    }

    private readonly ILogger<Protocol2Client> _log;
    // Fallback path for frames that arrive with no RX sink attached. Production
    // never reads it, and on connect the sink attaches only after the WDSP engine
    // is built, which can block for minutes while FFTW wisdom rebakes after an
    // update. Unbounded, every packet in that window was retained for the life of
    // the process (~12 MB/s at 768 kHz; multi-GB reports). Bounded drop-oldest
    // like Protocol1Client: tools that drain it still see a live stream.
    internal const int IqFrameChannelCapacity = 64;
    private readonly Channel<IqFrame> _iqFrames = Channel.CreateBounded<IqFrame>(
        new BoundedChannelOptions(IqFrameChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });

    private Socket? _sock;
    private string _boundNicDisplay = "(none)";
    private string _rejectedBindNicDisplays = "(none)";
    // Serialize command and speaker datagrams so their Poll(write) + SendTo
    // pairs remain atomic. The 800 Hz TX-IQ stream bypasses this gate: waiting
    // behind a descheduled control sender can drain the radio's small TX FIFO.
    // UDP SendTo preserves each datagram boundary, and TX-IQ retries actual
    // socket backpressure in SendTxIqDatagram.
    private readonly object _udpSendGate = new();
    internal delegate int DatagramSink(ReadOnlySpan<byte> packet, IPEndPoint endpoint, bool requireImmediate);
    internal DatagramSink? DatagramSinkForTesting { get; set; }
    internal Func<bool>? DatagramReadyForTesting { get; set; }
    internal Func<ITxPacingWait> TxPacingWaitFactory { get; set; } = TxPacingWait.Create;
    private Action<byte[]>? _cmdHighPrioritySinkForTesting;
    private Action<int, byte[]>? _commandSinkForTesting;
    private Action<int, byte[]>? _speakerAudioSinkForTesting;
    private IPEndPoint? _radioEndpoint;
    private IPEndPoint? _speakerAudioEndpoint;
    private CancellationTokenSource? _rxCts;
    private Task? _rxTask;
    private Task? _keepaliveTask;
    private int _rxRecoveryRestartActive;
    private long _rxRecoveryRestartSetMs;
    private int _disconnectSignaled;
    // Set when a live controller has taken this radio from us. From then on we
    // send nothing, not even the run=0 stop in StopAsync: the radio is theirs,
    // and a stop would interrupt the new owner's stream (issue 3607).
    private int _streamYielded;
    // TickCount64 deadline set when the operator pressed Take over. Until it
    // passes, this session asserts itself as the radio's stream destination and
    // does not give the radio up. 0 for every ordinary connect.
    private long _takeoverHoldUntilMs;
    private int _sampleRateKhz = 48;
    private uint _rxFreqHz = 14_200_000;
    // RX2 owns its independently tuned DDC. Diversity requests the separate
    // synchronized DDC0/1 pair shared with keyed PureSignal feedback.
    private int _rx2Enabled;
    private int _diversitySourceEnabled;
    private uint _rx2FreqHz = 7_100_000;
    private int _rx1AdcSource;
    private int _rx2AdcSource;
    private int _diversitySourceAdcSource;
    // TX DUC NCO frequency. It falls back to _rxFreqHz for isolated callers,
    // preserving the historic single-frequency model. The Zeus host always
    // sets it independently via SetTxDucFrequency so RX DDCs stay parked while
    // TX follows CTUN, XIT, split, and the selected transmit receiver.
    private uint _txDucFreqHz = 14_200_000;
    private volatile bool _txDucIndependent;
    // Extra user receivers (RX3+) for full multi-DDC. Contiguous after RX2:
    // receiver index i (>= 2) sits on DDC RxBaseDdc(board)+i (so RX3 = DDC
    // base+2). _extraReceiverCount counts RX3.. ; total user receivers =
    // 2 + _extraReceiverCount and RX2 MUST be enabled (no DDC gaps). Indexed by
    // receiver index: _extraRxFreqHz[2] = RX3 NCO, _extraRxAdc[2] = RX3 ADC
    // source, etc. When _extraReceiverCount == 0 the RX1/RX2 path below keeps
    // using the byte-pinned legacy composer, with the operator-selected RX1/RX2
    // ADC sources supplied explicitly. Extras are purely additive and never
    // touch the PureSignal DDC0/1 branch. Read on the RX thread + command
    // threads (volatile-accessed).
    private int _extraReceiverCount;
    private readonly uint[] _extraRxFreqHz = new uint[MaxRxDdc];
    private readonly byte[] _extraRxAdc = new byte[MaxRxDdc];
    // Analyzer-only DDC owned by the hosting wideband pipeline. It is always a
    // physical P2 DDC index (never a logical receiver index), and DDC0/1 are
    // categorically rejected so the PureSignal reservation cannot be touched.
    // -1 disables the stream. Its IQ is surfaced with ReceiverIndex=-1 and is
    // never routed into an operator audio receiver.
    public const int DisplayReceiverIndex = -1;
    private int _displayDdcIndex = -1;
    private uint _displayDdcFreqHz = 30_000_000;
    private int _displayDdcAdcSource;
    // Public-listening guest receivers (Phase 3a). Guests occupy the physical
    // DDCs directly after the operator's contiguous run, in slot order, and the
    // hidden display DDC moves up behind them. Orion/Saturn/G2 family only
    // (RxBaseDdc == 2), so DDC0/1 and every PureSignal byte stay untouched: the
    // guest bits are OR'd in after the RX composers have finished. The array is
    // an immutable snapshot (sorted by slot, frequency already corrected),
    // replaced under _guestDdcLock and read lock-free by the compose paths and
    // the RX thread. Operator receivers always win: the placement is clamped
    // against the live operator run at compose time.
    public const int FirstGuestReceiverIndex = -2;
    internal static readonly TimeSpan GuestRetuneMinInterval = TimeSpan.FromMilliseconds(200);
    private readonly object _guestDdcLock = new();
    private GuestDdcWire[] _guestDdcs = [];
    private ITimer? _guestRetuneTimer;
    private bool _guestRetunePending;
    private bool _guestRetuneSent;
    private long _guestRetuneLastSendTimestamp;
    // Clock for the guest NCO-retune coalescer; replaced only by tests.
    internal TimeProvider GuestRetuneTimeProvider { get; set; } = TimeProvider.System;
    // Guest-set structural changes (a guest added or removed): for
    // GuestStraySettleTime afterwards, IQ from a DDC port above the operator's
    // run that is neither a current guest nor the current display DDC is
    // dropped instead of taking the legacy "unknown port → RX1" route.
    internal static readonly TimeSpan GuestStraySettleTime = TimeSpan.FromMilliseconds(250);
    private long _guestStructuralChangeTimestamp;
    private int _guestStructuralChangeSeen;
    private long _strayGuestIqDropped;
    // Per-source-port IQ packet rate (packets in the last completed ~1 s
    // window) for all supported DDC ports (1035..1044)
    // → index 0..7 → DDC 0..7. Written by the single RX thread on each window
    // roll; read by the diagnostics thread under _rxPortRateLock. Surfaces
    // per-DDC RX streaming health (e.g. a receiver whose DDC the radio isn't
    // actually sending) — the ground truth for full multi-DDC operation.
    private readonly object _rxPortRateLock = new();
    private readonly long[] _rxPortRateSnapshot = new long[MaxRxDdc];
    private long _rxPortRateWindowMs;
    // Frequency-correction factor (issue #325) — dimensionless multiplier
    // near 1.0 applied to the incoming dial Hz before _rxFreqHz is updated,
    // matching piHPSDR / Thetis. Stored as int64 bits for atomic
    // Interlocked.Exchange access from arbitrary threads. 1.0 = factory
    // default (no correction).
    private long _freqCorrectionBits = BitConverter.DoubleToInt64Bits(1.0);
    private byte _numAdc = 2;
    // Connected board kind, plumbed from RadioService's ConnectedBoardKind via
    // DspPipelineService at connect time. Used by HandleDdcPacket for the
    // Hermes-on-P2 48 kHz amplitude correction (Brick2 firmware delivers IQ
    // ~29 dB hotter at 48 kHz than at higher rates — deskhpsdr
    // src/new_protocol.c:2516-2530). Unknown == no correction applied.
    private HpsdrBoardKind _boardKind = HpsdrBoardKind.Unknown;
    // 0x0A wire-byte alias variant. Default G2 matches the pre-#218 Zeus
    // assumption for every Saturn-class board; flipped to AnvelinaPro3 by
    // DspPipelineService (issue #407) when the operator (or discovery)
    // identifies the radio as Anvelina-PRO3, which unlocks the byte-1397
    // DX OC write in SendCmdHighPriority. Read-only outside the variant
    // setter.
    private OrionMkIIVariant _variant = OrionMkIIVariant.G2;
    // Mercury preamp defaults OFF — on a G2 the ADC has enough dynamic range
    // that the preamp is a crutch, not a default. Operator enables it when
    // needed via the UI. Attenuator 0 dB so the front-end isn't knocked down.
    private bool _preampOn;
    private byte _rxStepAttnDb;
    // DLE_outputs byte (`High_Priority_CC.v:195` on Orion_MkII, byte 1400).
    // OrionMkII DLE gateware routes it to physical control lines
    // (`Orion.v:2119,2122,2125`):
    //   bit 0 = XVTR_enable        (0=disabled, 1=enabled)
    //   bit 1 = IO1                (0=enabled,  1=muted)  — inverted polarity
    //   bit 2 = AUTO_TUNE          (0=disabled, 1=enabled)
    // Defaults 0. Bit 0 is set only by explicit SetXvtrEnabled state and is
    // deliberately independent of the RX-aux selector: a transverter can use
    // EXT1/EXT2/base receive routing while still requiring the TX T/R output.
    // The setter inherits the relay matrix's keyed-state deferral. Saturn/G2
    // p2_app also decodes bit 0 as its XVTR GPIO / PA inhibit; the caller owns
    // the active-transverter policy rather than the RX aux selection. Angelia latches
    // the byte into an unconnected port; Hermes, ANAN-10/100, ANAN-10E/100B,
    // ANAN-200D, Metis, and G2E do not decode it. Bits 1/2 are composed
    // independently by SetIo1Muted / SetAutoTuneEnabled. Issue #414.
    private byte _dleOutputs;
    // Guards every read-modify-write of _dleOutputs: bits 1/2 are set from
    // the API/UI path while bit 0 is recomposed on the antenna/PA snapshot
    // path — different threads, so an unlocked RMW could drop a bit (e.g.
    // lose IO1 mute while the XVTR relay recomposes). The wire writer only
    // does a single byte read, which is atomic and needs no lock.
    private readonly object _dleOutputsLock = new();
    // Second ADC step attenuator (0..31 dB) for ADC1 — bytes the upstream
    // HDL decodes at `High_Priority_CC.v:186-189` as `Attenuator1`. Used
    // by operators running dual-RX on dual-ADC boards (Orion_MkII, G2,
    // Saturn) where RX0/RX1 sit on separate ADCs and need independent
    // gain. Default 0 dB matches the radio's power-on state; no UI surface
    // yet, but the wire byte is in place. Issue #415.
    private byte _rx1StepAttnDb;
    // ANAN-G2/Saturn ADC dither and digital-output randomizer. These land in
    // CmdRx bytes 5 and 6 respectively; Thetis toggles ADC0..2 together from
    // the G2 options block. Defaults remain off until RadioService gates and
    // replays the persisted G2 options for a verified G2-class board.
    private bool _adcDitherEnabled;
    private bool _adcRandomEnabled;
    // TX step attenuator (0..31 dB) — Thetis network.c:1238-1242 writes the
    // same value to bytes 57/58/59 of CmdTx (one per ADC tap). The PS
    // auto-attenuate loop adjusts this when info[4] feedback level lands
    // outside the 128..181 ideal window so calcc has a chance to converge.
    // Default 0 matches the radio's power-on state and pihpsdr's untouched
    // baseline.
    private byte _txStepAttnDb;
    // Operator's TX step-att value captured at the instant the single-ADC PS
    // time-mux byte-59 protective seed (SeedsTxAdcProtection) overrode it, so the
    // value is restored verbatim on PS disarm. null = no seed is currently
    // active (the only state on every board except the 10E with its interlock
    // lifted). See SetPsFeedbackEnabled / PsTxAdcProtectFloorDb.
    private byte? _txAttnBeforePsSeed;
    // True once ANY caller has explicitly written the TX step attenuation via
    // SetTxAttenuationDb — operator control, the auto-attenuate dance, or the
    // connect-time restore of a persisted per-board value. The single-ADC
    // PS-arm protective seed only fires while this is false: a
    // deliberate value is never overridden (Thetis / piHPSDR parity — the
    // stored per-band attenuation is sticky and 31 dB is only the
    // virgin-store default). See SetPsFeedbackEnabled.
    private bool _txAttnExplicitlySet;
    // PA settings — pushed from RadioService when PaSettingsStore changes or
    // the VFO crosses a band edge. _paEnabled is the global toggle that lands
    // in CmdGeneral[58]; _driveByte is the pre-calibrated drive level for
    // CmdHighPriority[345]; _ocMasksPacked drives CmdHighPriority[1401].
    //
    // The low 7 bits of each packed mask are user OC pin states. OcTune
    // (issue #1325) is a per-band additive mask ORed on top of OcTx while
    // _tuneActive is set (wire = OcTx | OcTune during TUN).
    // Distinct from the removed piHPSDR-style global "OCtune" override (#124):
    // that override REPLACED the per-band OcTx byte and could hand an external
    // amp a confused band-select state during a steady tune carrier. The
    // additive shape here can only ADD bits — never replace the band-select
    // bits already in OcTx — so filter selection stays intact under TUN.
    private bool _paEnabled = true;
    private byte _driveByte;
    // Packed OC masks: bits 0..6 TX, 8..14 RX, 16..22 TUN additive. Written as
    // one int so CmdHighPriority never observes a new-band OcTx with old-band
    // OcTune.
    private int _ocMasksPacked;
    // Anvelina-PRO3 DX OC extension (issue #407, EU2AV
    // Open_Collector_Anvelina_DX spec). 4-bit masks (bits 0..3 -> DX OUT
    // 7..10). Wire-encoded into CmdHighPriority[1397] bits [4:1] only when
    // _boardKind == OrionMkII && _variant == AnvelinaPro3 — every other
    // board sees byte 1397 stay at 0, which is what the EU2AV spec calls
    // out as the reserved-bit safe default for non-Anvelina firmware.
    private byte _ocDxTxMask;
    private byte _ocDxRxMask;
    // TX/RX antenna relay selection (external-ports plan — antenna slice, #804).
    // 1-based wire selector (1=ANT1, 2=ANT2, 3=ANT3) — same convention as
    // EncodeTxAntennaBits, so this assembly needs no reference to the
    // HpsdrAntenna enum (which lives in Zeus.Protocol1; P2 references only
    // Zeus.Contracts). _txAntenna feeds alex0[26:24]; _rxAntenna is the
    // state-multiplexed RX-side antenna (carried on alex0 during RX). These are
    // the *applied* values — the wire reads them. While keyed, an operator
    // setter stashes into _pending* and is flushed on the next unkey edge so the
    // Alex relay matrix is never hot-switched under power. The [26:24] emission
    // is additionally gated on _hasTxAntennaRelays so non-relay boards never
    // advertise ANT2/3. -1 = nothing pending.
    private int _txAntenna = 1;
    private int _rxAntenna = 1;
    private int _pendingTxAntenna = -1;
    private int _pendingHasTxAntennaRelays = -1;
    private int _pendingMkiiBpfRxSelect = -1;
    private int _pendingRxAntenna = -1;
    private bool _hasTxAntennaRelays;
    // RX auxiliary input select (external-ports plan — antenna slice, #804).
    // 0 = base ANT relay (no aux), 1=EXT1, 2=EXT2, 3=XVTR, 4=BYPASS(K36). When
    // non-zero the alex0 aux bits replace the base RX path. Defaults 0 →
    // byte-identical to today. The K36/BYPASS pick can NEVER override PS feedback
    // routing — PS arbitration runs AFTER the operator aux in
    // SendCmdHighPriority (the PS-K36 firewall). Deferred while keyed alongside
    // the antennas. -1 = nothing pending.
    private int _rxAuxInput;
    private int _pendingRxAuxInput = -1;
    private bool _xvtrEnabled;
    // -1=no pending change, 0=disable, 1=enable. Kept integral so the pending
    // state can be read and cleared atomically on the unkey edge.
    private int _pendingXvtrEnabled = -1;
    // Whether the connected board's Alex/BPF board uses the ANAN-7000/Saturn
    // master RX-select gating (bit 14 must accompany any aux selection). Set
    // alongside the relay-population gate. MkII-BPF boards (0x0A / G2E) use it;
    // classic-Alex boards do not.
    private bool _mkiiBpfRxSelect;
    // Operator-editable RF filter matrix (Thetis-style Ant/Filters parity).
    // Null or CustomMatrixEnabled=false preserves the built-in Alex BPF/LPF
    // tables byte-for-byte. Like antenna relays, changes are deferred while
    // keyed so an edited range cannot hot-switch the filter board under power.
    private RfFilterRuntimeSettings? _rfFilters;
    private RfFilterRuntimeSettings? _pendingRfFilters;
    private HpsdrBoardKind? _rfFilterBoardKind;
    private HpsdrBoardKind? _pendingRfFilterBoardKind;
    private int _pendingOrionMkIIVariant = -1;
    private bool _hasPendingRfFilters;

    // TX audio front-end (external-audio-jacks re-port). Wire-encoded into the
    // TxSpecific (CmdTx, port 1026) packet byte 50 (mic_control flags) + byte
    // 51 (line_in_gain) — Thetis network.c:1234,1236. Both default 0, which is
    // byte-identical to today's all-zero CmdTx tail. The byte-50 / byte-51
    // values are resolved as pure functions of the selected TxAudioSource
    // upstream (RadioService / ExternalPortEncoder); this client just latches
    // them and re-pushes CmdTx via SetAudioFrontEndBytes.
    private byte _micControl;
    private byte _lineInGain;

    // Internal (FPGA) CW keyer config — issue #1032. Wire-encoded into the
    // TxSpecific (CmdTx, port 1026) packet bytes 5-13/17. These are the
    // operator-driven values (CW-mode active, keyer mode, speed, sidetone,
    // break-in, hang, weight, paddle direction, spacing, and RF delay).
    // Ramp remains pinned below. Latched by SetCwKeyerConfig and re-pushed on the next
    // CmdTx, exactly like the audio front-end bytes. All-default (Inactive)
    // leaves byte 5 = 0, so a non-CW transmit is byte-identical to today.
    private bool _cwActive;
    private CwKeyerMode _cwMode;
    private int _cwSpeedWpm;
    private int _cwSidetoneHz;
    private byte _cwSidetoneLevel;
    private bool _cwBreakIn = true; // Pre-change pin; TxSpecific byte 5 bit 7.
    private int _cwHangMs = 300; // Pre-change pin; TxSpecific bytes 11-12.
    private int _cwWeight = 50; // Pre-change pin; TxSpecific byte 10.
    private bool _cwPaddleReverse; // Pre-change pin false; TxSpecific byte 5 bit 2.
    private bool _cwStrictSpacing;
    private int _cwRfDelayMs = -1;

    // TxSpecific byte-5 CW mode_control bit layout — pihpsdr new_protocol.c
    // new_protocol_tx_specific (transmit_specific_buffer[5]) and OpenHPSDR
    // Ethernet Protocol v4.4 "Transmitter Specific" packet (pp.29-30). Public
    // so the wire-format golden tests can assert the canonical bit positions.
    public const byte CwModeCwSelected   = 0x02; // bit1 — internal keyer / CW selected
    public const byte CwModeReverse      = 0x04; // bit2 — swap dit/dah paddles
    public const byte CwModeIambic       = 0x08; // bit3 — iambic (Mode A)
    public const byte CwModeModeB        = 0x20; // bit5 — Mode B (set with Iambic)
    public const byte CwModeSidetone     = 0x10; // bit4 — radio sidetone enable
    public const byte CwModeStrictSpacing = 0x40; // bit6 — strict char spacing
    public const byte CwModeBreakIn      = 0x80; // bit7 — break-in (radio handles TX/RX)

    // Gateware keyer parameters that remain fixed and are sent on every CW
    // transmit.
    //   RfDelayMs: PTT-to-RF (key-down) delay; gateware-clamped to 900/WPM
    //             (pihpsdr "FPGA iambic keyer bug" workaround, byte 13).
    //   RampMs  : CW envelope rise/fall; Thetis forces 9 (setup.cs:29327).
    private const int  CwKeyerRfDelayMs = 8;
    private const byte CwKeyerRampMs    = 9;

    // TxSpecific byte-50 mic_control bit layout (Thetis network.c:1226-1233).
    // Public so the wire-format golden tests can assert against the canonical
    // bit positions. The byte itself is resolved upstream from the selected
    // TxAudioSource (ExternalPortAudio in Station.Engine.Hosting).
    public const byte MicControlLineIn   = 0x01; // bit0 — line-in select
    public const byte MicControlMicBoost = 0x02; // bit1 — mic 20 dB boost
    public const byte MicControlMicBias  = 0x10; // bit4 — Orion mic bias enable
    public const byte MicControlXlr      = 0x20; // bit5 — balanced/XLR input

    private volatile bool _moxOn;
    private volatile bool _tuneActive;

    private static int PackOcMasks(byte txMask, byte rxMask, byte tuneMask) =>
        (txMask & 0x7F)
        | ((rxMask & 0x7F) << 8)
        | ((tuneMask & 0x7F) << 16);

    private static void UnpackOcMasks(int packed, out byte txMask, out byte rxMask, out byte tuneMask)
    {
        txMask = (byte)(packed & 0x7F);
        rxMask = (byte)((packed >> 8) & 0x7F);
        tuneMask = (byte)((packed >> 16) & 0x7F);
    }

    internal static byte ComposeOcMaskByte1401(
        bool moxOn,
        bool tuneActive,
        byte txMask,
        byte rxMask,
        byte tuneMask)
    {
        txMask = (byte)(txMask & 0x7F);
        rxMask = (byte)(rxMask & 0x7F);
        tuneMask = (byte)(tuneMask & 0x7F);
        byte ocBits = tuneActive
            ? (byte)(txMask | tuneMask)
            : moxOn
                ? txMask
                : rxMask;
        return (byte)((ocBits & 0x7F) << 1);
    }

    private long _totalFrames;
    private long _droppedFrames;
    private uint _lastRxDiagSeq;
    private bool _haveFirstRxDiagSeq;
    private int _lastRxDiagDdc = -1;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    // Per-stream sequence counters. The G2 firmware tracks seq per destination
    // port; sharing one counter across CmdGeneral/CmdRx/CmdTx/CmdHighPriority
    // makes the first HighPriority packet land at seq=2+, which the radio
    // treats as "stream started mid-flight" and silently drops — leaving the
    // DDC locked to whatever the previous client's last tune was.
    private uint _seqCmdGeneral;
    private uint _seqCmdRx;
    private uint _seqCmdTx;
    private uint _seqCmdHp;
    private readonly object _cmdHighPrioritySendLock = new();
    private int _cmdHighPriorityStopping;
    private bool _transitionGroundBpf2;
    private bool _transitionTxBpf1;
    private bool _transitionTxLpf;
    private bool? _txBpfPsLatch;
    private uint _seqCmdTxIq;
    private readonly CmdHighPriorityTxLogGate _cmdHpTxLogGate = new();

    // TX-DUC IQ accumulator. WDSP TXA emits 1024/2048-sample blocks; the P2
    // wire format wants 240 complex samples per 1444-byte packet on port 1029.
    // We buffer into this 240-pair scratch and enqueue whenever it fills.
    private const int TxIqSamplesPerPacket = 240;
    // DAC rate = 192 kHz. 240 samples = 1.25 ms of audio per packet. A steady
    // 1 packet / 1.25 ms stream keeps the radio's TX FIFO level instead of
    // bursting (which shows up on the air as a pulsed / AM-modulated carrier
    // with multi-tone-looking sidebands).
    private const double TxDacSampleRate = 192_000.0;
    // Mirrors pihpsdr new_protocol.c:1972 — target FIFO fill of ~1250 samples
    // (6.5 ms of audio buffered in the radio). Past that we pace; below it
    // we send as fast as packets are ready so the radio never underruns.
    private const double TxFifoTargetSamples = 1250.0;
    // Keep live TX realtime if the producer briefly overruns the paced DUC
    // sender. Retain the existing 40 ms burst budget plus the 20 ms startup
    // reserve; restoring the old cap after priming could discard its first
    // speech samples when the next complete WDSP burst arrives.
    private const int TxIqVoiceMaxQueuedPackets = 48;
    // TX_CHRONO backlog gating keeps the steady-state queue near one chunk.
    // This 320 ms ceiling only needs to absorb large client chunks without
    // dropping: an 8192-sample chunk at 48 kHz needs ~137 packets.
    private const int TxIqTimingExactMaxQueuedPackets = 256;
    private volatile bool _txIqTimingExact;
    private bool _txIqTimingExactTailQueued; // Guarded by _txIqGate.

    public bool TxIqTimingExact
    {
        get => _txIqTimingExact;
        set
        {
            _txIqTimingExact = value;
            SignalTxIqQueue();
        }
    }

    private readonly float[] _txIqScratch = new float[TxIqSamplesPerPacket * 2];
    private int _txIqScratchCount;
    private long _txIqScratchRevision;
    private Func<long, bool>? _txIqSafetyGate;
    private readonly object _txIqGate = new();
    private readonly object _txIqSendGate = new();
    // Must remain a multi-reader channel: the sender consumes normally, while
    // producer-side stale-drop and reset/shutdown drains also legitimately
    // dequeue packets. SingleReader would make those concurrent TryRead calls
    // unsafe and could return the same pooled buffer more than once.
    private readonly Channel<RevisionedTxIqPacket> _txIqQueue = Channel.CreateUnbounded<RevisionedTxIqPacket>();
    private readonly TxIqPacketPool _txIqPacketPool = new(BufLen);
    private Task? _txIqSenderTask;
    private readonly TxIqStartupBuffer _txIqStartupBuffer = new();
    private readonly TxIqSilenceRuns _txIqSilenceRuns = new();
    private long _txIqStartupDrainEpoch = -1;
    private long _txIqInputComplexSamples;
    private long _txIqPacketsQueued;
    private long _txIqPacketsSent;
    private long _txIqQueuedPackets;
    private long _txIqPacketsInFlight;
    private long _txIqQueueWriteFailures;
    private long _txIqSendFailures;
    private long _txIqNotWritable;
    private long _txIqSocketErrors;
    private long _txIqSocketMaxTicks;
    // Modeled radio TX FIFO ran dry mid-stream (the TX latency governor backs
    // off on these).
    private long _txIqUnderruns;
    private long _txIqSafetyRejected;
    private long _txIqStaleQueueDrops;
    private long _txIqTimingEpoch;
    // Owned by the TX sender. Successful packets must not reset this cadence:
    // an intermittently failing NIC can otherwise log at the packet rate.
    private bool _txIqSendWarningLogged;
    private long _txIqLastSendWarningTimestamp;
    private long _txIqPendingSendWarnings;
    private long _txIqSuppressedSendWarnings;
    private long _txIqResetDrainedPackets;
    private int _txIqLastPacketsPerSecond;
    private long _txIqLastFifoModelSamples;
    private long _txIqLastRateUtcTicks;
    private long _txIqPacingDegradedLastWarnTicks;
    private volatile bool _txIqPacingHighResolution;

    // ---- PureSignal feedback (DDC0 + DDC1 paired on UDP 1035) ----
    // PS feedback decoder: when armed, packets on port 1035 carry interleaved
    // (DDC0=PS_RX_FEEDBACK=post-PA coupler IQ, DDC1=PS_TX_FEEDBACK=TX-DAC
    // loopback IQ) sample pairs (pihpsdr new_protocol.c:1615-1616, 2463-2510;
    // transmitter.c:2015-2030, 2066). DDC0 feeds pscc's "rx" arg; DDC1 feeds
    // pscc's "tx" arg. The accumulator collects 1024 complex pairs across
    // packets before emitting a frame. When PS is disarmed the radio reverts
    // to single-DDC packets and the standard RX demuxer takes over.
    // Volatile because RxLoop reads it across threads.
    private volatile bool _psFeedbackEnabled;
    // PS feedback source — false=Internal coupler (default), true=External
    // (Bypass). When externally bypassing, alex0 gains ALEX_RX_ANTENNA_BYPASS
    // (bit 11) during xmit + PS armed. RxSpecific/TxSpecific are byte-
    // identical between sources — only this one alex0 bit differs.
    // Reference: pihpsdr new_protocol.c:1284-1296 alex0 bypass selection.
    private volatile bool _psFeedbackExternal;
    private const int PsFeedbackBlockSize = 1024;
    private readonly Channel<PsFeedbackFrame> _psFeedbackFrames = Channel.CreateUnbounded<PsFeedbackFrame>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly float[] _psTxI = new float[PsFeedbackBlockSize];
    private readonly float[] _psTxQ = new float[PsFeedbackBlockSize];
    private readonly float[] _psRxI = new float[PsFeedbackBlockSize];
    private readonly float[] _psRxQ = new float[PsFeedbackBlockSize];
    private int _psBlockFill;
    private ulong _psBlockStartSeq;
    private int _psBlockResetPending;

    // ---- Single-ADC time-mux PS wire instrumentation ----
    // Read-only ~1 Hz diagnostic of the single-ADC time-mux PS feedback burst,
    // gated on TimeMuxesPsFeedbackOnDdc0 so it is inert for dual-ADC and
    // non-time-mux boards. It logs the byte-59 attenuation actually on the wire,
    // the DDC0 feedback frame count on port 1035, and the peak coupler/reference
    // sample magnitudes from the de-interleaved pair. Pure logging: no wire
    // write, no socket I/O, no hot-path allocation. Touched only from the RX
    // thread inside HandlePsPairedPacket, so no synchronization is needed.
    private long _g2ePsDiagWindowStartMs;
    private long _g2ePsDiagFramesInWindow;
    private float _g2ePsDiagPeakCoupler;
    private float _g2ePsDiagPeakReference;

    private readonly TxIqDiagnosticPump<TxIqDiagnostic> _txIqDiagnostics;

    public Protocol2Client(ILogger<Protocol2Client> log)
    {
        _log = log;
        _txIqDiagnostics = new(WriteTxIqDiagnostic, dropped =>
            _log.LogWarning("p2.tx.diagnostics dropped={Dropped} capacity={Capacity}", dropped, TxIqDiagnosticPump<TxIqDiagnostic>.Capacity));
    }

    // Socketless command-wire capture for service-level unit tests. When set,
    // only high-priority packets are diverted; production never assigns it.
    internal void SetCmdHighPrioritySinkForTesting(Action<byte[]>? sink) =>
        _cmdHighPrioritySinkForTesting = sink;

    // Socketless capture of the four command destinations. Kept separate from
    // the older high-priority-only seam so existing service tests stay focused.
    internal void SetCommandSinkForTesting(Action<int, byte[]>? sink) =>
        _commandSinkForTesting = sink;

    // Socketless capture of radio-speaker audio. Production sends through the
    // same bound P2 socket as commands and TX IQ so Orion firmware sees one PC
    // source port for the entire session (issue #1457).
    internal void SetSpeakerAudioSinkForTesting(Action<int, byte[]>? sink) =>
        _speakerAudioSinkForTesting = sink;

    internal int SendSpeakerAudio(ReadOnlySpan<byte> packet)
    {
        const int speakerAudioPort = 1028;
        const int speakerPacketBytes = 260;

        if (packet.Length != speakerPacketBytes)
            throw new ArgumentException($"Speaker audio packets must be exactly {speakerPacketBytes} bytes.", nameof(packet));

        var socket = _sock;
        var speakerEndpoint = _speakerAudioEndpoint;
        var testSink = _speakerAudioSinkForTesting;
        if (testSink is null && (socket is null || speakerEndpoint is null)) return 0;

        // A command or TX-IQ packet can own the shared socket briefly when a
        // completed codec packet is due. Retry that same payload from the
        // dedicated speaker worker for a bounded window rather than creating
        // an audible hole in the stream. Persistent pressure still escapes to
        // the sink's existing packet-loss handling.
        long retryDeadline = 0;
        SpinWait retryWait = default;
        while (true)
        {
            try
            {
                if (testSink is not null)
                {
                    testSink(speakerAudioPort, packet.ToArray());
                    return packet.Length;
                }

                return SendDatagram(packet, speakerEndpoint!, requireImmediate: true);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is
                SocketError.WouldBlock or
                SocketError.NoBufferSpaceAvailable or
                SocketError.TimedOut)
            {
                long now = Stopwatch.GetTimestamp();
                if (retryDeadline == 0)
                    retryDeadline = now + SpeakerSendRetryTicks;
                else if (now >= retryDeadline)
                    throw;
                retryWait.SpinOnce(sleep1Threshold: -1);
            }
        }
    }

    internal int SendDatagram(
        ReadOnlySpan<byte> packet,
        IPEndPoint endpoint,
        bool requireImmediate = false)
    {
        bool gateTaken = false;
        bool txIq = requireImmediate && endpoint.Port == 1029;
        bool admissionRejected = false;
        long socketStarted = 0;
        try
        {
            // Speaker egress has a dedicated worker but remains serialized with
            // commands. TX IQ has only about 6.5 ms of modeled radio-FIFO
            // headroom, so it cannot wait behind this control-plane gate.
            if (!txIq && requireImmediate)
            {
                if (!Monitor.TryEnter(_udpSendGate))
                {
                    admissionRejected = true;
                    throw new SocketException((int)SocketError.WouldBlock);
                }
                gateTaken = true;
            }
            else if (!txIq)
            {
                Monitor.Enter(_udpSendGate, ref gateTaken);
            }
            var testSink = DatagramSinkForTesting;
            var socket = testSink is null
                ? _sock ?? throw new ObjectDisposedException(nameof(Protocol2Client))
                : null;
            // The RX loop deliberately uses a blocking ReceiveFrom. Do not make
            // the whole shared socket non-blocking just for speaker egress.
            // High-rate speaker/TX-IQ writers require immediate readiness;
            // sparse critical commands may wait up to the bounded SendTimeout.
            // The TX-IQ retry loop handles backpressure if a concurrent command
            // consumes socket capacity between this Poll and the write.
            if (txIq) socketStarted = Stopwatch.GetTimestamp();
            if (requireImmediate && !(DatagramReadyForTesting?.Invoke()
                ?? socket?.Poll(0, SelectMode.SelectWrite) ?? true))
            {
                if (txIq) Interlocked.Increment(ref _txIqNotWritable);
                admissionRejected = true;
                throw new SocketException((int)SocketError.WouldBlock);
            }

            return testSink is not null ? testSink(packet, endpoint, requireImmediate)
                : socket!.SendTo(packet, SocketFlags.None, endpoint);
        }
        catch (SocketException)
        {
            if (txIq && !admissionRejected) Interlocked.Increment(ref _txIqSocketErrors);
            throw;
        }
        finally
        {
            if (socketStarted != 0)
                TxIqSendTiming.RecordMaximum(ref _txIqSocketMaxTicks, Stopwatch.GetTimestamp() - socketStarted);
            if (gateTaken) Monitor.Exit(_udpSendGate);
        }
    }

    private bool CanSendCmdHighPriority =>
        _rxTask is not null
        || _cmdHighPrioritySinkForTesting is not null
        || _commandSinkForTesting is not null;

    public ChannelReader<IqFrame> IqFrames => _iqFrames.Reader;
    public long TotalFrames => Interlocked.Read(ref _totalFrames);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public Protocol2TxIqDiagnostics TxIqDiagnosticsSnapshot()
    {
        int scratchComplexSamples;
        uint nextSequence;
        lock (_txIqGate)
        {
            scratchComplexSamples = _txIqScratchCount / 2;
            nextSequence = _seqCmdTxIq;
        }

        long lastRateTicks = Interlocked.Read(ref _txIqLastRateUtcTicks);
        return new Protocol2TxIqDiagnostics(
            InputComplexSamples: Interlocked.Read(ref _txIqInputComplexSamples),
            PacketsQueued: Interlocked.Read(ref _txIqPacketsQueued),
            PacketsSent: Interlocked.Read(ref _txIqPacketsSent),
            QueuedPackets: Math.Max(0, Interlocked.Read(ref _txIqQueuedPackets)),
            QueueWriteFailures: Interlocked.Read(ref _txIqQueueWriteFailures),
            SendFailures: Interlocked.Read(ref _txIqSendFailures),
            ResetDrainedPackets: Interlocked.Read(ref _txIqResetDrainedPackets),
            ScratchComplexSamples: scratchComplexSamples,
            NextSequence: nextSequence,
            LastPacketsPerSecond: Volatile.Read(ref _txIqLastPacketsPerSecond),
            LastFifoModelSamples: Interlocked.Read(ref _txIqLastFifoModelSamples),
            LastRateTimestampUtc: lastRateTicks > 0
                ? new DateTimeOffset(lastRateTicks, TimeSpan.Zero)
                : null,
            SenderRunning: _txIqSenderTask is { IsCompleted: false });
    }

    // ---- Synchronous RX sink (iter5: collapse pumps onto RxLoop thread) -----
    // Optional sink attached via AttachRxSink. When non-null, RxLoop calls
    // sink.OnIqFrame / sink.OnPsFeedbackFrame DIRECTLY instead of writing to
    // the channels — this eliminates the Channel<T> -> WaitToReadAsync ->
    // ThreadPool wake-up amplification we measured in iter4. The channel-write
    // fallback remains when no sink is attached, so tests and in-process
    // probes continue to work.
    //
    // Mirrors the P1 surface; the IqFrame / PsFeedbackFrame types are
    // per-protocol because the protocol projects do not reference each other.
    private IRxPacketSink? _rxSink;

    // ---- Radio-mic stream (UDP 1026) — external-audio-jacks re-port --------
    // The radio digitises its analog jack (mic / line-in / balanced-XLR) and
    // ships it on source port 1026. We DROP it by default (the RX loop just
    // skips it) — there is ZERO added RX cost unless a radio audio source is
    // armed and a handler is attached via AttachRadioMicHandler. The handler is
    // called SYNCHRONOUSLY on the RX loop thread with a span over the receive
    // buffer; it must copy/consume before returning (RadioMicReceiver does, by
    // re-blocking into its own accumulator). volatile so the attach/detach on a
    // source switch is a full fence against the RX thread.
    private volatile RadioMicPacketHandler? _radioMicHandler;

    /// <summary>
    /// Radio-clock credits from valid 48 kHz mic packets, independent of the
    /// selected microphone. Subscribers must only enqueue credits, never run DSP
    /// or block this receive thread. Arguments are packet sequence and samples.
    /// </summary>
    public event Action<uint, int>? RadioMicSamplesReceived;

    internal void DispatchRadioMicPacket(ReadOnlySpan<byte> packet)
    {
        // Protocol 2 mic datagrams contain a sequence and 64 signed samples.
        if (packet.Length != 132) return;
        var clock = RadioMicSamplesReceived;
        if (clock is not null)
        {
            try { clock(BinaryPrimitives.ReadUInt32BigEndian(packet), 64); }
            catch (Exception ex) { _log.LogWarning(ex, "p2.mic.clock_handler threw"); }
        }
        var mic = _radioMicHandler;
        if (mic is not null)
        {
            try { mic(packet); }
            catch (Exception ex) { _log.LogWarning(ex, "p2.mic.handler threw"); }
        }
    }

    // ---- Wideband ADC snapshot stream (UDP 1027) --------------------------
    // Disabled by default. When enabled, the radio sends bounded raw ADC
    // snapshots for a full-band display; we assemble a configured group and
    // hand it off synchronously. The handler must copy before returning.
    private volatile WidebandFrameHandler? _widebandFrameHandler;
    private volatile bool _widebandDisplayEnabled;
    private readonly short[] _widebandFrameSamples = new short[WidebandMaxFrameSamples];
    private int _widebandPacketIndex;
    private uint _widebandExpectedSeq;
    private bool _widebandCollecting;

    /// <summary>
    /// Synchronous handler for one decoded UDP-1026 radio-mic packet. Invoked on
    /// the RX loop thread with a span over the live receive buffer — copy before
    /// returning. The packet is the raw 132-byte 1026 payload (4-byte BE seq +
    /// 64 × int16 BE @ 48 kHz); decoding/re-blocking is the handler's job.
    /// </summary>
    public delegate void RadioMicPacketHandler(ReadOnlySpan<byte> packet);

    /// <summary>
    /// Synchronous handler for one assembled Protocol-2 wideband ADC snapshot.
    /// Invoked on the RX loop thread with a span over the client's reusable
    /// buffer — copy before returning.
    /// </summary>
    public delegate void WidebandFrameHandler(int adcIndex, ReadOnlySpan<short> samples, int sampleRateHz);

    /// <summary>
    /// Attach the radio-mic (UDP 1026) handler. Until this is set the 1026
    /// stream is dropped with one cheap srcPort comparison — Host-default has no
    /// added cost. Pass <see cref="DetachRadioMicHandler"/> on a switch back to
    /// Host.
    /// </summary>
    public void AttachRadioMicHandler(RadioMicPacketHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _radioMicHandler = handler;
    }

    /// <summary>Detach the radio-mic handler, reverting to drop-on-RX.</summary>
    public void DetachRadioMicHandler() => _radioMicHandler = null;

    public void AttachWidebandFrameHandler(WidebandFrameHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _widebandFrameHandler = handler;
    }

    public void DetachWidebandFrameHandler()
    {
        _widebandFrameHandler = null;
        ResetWidebandAssembler();
    }

    public void SetWidebandDisplayEnabled(bool enabled)
    {
        if (_widebandDisplayEnabled == enabled) return;
        _widebandDisplayEnabled = enabled;
        ResetWidebandAssembler();
        if (_rxTask is not null) SendCmdGeneral();
    }

    private void ResetWidebandAssembler()
    {
        _widebandPacketIndex = 0;
        _widebandExpectedSeq = 0;
        _widebandCollecting = false;
    }

    /// <summary>
    /// Attach a synchronous RX sink. While non-null, the RX loop calls the
    /// sink directly INSTEAD of writing to <see cref="IqFrames"/> /
    /// <see cref="PsFeedbackFrames"/>. See <see cref="IRxPacketSink"/> for
    /// the threading contract.
    /// </summary>
    public void AttachRxSink(IRxPacketSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Interlocked.Exchange(ref _rxSink, sink);
    }

    /// <summary>Detach the current RX sink, reverting to the channel-write path.</summary>
    public void DetachRxSink() => Interlocked.Exchange(ref _rxSink, null);

    /// <summary>
    /// Raised from the RX loop for received hi-priority status packets (UDP
    /// 1025, 60 B). When the radio floods them faster than the loop drains the
    /// socket (Saturn sends one per ADC overflow detection), back-to-back
    /// packets are coalesced first — see <see cref="HiPriStatusCoalescer"/>:
    /// newest values win, overload bits are OR'd, and every PTT / dot / dash
    /// / PLL edge is still raised in order. Carries the FWD/REF/exciter ADC
    /// readings that drive the operator's TX power meter, plus the PTT-in
    /// and PLL-lock status bits. Mirrors P1's
    /// <c>IProtocol1Client.TelemetryReceived</c> surface.
    /// Fire-and-forget — handlers run synchronously on the RX thread and must
    /// not block. Issue #174 (G2 / P2 TX power meter shows zero).
    /// </summary>
    public event Action<P2TelemetryReading>? TelemetryReceived;

    /// <summary>
    /// Raised once when the live UDP session can no longer deliver receiver IQ.
    /// Hosting code must tear the client down off the RX/keepalive thread.
    /// </summary>
    public event Action? Disconnected;

    /// <summary>
    /// Raised with the raw Protocol-2 hi-priority status payload, excluding
    /// the 4-byte sequence prefix, raised alongside (and coalesced exactly like)
    /// <see cref="TelemetryReceived"/>. The byte array is copied from the RX
    /// loop's reusable buffer so diagnostic consumers can build maps safely.
    /// </summary>
    public event Action<byte[]>? HiPriorityStatusPayloadReceived;

    /// <summary>
    /// Monotonic count of hi-priority status (UDP 1025) packets parsed since
    /// Start. Diagnostic — lets the operator confirm the radio is actually
    /// publishing PA telemetry, separately from whether the watts math
    /// looks right. Read by the 1 Hz log line in
    /// <see cref="RxLoop"/>.
    /// </summary>
    public long HiPriPacketCount => Interlocked.Read(ref _hiPriPackets);
    private long _hiPriPackets;

    public async Task ConnectAsync(IPEndPoint radioEndpoint, CancellationToken ct)
    {
        if (_sock is not null)
            throw new InvalidOperationException("Already connected.");

        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        LocalAddressSelection bindSelection;
        IPAddress localBind;
        int reachabilityProbed;
        // Matched port convention — PC binds 1025, radio sends back with source
        // ports 1025/1026/1027/1035.. which we demux by fromaddr.
        //
        // Fall back to an ephemeral local port if 1025 is already taken. This
        // happens when Zeus runs on the SAME host as the radio's network app —
        // e.g. a Saturn/ANAN-G2 all-in-one where the on-board p2app already
        // owns UDP 1025 — and the hard-coded bind would otherwise fail the
        // whole P2 connect with EADDRINUSE (issue: 500 on /api/connect/p2,
        // co-located radio). Every openHPSDR P2 radio streams its data back to
        // the client's *source* port (p2app sets reply_addr.sin_port =
        // sender's port and never overrides it per stream), so any local port
        // works — we don't need 1025 to receive, only to send from. Separate-
        // host setups keep 1025 and behave exactly as before.
        int localPort = 1025;
        try
        {
            DisableUdpConnReset(sock);
            // Hermes gateware latches the stream destination IP/MAC/port from our
            // packet source while run=0 (docs/references/firmware/hermes/P2-gateware/
            // Hermes_Protocol_2_v10.7/Ethernet/network.v). Source-address and egress-
            // interface agreement is therefore load-bearing for returned DDC IQ.
            (bindSelection, reachabilityProbed) = await SelectLocalAddressForRemoteAsync(
                radioEndpoint.Address,
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            localBind = bindSelection.Address ?? IPAddress.Any;
            try
            {
                sock.Bind(new IPEndPoint(localBind, 1025));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                sock.Bind(new IPEndPoint(localBind, 0));
                localPort = ((IPEndPoint)sock.LocalEndPoint!).Port;
                _log.LogInformation(
                    "p2.connect local UDP 1025 in use (co-located radio app?) — bound ephemeral port {Port}",
                    localPort);
            }
        }
        catch
        {
            sock.Dispose();
            throw;
        }
        // 4 MiB RX socket buffer. At 1536 kHz a single DDC pushes ~9.3 MB/s, and
        // with several DDCs streaming concurrently the kernel buffer must absorb
        // scheduling jitter without dropping datagrams. 4 MiB ≈ 110 ms of one
        // full-rate DDC (the OS may clamp to rmem_max on Linux — a hint, not a
        // guarantee). See ComputeInQueueCapacity for the matching DSP-side cushion.
        try { sock.ReceiveBufferSize = 4 << 20; }
        catch (SocketException) { sock.ReceiveBufferSize = 1 << 20; }
        // RX deliberately remains blocking on its dedicated thread, but no
        // synchronous UDP writer may pin a command/TX-IQ/speaker thread during
        // NIC loss or kernel-buffer pressure. Poll(write) normally turns a full
        // buffer into WouldBlock before SendTo; this timeout is the bounded
        // cross-platform guard for a readiness race after Poll.
        sock.SendTimeout = SharedSendTimeoutMs;
        if (Interlocked.CompareExchange(ref _sock, sock, null) is not null)
        {
            sock.Dispose();
            throw new InvalidOperationException("Already connected.");
        }
        _radioEndpoint = new IPEndPoint(radioEndpoint.Address, 1024);
        _speakerAudioEndpoint = new IPEndPoint(radioEndpoint.Address, 1028);
        _boundNicDisplay = bindSelection.NicDisplay;
        _rejectedBindNicDisplays = FormatNicDisplays(bindSelection.RejectedNicDisplays);
        _log.LogInformation(
            "p2.connect radio={Radio} localBind={Local} localPort={Port} subnetCandidates={CandidateCount} " +
            "reachabilityProbed={ReachabilityProbed} reachabilityRouteDisagree={ReachabilityRouteDisagree} " +
            "boundNic={BoundNic} rejectedNics={RejectedNics} selectionRule={SelectionRule} routeMatches={RouteMatches}",
            radioEndpoint.Address,
            localBind.Equals(IPAddress.Any) ? "ANY (no subnet match)" : localBind.ToString(),
            localPort,
            bindSelection.SubnetMatchCount,
            reachabilityProbed,
            bindSelection.ReachabilityDisagreesWithRoute,
            _boundNicDisplay,
            _rejectedBindNicDisplays,
            bindSelection.RuleName,
            bindSelection.MatchesRouteProbe);
        if (NetworkAddressSelection.IsLinkLocal(radioEndpoint.Address))
        {
            _log.LogWarning(
                "net.linklocal radio={Radio} - self-assigned address detected (direct-connect or DHCP-less segment); " +
                "connection is functional but this topology is drop-prone; a switch with a DHCP router is recommended",
                radioEndpoint.Address);
        }
    }

    public Task StartAsync(int sampleRateKhz, CancellationToken ct)
    {
        if (_sock is null || _radioEndpoint is null)
            throw new InvalidOperationException("Call ConnectAsync first.");
        if (_rxTask is not null)
            throw new InvalidOperationException("Already started.");

        _sampleRateKhz = sampleRateKhz;
        Volatile.Write(ref _cmdHighPriorityStopping, 0);
        Interlocked.Exchange(ref _disconnectSignaled, 0);
        Interlocked.Exchange(ref _streamYielded, 0);

        // macOS-only: pre-prime the kernel ARP table for the radio's IP
        // before we fire off any real packets. The Brick2 firmware answers
        // ARP requests incorrectly (DL1BZ in Zeus issue #171: deskhpsdr hit
        // the same problem and shipped this workaround at
        // src/new_protocol.c:453-474). Without an entry the first SendTo
        // races the ARP resolution and the radio's streams never start.
        // Linux/Windows hosts haven't shown the same symptom; gate strictly
        // on macOS so we don't introduce side-effects on platforms where the
        // OS handles ARP correctly out of the box.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            PrimeMacOSUdpRoute(_radioEndpoint!.Address, _log);
        }

        long preclearTicks = SendStartCommandSequence(ct, settleDelayMs: 50);
        long streamStartTicks = _stopwatch.ElapsedTicks;
        _log.LogInformation("p2.start rate={Rate}kHz freq={Freq}Hz", _sampleRateKhz, _rxFreqHz);

        // The request token gates startup calls above, not the live session.
        // Linking to HttpContext.RequestAborted lets a browser navigation stop
        // every radio loop after the API has already returned Connected.
        _rxCts = new CancellationTokenSource();
        // LongRunning → dedicated thread (not a pooled worker). The RX loop and
        // the TX-IQ sender both run for the whole session and promote their own
        // thread to the platform pro-audio class (RealtimeThreadPriority). The
        // promotion is per-thread, so they must own a thread that won't be
        // recycled into the pool with elevated priority still attached. This is
        // the desktop-mode fix (#559): under Photino the WebView render shares
        // the process and at default priority preempts the TX feed in bursts —
        // average pkts/s looks fine but the sub-block jitter starves the radio
        // TX FIFO → dirty two-tone. Clean in web (separate processes) without it.
        _rxTask = Task.Factory.StartNew(
            () => RxLoop(_rxCts.Token, streamStartTicks, preclearTicks),
            _rxCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _keepaliveTask = Task.Run(() => KeepaliveLoop(_rxCts.Token));
        // Paced TX IQ sender — drains the queue FlushTxIqLocked fills and
        // holds the radio's DUC FIFO at a steady level. Dedicated promoted
        // thread + synchronous pacing (no await → can't bounce to the pool and
        // lose the promotion mid-transmit).
        _txIqSenderTask = Task.Factory.StartNew(
            () => TxIqSenderLoop(_rxCts.Token),
            _rxCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    private long SendStartCommandSequence(CancellationToken ct, int settleDelayMs)
    {
        // Protocol-2 gateware holds the stream destination while run=1. In
        // docs/references/firmware/hermes/P2-gateware/Hermes_Protocol_2_v10.7/
        // Ethernet/network.v, the `if (!run)` block is the only place that
        // refreshes run_destination_ip/mac/port. Clear run before configuration
        // so a new session re-latches this socket instead of the previous one.
        ct.ThrowIfCancellationRequested();
        if (IsTakeoverHoldActive()) SendCmdGeneral();
        SendCmdHighPriority(run: false);
        long preclearTicks = _stopwatch.ElapsedTicks;
        Thread.Sleep(settleDelayMs);

        // Startup configuration order matches Thetis SendStart() and
        // Priapus/NextGenSDR. Skipping CmdTx leaves the G2 MkII in a
        // half-configured state where its BPF board latches a random band
        // instead of honouring CmdHighPriority filter bits on later tunes.
        ct.ThrowIfCancellationRequested();
        SendCmdGeneral();
        Thread.Sleep(settleDelayMs);
        ct.ThrowIfCancellationRequested();
        SendCmdRx();
        Thread.Sleep(settleDelayMs);
        ct.ThrowIfCancellationRequested();
        SendCmdTx();
        Thread.Sleep(settleDelayMs);
        ct.ThrowIfCancellationRequested();
        SendCmdHighPriority(run: true);
        return preclearTicks;
    }

    internal void SendStartCommandSequenceForTest(CancellationToken ct)
    {
        Volatile.Write(ref _cmdHighPriorityStopping, 0);
        SendStartCommandSequence(ct, settleDelayMs: 0);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_rxTask is null) return;

        Volatile.Write(ref _cmdHighPriorityStopping, 1);
        try
        {
            lock (_cmdHighPrioritySendLock)
            {
                _moxOn = false;
                _tuneActive = false;
                SendCmdHighPriority(run: false);
            }
        }
        catch (SocketException ex)
        {
            _log.LogWarning(ex, "p2.stop run=false send failed; continuing local teardown");
        }
        catch (ObjectDisposedException) { }
        finally
        {
            _rxCts?.Cancel();
            await ObserveLoopExitAsync(_rxTask, "rx").ConfigureAwait(false);
            _rxTask = null;
            await ObserveLoopExitAsync(_keepaliveTask, "keepalive").ConfigureAwait(false);
            _keepaliveTask = null;
            _txIqQueue.Writer.TryComplete();
            SignalTxIqQueue();
            await ObserveLoopExitAsync(_txIqSenderTask, "tx-iq").ConfigureAwait(false);
            _txIqSenderTask = null;
            _txIqPacketPool.Drain(_txIqQueue.Reader, DecrementTxIqQueuedPacketsIfPositive);
            _rxCts?.Dispose();
            _rxCts = null;
            _iqFrames.Writer.TryComplete();
            _log.LogInformation("p2.stop totalFrames={Total} dropped={Drop}", _totalFrames, _droppedFrames);
        }

        async Task ObserveLoopExitAsync(Task? task, string name)
        {
            if (task is null) return;
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.LogWarning(ex, "p2.stop {Loop} loop exited with error", name); }
        }
    }

    public void SetVfoAHz(long hz)
    {
        double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
        // Host-side multiplicative correction, applied right before the
        // phase-word feed slot (matches piHPSDR src/new_protocol.c:765,824,
        // Thetis NetworkIO.VFOfreq, deskHPSDR src/new_protocol.c:909,967).
        // _rxFreqHz then feeds the NCO phase-word in SendCmdHighPriority.
        long corrected = (long)Math.Round(hz * factor, MidpointRounding.AwayFromZero);
        _rxFreqHz = (uint)Math.Clamp(corrected, 0L, uint.MaxValue);
        // The TX DUC follows RX0 only until the host latches an independent NCO.
        if (!_txDucIndependent) _txDucFreqHz = _rxFreqHz;
        var running = _rxTask is not null;
        _log.LogInformation("p2.tune hz={Hz} running={Running} hpSeq={Seq}",
            _rxFreqHz, running, _seqCmdHp);
        if (CanSendCmdHighPriority) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Set the TX DUC NCO independently of the receive DDC centre. The Zeus host
    /// uses this for every P2 state so keying does not retune the RX display.
    /// <paramref name="hz"/> &lt;= 0 restores the RX0-following compatibility
    /// fallback. Applies the same host-side frequency correction as
    /// <see cref="SetVfoAHz"/> and re-sends the high-priority packet when live.
    /// </summary>
    public void SetTxDucFrequency(long hz)
    {
        if (hz <= 0)
        {
            if (!_txDucIndependent && _txDucFreqHz == _rxFreqHz) return;
            _txDucIndependent = false;
            _txDucFreqHz = _rxFreqHz;
        }
        else
        {
            double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
            long corrected = (long)Math.Round(hz * factor, MidpointRounding.AwayFromZero);
            uint next = (uint)Math.Clamp(corrected, 0L, uint.MaxValue);
            if (_txDucIndependent && _txDucFreqHz == next) return;
            _txDucFreqHz = next;
            _txDucIndependent = true;
        }
        if (CanSendCmdHighPriority) SendCmdHighPriority(run: true);
    }

    /// <summary>Whether two hardware frequencies select different applied TX LPF relays.</summary>
    public bool WouldChangeTxLowPassFilter(long currentHz, long proposedHz)
    {
        double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
        uint Correct(long hz) => (uint)Math.Clamp(
            (long)Math.Round(hz * factor, MidpointRounding.AwayFromZero), 0L, uint.MaxValue);
        lock (_cmdHighPrioritySendLock)
            return LpfBits(Correct(currentHz), _rfFilters) != LpfBits(Correct(proposedHz), _rfFilters);
    }

    /// <summary>
    /// The wire DDC index used for the second receiver (RX2): the DDC right
    /// after the primary RX DDC. On Orion-family boards RX1 is DDC2, so RX2 is
    /// DDC3; on Hermes-class RX1 is DDC0, so RX2 is DDC1. The PureSignal
    /// shared diversity/feedback pair (DDC0/DDC1 on Orion-family) is reserved
    /// separately, so neither role collides with RX2's DDC3.
    /// </summary>
    public static int Rx2Ddc(HpsdrBoardKind board) => RxBaseDdc(board) + 1;

    internal static int ReceiverIndexForRxStream(
        int streamIndex,
        HpsdrBoardKind board,
        bool rx2Enabled,
        bool diversitySourceEnabled = false)
    {
        if (!rx2Enabled && !diversitySourceEnabled) return 0;
        if (streamIndex == 1) return 1;
        return streamIndex == Rx2Ddc(board) ? 1 : 0;
    }

    /// <summary>
    /// N-receiver overload: maps an incoming RX IQ stream (UDP source port
    /// 1035+streamIndex) to its logical receiver index for the full multi-DDC
    /// case. <paramref name="extraReceiverCount"/> is the number of receivers
    /// beyond RX2 (RX3..). With no extras this delegates to the RX1/RX2 mapping.
    /// Receivers are contiguous DDCs base+0..base+(1+extra); G2/Orion firmware
    /// tags streams by DDC slot (preferred), other builds by logical stream
    /// index (fallback).
    /// </summary>
    internal static int ReceiverIndexForRxStream(
        int streamIndex,
        HpsdrBoardKind board,
        bool rx2Enabled,
        int extraReceiverCount,
        bool diversitySourceEnabled = false)
    {
        if (extraReceiverCount <= 0)
            return ReceiverIndexForRxStream(streamIndex, board, rx2Enabled, diversitySourceEnabled);
        int baseDdc = RxBaseDdc(board);
        int top = 1 + extraReceiverCount;          // highest active receiver index
        if (streamIndex >= baseDdc && streamIndex - baseDdc <= top)
            return streamIndex - baseDdc;          // DDC-slot firmware (G2/Orion)
        if (streamIndex >= 0 && streamIndex <= top)
            return streamIndex;                    // logical-stream firmware
        return 0;
    }

    internal static int ReceiverIndexForRxStream(
        int streamIndex,
        HpsdrBoardKind board,
        bool rx2Enabled,
        int extraReceiverCount,
        bool diversitySourceEnabled,
        int displayDdcIndex)
    {
        // Deliberately recognize only the exact PHYSICAL DDC port here. A
        // logical-stream fallback can be numerically identical to RX1's DDC2
        // once RX1+RX2 are active, and treating that ambiguity as display IQ
        // would steal the operator's audio stream. G2/Orion exposes physical
        // DDC source ports, which is the hardware this feature targets.
        if (displayDdcIndex >= 2 && streamIndex == displayDdcIndex)
            return DisplayReceiverIndex;
        return ReceiverIndexForRxStream(
            streamIndex,
            board,
            rx2Enabled,
            extraReceiverCount,
            diversitySourceEnabled);
    }

    /// <summary>
    /// Guest-aware overload. <paramref name="guestSlotByDdc"/> is indexed by
    /// PHYSICAL DDC and holds the guest slot on that DDC, or -1. Like the
    /// display DDC, a guest is recognised only on its exact physical port
    /// (never through the logical-stream fallback) and is tagged
    /// <see cref="GuestReceiverIndex"/>(slot). An empty table behaves exactly
    /// like the display-aware overload.
    /// </summary>
    internal static int ReceiverIndexForRxStream(
        int streamIndex,
        HpsdrBoardKind board,
        bool rx2Enabled,
        int extraReceiverCount,
        bool diversitySourceEnabled,
        int displayDdcIndex,
        ReadOnlySpan<int> guestSlotByDdc)
    {
        if (streamIndex >= 2
            && streamIndex < guestSlotByDdc.Length
            && guestSlotByDdc[streamIndex] >= 0)
        {
            return GuestReceiverIndex(guestSlotByDdc[streamIndex]);
        }
        return ReceiverIndexForRxStream(
            streamIndex,
            board,
            rx2Enabled,
            extraReceiverCount,
            diversitySourceEnabled,
            displayDdcIndex);
    }

    /// <summary>
    /// <see cref="IqFrame.ReceiverIndex"/> carried by a guest slot's IQ:
    /// -2 - slot (slot 0 = -2, slot 1 = -3, ...). Never collides with the
    /// operator receivers (&gt;= 0) or <see cref="DisplayReceiverIndex"/> (-1).
    /// </summary>
    public static int GuestReceiverIndex(int slot) => FirstGuestReceiverIndex - slot;

    /// <summary>
    /// IQ packet rate (packets in the last completed ~1 s window) per UDP
    /// source port 1035..1042 → index 0..7 → DDC 0..7. The RX2 DDC is
    /// <see cref="Rx2Ddc"/>. A zero at an enabled DDC's index means the radio
    /// isn't streaming that receiver at all. Returns a
    /// fresh copy; safe to call from any thread.
    /// </summary>
    public long[] SnapshotRxPortPacketRates()
    {
        lock (_rxPortRateLock)
        {
            return (long[])_rxPortRateSnapshot.Clone();
        }
    }

    /// <summary>
    /// Enable or disable the second receiver's DDC. Toggling re-sends the RX
    /// command (DDC enable mask) and the high-priority packet (NCO phase words).
    /// Idempotent — a no-op when the state is unchanged so steady RX traffic
    /// doesn't reconfigure the DDCs every state push.
    /// </summary>
    public void SetRx2Enabled(bool on)
    {
        int next = on ? 1 : 0;
        if (Interlocked.Exchange(ref _rx2Enabled, next) == next) return;
        if (_rxTask is not null)
        {
            SendCmdRx();
            SendCmdHighPriority(run: true);
        }
    }

    /// <summary>
    /// Request or release synchronized receive diversity on DDC0/1. RX2 keeps
    /// its independent DDC. Keyed PureSignal feedback takes priority on the pair.
    /// </summary>
    public void SetDiversitySourceEnabled(bool on, byte adcSource)
    {
        int next = on ? 1 : 0;
        bool changed = Interlocked.Exchange(ref _diversitySourceEnabled, next) != next;
        bool adcChanged = Interlocked.Exchange(ref _diversitySourceAdcSource, adcSource) != adcSource;
        changed |= on && adcChanged;
        if (changed) Interlocked.Exchange(ref _psBlockResetPending, 1);
        if (changed && (_rxTask is not null || _commandSinkForTesting is not null))
        {
            SendCmdRx();
            SendCmdHighPriority(run: true);
        }
    }

    /// <summary>
    /// Tune the second receiver's DDC NCO (RX2). Mirrors <see cref="SetVfoAHz"/>:
    /// applies the host-side frequency-correction factor, then re-pushes the
    /// high-priority packet so the RX2 DDC retunes. Caller passes the effective
    /// LO (dial ∓ CW pitch), matching how RX1 is fed RadioLoHz.
    /// </summary>
    public void SetVfoBHz(long hz)
    {
        double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
        long corrected = (long)Math.Round(hz * factor, MidpointRounding.AwayFromZero);
        _rx2FreqHz = (uint)Math.Clamp(corrected, 0L, uint.MaxValue);
        if (_rxTask is not null && Volatile.Read(ref _rx2Enabled) != 0)
            SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Set the physical ADC source for RX1/RX2 DDCs. Defaults remain ADC0, but
    /// the operator can opt either receiver onto ADC1 when a second feedline is
    /// present.
    /// </summary>
    public void SetReceiverAdcSources(byte rx1AdcSource, byte rx2AdcSource)
    {
        bool changed = Interlocked.Exchange(ref _rx1AdcSource, rx1AdcSource) != rx1AdcSource;
        changed |= Interlocked.Exchange(ref _rx2AdcSource, rx2AdcSource) != rx2AdcSource;
        if (changed && CanSendCmdHighPriority)
        {
            SendCmdRx();
            SendCmdHighPriority(run: true);
        }
    }

    /// <summary>
    /// Configure the extra user receivers beyond RX2 (RX3..) for full multi-DDC.
    /// <paramref name="count"/> is the number of receivers past RX2 (0 = RX1/RX2
    /// only, the legacy path). Extras are contiguous — receiver index 2+i sits on
    /// DDC <see cref="RxBaseDdc"/>+2+i — so RX2 must be enabled when count &gt; 0.
    /// <paramref name="adcSources"/> gives the per-extra ADC source (index 0 =
    /// RX3); null/short entries default to ADC0. Re-sends the RX command (DDC
    /// enable mask) and high-priority packet (NCO phase words). The RX1/RX2 path
    /// and the PureSignal DDC0/1 branch are untouched.
    /// </summary>
    public void SetExtraReceivers(int count, IReadOnlyList<byte>? adcSources = null)
    {
        int maxExtras = RxDdcCapacity - RxBaseDdc(_boardKind) - 2;
        int clamped = Math.Clamp(count, 0, Math.Max(0, maxExtras));
        bool adcChanged = false;
        for (int k = 0; k < clamped; k++)
        {
            int rcvr = 2 + k;
            byte nextAdc = adcSources is not null && k < adcSources.Count ? adcSources[k] : (byte)0;
            if (_extraRxAdc[rcvr] != nextAdc)
            {
                _extraRxAdc[rcvr] = nextAdc;
                adcChanged = true;
            }
        }
        bool countChanged = Interlocked.Exchange(ref _extraReceiverCount, clamped) != clamped;
        if ((countChanged || adcChanged) && _rxTask is not null)
        {
            SendCmdRx();
            SendCmdHighPriority(run: true);
        }
    }

    /// <summary>
    /// Tune an extra receiver's DDC NCO. <paramref name="receiverIndex"/> is the
    /// logical receiver index (2 = RX3, 3 = RX4, ...). Applies the host-side
    /// frequency-correction factor like <see cref="SetVfoAHz"/> /
    /// <see cref="SetVfoBHz"/>. No-op for indices outside the configured extra
    /// range.
    /// </summary>
    public void SetExtraReceiverFreqHz(int receiverIndex, long hz)
    {
        if (receiverIndex < 2 || receiverIndex >= 2 + Volatile.Read(ref _extraReceiverCount))
            return;
        double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
        long corrected = (long)Math.Round(hz * factor, MidpointRounding.AwayFromZero);
        uint next = (uint)Math.Clamp(corrected, 0L, uint.MaxValue);
        // Idempotent — a no-op when this DDC's NCO is unchanged. OnRadioStateChanged
        // re-pushes every extra receiver's frequency on EVERY state broadcast, and
        // those fire continuously during steady RX. Without this guard each one
        // re-sent the high-priority packet, re-latching the alex/OC band relays —
        // which chattered the relays the moment RX3 was exposed. Mirrors the same
        // idempotency the RX2 DDC path (SetRx2Enabled / SetExtraReceivers) relies on.
        if (_extraRxFreqHz[receiverIndex] == next) return;
        _extraRxFreqHz[receiverIndex] = next;
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Configure an analyzer-only physical DDC. Passing an index outside
    /// the connected DDC range disables it. This path is additive to the existing user DDC
    /// composer and never writes DDC0/1, whose PureSignal ownership is
    /// unchanged. Incoming IQ is tagged with <see cref="DisplayReceiverIndex"/>
    /// so hosting can feed a display-only WDSP channel without audio routing.
    /// </summary>
    public void SetDisplayDdc(int ddcIndex, long centerHz, byte adcSource)
    {
        int firstFree = FirstFreeContiguousUserDdc();
        int nextIndex = ddcIndex == firstFree && ddcIndex >= 2 && ddcIndex < RxDdcCapacity
            ? ddcIndex
            : -1;
        double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
        long corrected = (long)Math.Round(centerHz * factor, MidpointRounding.AwayFromZero);
        uint nextFreq = (uint)Math.Clamp(corrected, 0L, uint.MaxValue);

        bool changed = _displayDdcFreqHz != nextFreq;
        _displayDdcFreqHz = nextFreq;
        changed |= Interlocked.Exchange(ref _displayDdcAdcSource, adcSource) != adcSource;
        changed |= Interlocked.Exchange(ref _displayDdcIndex, nextIndex) != nextIndex;
        if (!changed || !CanSendCmdHighPriority) return;

        SendCmdRx();
        SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// How many contiguous DDCs, counted from <see cref="RxBaseDdc"/>, the
    /// operator's receivers occupy — exactly the run <see cref="SendCmdRx"/>
    /// enables. With extra receivers (RX3..) the N-receiver composer always
    /// emits RX1 + RX2 + every extra, whether or not RX2 itself is enabled;
    /// otherwise the legacy composer emits RX1 plus RX2 when enabled. The
    /// synchronized diversity pair lives on DDC0/1, outside this run (it
    /// clears the RX1 bit but never claims RX2's DDC), so diversity does not
    /// change the run. The G2E single-ADC PureSignal feedback burst is not
    /// modelled: it applies only to Hermes-class boards (RxBaseDdc == 0),
    /// which never host guests or the hidden display DDC run behind them.
    /// Shared by the guest placement, the hidden display DDC and the
    /// pipeline's wideband zoom policy so the three can never disagree.
    /// </summary>
    public static int OperatorDdcRunLength(bool rx2Enabled, int extraReceiverCount) =>
        extraReceiverCount > 0 ? 2 + extraReceiverCount : rx2Enabled ? 2 : 1;

    /// <summary>
    /// First physical DDC after the operator run that starts at
    /// <paramref name="rxBaseDdc"/> (see <see cref="OperatorDdcRunLength"/>).
    /// </summary>
    public static int FirstFreeOperatorDdc(int rxBaseDdc, bool rx2Enabled, int extraReceiverCount) =>
        rxBaseDdc + OperatorDdcRunLength(rx2Enabled, extraReceiverCount);

    /// <summary>
    /// Guest DDCs that fit behind an operator run ending before
    /// <paramref name="firstFreeOperatorDdc"/> within the hardware capacity, keeping
    /// one DDC for the hidden display DDC when <paramref name="displayDdcWanted"/>.
    /// </summary>
    public static int GuestDdcCapacityBehind(int firstFreeOperatorDdc, bool displayDdcWanted,
        int ddcCapacity = StandardRxDdcCapacity) =>
        Math.Max(0, ddcCapacity - firstFreeOperatorDdc - (displayDdcWanted ? 1 : 0));

    /// <summary>
    /// First physical DDC after the operator's contiguous receiver run as it
    /// is on the wire right now (<see cref="OperatorDdcRunLength"/>). Guests
    /// start here.
    /// </summary>
    public int FirstFreeOperatorDdc() =>
        FirstFreeOperatorDdc(
            RxBaseDdc(_boardKind),
            Volatile.Read(ref _rx2Enabled) != 0,
            Volatile.Read(ref _extraReceiverCount));

    // The hidden display DDC sits directly behind the active guests.
    private int FirstFreeContiguousUserDdc() =>
        FirstFreeOperatorDdc() + ActiveGuestPlacement().Count;

    /// <summary>
    /// How many guest DDCs fit behind the operator's receivers without passing
    /// the connected hardware capacity. Reserves one DDC for the hidden
    /// display DDC when <paramref name="displayDdcWanted"/>. Zero on the
    /// Hermes-class boards (Hermes/HermesII/HermesC10, RxBaseDdc == 0): the
    /// G2E time-multiplexes PureSignal feedback onto DDC0, so no guests there.
    /// Guests are always placed with the display DDC reserved (true), so they
    /// can never occupy the operator's display slot, even transiently.
    /// </summary>
    public int GuestDdcCapacity(bool displayDdcWanted)
    {
        if (RxBaseDdc(_boardKind) != G2RxDdc) return 0;
        return GuestDdcCapacityBehind(FirstFreeOperatorDdc(), displayDdcWanted, RxDdcCapacity);
    }

    /// <summary>
    /// The physical DDC carrying guest <paramref name="slot"/> right now, or
    /// -1 when that slot is not on the wire. Moves whenever the operator's run
    /// or a lower guest changes.
    /// </summary>
    public int GuestDdcIndex(int slot)
    {
        var placement = ActiveGuestPlacement();
        for (int g = 0; g < placement.Count; g++)
        {
            if (placement.Guests[g].Slot != slot) continue;
            int ddc = placement.FirstDdc + g;
            return ddc >= 3 && ddc < RxDdcCapacity ? ddc : -1;
        }
        return -1;
    }

    /// <summary>
    /// The connected board can host guest DDCs at all (DDC-slot firmware with
    /// RX1 on DDC2: Orion/Saturn/G2). Hermes-class boards never can.
    /// </summary>
    public bool SupportsGuestDdcs => RxBaseDdc(_boardKind) == G2RxDdc;

    /// <summary>Guest DDCs actually on the wire right now.</summary>
    public int ActiveGuestDdcCount => ActiveGuestPlacement().Count;

    /// <summary>
    /// Replace the guest receiver set. Entries are placed contiguously from
    /// <see cref="FirstFreeOperatorDdc"/> in ascending slot order; negative or
    /// duplicate slots are ignored, and anything past
    /// <see cref="GuestDdcCapacity"/>(true) — the display DDC slot is always
    /// kept free for the operator — is refused; the lowest slots win.
    /// Idempotent: no packet when nothing changed. A change of slots or ADCs
    /// re-sends the RX command and high-priority packet at once; a frequency-
    /// only change is coalesced to at most one high-priority packet per
    /// <see cref="GuestRetuneMinInterval"/>, trailing edge, because every
    /// high-priority packet re-latches the Alex/OC relays (see
    /// <see cref="SetExtraReceiverFreqHz"/>). Returns the number of guests
    /// placed on the wire.
    /// </summary>
    public int SetGuestDdcs(IReadOnlyList<GuestDdcSpec> guests)
    {
        ArgumentNullException.ThrowIfNull(guests);
        double factor = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));
        var sorted = new List<GuestDdcWire>(guests.Count);
        foreach (var guest in guests)
        {
            if (guest.Slot < 0 || sorted.Exists(g => g.Slot == guest.Slot)) continue;
            long corrected = (long)Math.Round(guest.FreqHz * factor, MidpointRounding.AwayFromZero);
            sorted.Add(new GuestDdcWire(guest.Slot, (uint)Math.Clamp(corrected, 0L, uint.MaxValue), guest.Adc));
        }
        sorted.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        int capacity = GuestDdcCapacity(displayDdcWanted: true);
        GuestDdcWire[] next = sorted.Count > capacity
            ? sorted.GetRange(0, capacity).ToArray()
            : sorted.ToArray();

        bool structural;
        lock (_guestDdcLock)
        {
            var previous = _guestDdcs;
            structural = previous.Length != next.Length;
            bool retuned = false;
            for (int i = 0; !structural && i < next.Length; i++)
            {
                structural = previous[i].Slot != next[i].Slot || previous[i].Adc != next[i].Adc;
                retuned |= previous[i].FreqHz != next[i].FreqHz;
            }
            if (!structural && !retuned) return ActiveGuestDdcCount;
            Volatile.Write(ref _guestDdcs, next);
            if (structural)
            {
                Interlocked.Exchange(ref _guestStructuralChangeTimestamp, GuestRetuneTimeProvider.GetTimestamp());
                Volatile.Write(ref _guestStructuralChangeSeen, 1);
                // The immediate high-priority packet below carries every
                // pending guest frequency, so the trailing edge is redundant.
                _guestRetunePending = false;
                _guestRetuneTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _guestRetuneSent = true;
                _guestRetuneLastSendTimestamp = GuestRetuneTimeProvider.GetTimestamp();
            }
        }

        if (!CanSendCmdHighPriority) return ActiveGuestDdcCount;
        if (structural)
        {
            SendCmdRx();
            SendCmdHighPriority(run: true);
        }
        else
        {
            RequestGuestRetune();
        }
        return ActiveGuestDdcCount;
    }

    private void RequestGuestRetune()
    {
        var clock = GuestRetuneTimeProvider;
        lock (_guestDdcLock)
        {
            // A scheduled trailing edge reads the latest frequencies when it fires.
            if (_guestRetunePending) return;
            long now = clock.GetTimestamp();
            TimeSpan since = _guestRetuneSent
                ? clock.GetElapsedTime(_guestRetuneLastSendTimestamp, now)
                : TimeSpan.MaxValue;
            if (since < GuestRetuneMinInterval)
            {
                _guestRetunePending = true;
                _guestRetuneTimer ??= clock.CreateTimer(
                    static state => ((Protocol2Client)state!).OnGuestRetuneDue(),
                    this,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
                _guestRetuneTimer.Change(GuestRetuneMinInterval - since, Timeout.InfiniteTimeSpan);
                return;
            }
            _guestRetuneSent = true;
            _guestRetuneLastSendTimestamp = now;
        }
        SendCmdHighPriority(run: true);
    }

    private void OnGuestRetuneDue()
    {
        lock (_guestDdcLock)
        {
            if (!_guestRetunePending) return;
            _guestRetunePending = false;
            _guestRetuneSent = true;
            _guestRetuneLastSendTimestamp = GuestRetuneTimeProvider.GetTimestamp();
        }
        if (!CanSendCmdHighPriority) return;
        try
        {
            SendCmdHighPriority(run: true);
        }
        catch (Exception ex)
        {
            // Timer callback: never let a teardown race escape onto the pool.
            _log.LogDebug(ex, "p2.guest retune send failed");
        }
    }

    // Live guest placement: the stored snapshot, clamped so that no guest ever
    // overlaps an operator receiver (operator changes win immediately), the
    // display DDC slot behind the guests stays free within the hardware capacity;
    // empty on boards without guest support.
    private (GuestDdcWire[] Guests, int FirstDdc, int Count) ActiveGuestPlacement()
    {
        var guests = Volatile.Read(ref _guestDdcs);
        if (guests.Length == 0) return (guests, -1, 0);
        int first = FirstFreeOperatorDdc();
        int count = Math.Min(guests.Length, GuestDdcCapacity(displayDdcWanted: true));
        return (guests, first, count);
    }

    /// <summary>IQ packets dropped by <see cref="IsStrayGuestPort"/> (diagnostics / tests).</summary>
    internal long StrayGuestIqDropped => Interlocked.Read(ref _strayGuestIqDropped);

    /// <summary>
    /// True for a non-PureSignal IQ packet that must be dropped because it may
    /// belong to a guest receiver that just left (or moved): on a guest-capable
    /// board (RxBaseDdc == 2), while guests are configured or within
    /// <see cref="GuestStraySettleTime"/> of the last guest-set change, a port
    /// at or above <see cref="FirstFreeOperatorDdc"/> that is neither a current
    /// guest DDC nor the current display DDC. Operator ports (below the first
    /// free DDC) are never affected, and with no guests ever configured this is
    /// always false, so the operator routing is unchanged.
    /// </summary>
    private bool IsStrayGuestPort(int ddcIndex)
    {
        if (Volatile.Read(ref _guestStructuralChangeSeen) == 0) return false;
        if (RxBaseDdc(_boardKind) != G2RxDdc) return false;
        if (ddcIndex < FirstFreeOperatorDdc()) return false;
        var placement = ActiveGuestPlacement();
        if (placement.Guests.Length == 0)
        {
            var clock = GuestRetuneTimeProvider;
            long changed = Interlocked.Read(ref _guestStructuralChangeTimestamp);
            if (clock.GetElapsedTime(changed, clock.GetTimestamp()) >= GuestStraySettleTime) return false;
        }
        if (placement.Count > 0 && ddcIndex >= placement.FirstDdc && ddcIndex < placement.FirstDdc + placement.Count)
            return false;
        return ddcIndex != EffectiveDisplayDdcIndex();
    }

    private int EffectiveDisplayDdcIndex()
    {
        int configured = Volatile.Read(ref _displayDdcIndex);
        int expected = FirstFreeContiguousUserDdc();
        return configured == expected && configured >= 2 && configured < RxDdcCapacity
            ? configured
            : -1;
    }

    /// <summary>
    /// Sets the per-radio frequency-correction factor (issue #325). The
    /// caller is responsible for re-pushing the current dial Hz via
    /// <see cref="SetVfoAHz"/> after this so the new factor reaches the
    /// wire — this method on its own only mutates the multiplier used by
    /// the next tune-write.
    /// </summary>
    public void SetFrequencyCorrectionFactor(double factor) =>
        Interlocked.Exchange(ref _freqCorrectionBits, BitConverter.DoubleToInt64Bits(factor));

    public double FrequencyCorrectionFactor =>
        BitConverter.Int64BitsToDouble(Interlocked.Read(ref _freqCorrectionBits));

    /// <summary>
    /// Test seam (issue #325): the corrected NCO frequency that would be
    /// written to the wire on the next CmdHighPriority. Equals the last
    /// <see cref="SetVfoAHz"/> argument multiplied by
    /// <see cref="FrequencyCorrectionFactor"/>.
    /// </summary>
    internal uint CorrectedRxFreqHzForTesting => _rxFreqHz;

    /// <summary>Test accessor: the (correction-applied) TX DUC NCO frequency.</summary>
    internal uint TxDucFreqHzForTesting => _txDucFreqHz;

    /// <summary>Test accessor: whether the TX DUC has an independent host-supplied NCO.</summary>
    internal bool TxDucIndependentForTesting => _txDucIndependent;

    /// <summary>Test accessor: DLE_outputs byte 1400 (XVTR/IO1/AUTO_TUNE composition).</summary>
    internal byte DleOutputsForTest => _dleOutputs;

    /// <summary>Build the DLE portion of a high-priority buffer for wire-offset tests.</summary>
    internal byte[] BuildDleOutputsWireBufferForTest()
    {
        var buffer = new byte[BufLen];
        WriteDleOutputs(buffer);
        return buffer;
    }

    public void SetSampleRateKhz(int rateKhz)
    {
        _sampleRateKhz = rateKhz;
        if (_rxTask is not null)
        {
            SendCmdRx();
        }
    }

    /// <summary>
    /// Set the connected board kind. Should be called once at connect time,
    /// before <see cref="StartAsync"/>. Plumbed from
    /// <c>DspPipelineService.ConnectP2Async</c> so RX-decode quirks scoped to
    /// specific board families can be applied without polluting the hot path
    /// with an out-of-band lookup.
    /// </summary>
    public void SetBoardKind(HpsdrBoardKind kind)
    {
        var previousGeometry = WidebandGeometryFor(_boardKind, _variant);
        _boardKind = kind;
        if (previousGeometry != WidebandGeometryFor(_boardKind, _variant))
        {
            ResetWidebandAssembler();
            if (_rxTask is not null) SendCmdGeneral();
        }
    }

    /// <summary>
    /// 0x0A wire-byte alias variant (issue #218). Pushed from
    /// <c>DspPipelineService.ConnectP2Async</c> alongside
    /// <see cref="SetBoardKind"/>. Only consulted when
    /// <c>_boardKind == OrionMkII</c>; ignored otherwise. Selecting
    /// <see cref="OrionMkIIVariant.AnvelinaPro3"/> unlocks the byte 1397
    /// DX OC write in <see cref="SendCmdHighPriority"/> for the EU2AV
    /// Anvelina-PRO3 extension (issue #407).
    /// </summary>
    public void SetOrionMkIIVariant(OrionMkIIVariant variant)
    {
        lock (_cmdHighPrioritySendLock) SetOrionMkIIVariantCore(variant);
    }

    private void SetOrionMkIIVariantCore(OrionMkIIVariant variant)
    {
        // Variant changes can enable different external control outputs.
        // Apply them with the filter/antenna edits once fully unkeyed.
        if (_moxOn || _tuneActive)
        {
            Volatile.Write(ref _pendingOrionMkIIVariant, (int)variant);
            return;
        }
        Interlocked.Exchange(ref _pendingOrionMkIIVariant, -1);
        if (_variant == variant) return;
        var previousGeometry = WidebandGeometryFor(_boardKind, _variant);
        _variant = variant;
        int maxExtras = Math.Max(0, RxDdcCapacity - RxBaseDdc(_boardKind) - 2);
        if (Volatile.Read(ref _extraReceiverCount) > maxExtras)
            SetExtraReceivers(maxExtras, _extraRxAdc.Skip(2).ToArray());
        if (_rxTask is not null)
        {
            if (previousGeometry != WidebandGeometryFor(_boardKind, _variant))
            {
                ResetWidebandAssembler();
                SendCmdGeneral();
            }
            SendCmdHighPriority(run: true);
        }
    }

    internal static WidebandCaptureGeometry WidebandGeometryFor(
        HpsdrBoardKind board,
        OrionMkIIVariant variant) =>
        board == HpsdrBoardKind.OrionMkII &&
        variant is OrionMkIIVariant.G2 or OrionMkIIVariant.G2_1K
            ? SaturnWidebandGeometry
            : ClassicWidebandGeometry;

    /// <summary>Capture geometry currently negotiated with the connected
    /// board; the display pipeline uses its update rate to convert smoothing
    /// time constants into per-frame EMA alphas.</summary>
    internal WidebandCaptureGeometry CurrentWidebandGeometry =>
        WidebandGeometryFor(_boardKind, _variant);

    /// <summary>
    /// Per-board, per-sample-rate gain correction applied on top of the
    /// int24→[-1,+1] normalisation in <c>HandleDdcPacket</c>.
    ///
    /// Hermes-class radios on Protocol 2 (notably the Brick2 SDR, which is
    /// Hermes-fork firmware on Hermes-Lite-style hardware) deliver RX IQ at
    /// 48 kHz with ~+29 dB more amplitude than at higher sample rates,
    /// because the on-board CIC/decimator gain isn't compensated by the
    /// firmware at the lowest decimation factor. Without this scaler the
    /// S-meter and panadapter clip / saturate at 48 kHz on Brick2 — the
    /// symptom that left linoobs's waterfall blank in issue #171.
    ///
    /// Reference: deskhpsdr <c>src/new_protocol.c:2516-2530</c> — the
    /// scaler is gated on <c>NEW_DEVICE_HERMES</c> (wire byte 0x01) only,
    /// NOT on <c>NEW_DEVICE_HERMES2</c> (wire byte 0x02). HermesII firmware
    /// (ANAN-10E / ANAN-100B) does not exhibit the +29 dB 48 kHz lift, so
    /// the scaler must stay gated on <see cref="HpsdrBoardKind.Hermes"/>
    /// alone — widening it to HermesII would knock 29 dB off legitimate
    /// ANAN-10E / ANAN-100B RX. Constant <c>0.0354813389</c> is
    /// <c>10^(-29/20)</c>.
    ///
    /// All other (board, rate) combinations return 1.0 — vanilla HL2, ANAN
    /// 10E / 100B, ANAN G2 / 7000DLE / 8000DLE / Orion, etc. are unaffected.
    /// </summary>
    public static double IqGainCorrection(HpsdrBoardKind board, int sampleRateKhz)
    {
        if (board == HpsdrBoardKind.Hermes && sampleRateKhz == 48)
        {
            return 0.0354813389; // -29 dB
        }
        return 1.0;
    }

    public void SetNumAdc(byte numAdc)
    {
        _numAdc = numAdc;
    }

    public void SetPreamp(bool on)
    {
        _preampOn = on;
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    public void SetAttenuator(int db)
    {
        byte next = (byte)Math.Clamp(db, 0, 31);
        if (_rxStepAttnDb == next) return;
        _rxStepAttnDb = next;
        if (CanSendCmdHighPriority) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Mute / unmute the IO1 control line on ANAN-8000DLE / Anvelina
    /// chassis (`DLE_outputs[1]` per `Orion.v:2122`). Polarity is inverted:
    /// the RTL comment is "low to enable, high to mute" — `muted=true` sets
    /// the bit.
    /// </summary>
    public void SetIo1Muted(bool muted)
    {
        lock (_dleOutputsLock)
        {
            _dleOutputs = muted
                ? (byte)(_dleOutputs | 0x02)
                : (byte)(_dleOutputs & ~0x02);
        }
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Enable / disable AUTO_TUNE on ANAN-8000DLE / Anvelina chassis
    /// (`DLE_outputs[2]` per `Orion.v:2125`).
    /// </summary>
    public void SetAutoTuneEnabled(bool enabled)
    {
        lock (_dleOutputsLock)
        {
            _dleOutputs = enabled
                ? (byte)(_dleOutputs | 0x04)
                : (byte)(_dleOutputs & ~0x04);
        }
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Enable / disable the dedicated XVTR transmit output at DLE_outputs[0].
    /// This is independent of RX auxiliary input selection. Switching a T/R
    /// output while keyed is unsafe, so changes are deferred until both MOX and
    /// TUNE are off, matching the antenna-relay discipline.
    /// </summary>
    public void SetXvtrEnabled(bool enabled)
    {
        lock (_cmdHighPrioritySendLock) SetXvtrEnabledCore(enabled);
    }

    private void SetXvtrEnabledCore(bool enabled)
    {
        if (_moxOn || _tuneActive)
        {
            Interlocked.Exchange(ref _pendingXvtrEnabled, enabled ? 1 : 0);
            return;
        }

        bool changed = _xvtrEnabled != enabled;
        _xvtrEnabled = enabled;
        Interlocked.Exchange(ref _pendingXvtrEnabled, -1);
        UpdateXvtrOutput();
        if (changed && _rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>Applied receive attenuation on physical ADC1.</summary>
    public int Rx1AttenuatorDb => _rx1StepAttnDb;

    /// <summary>
    /// Set the second-ADC RX step attenuator (0..31 dB), written to byte
    /// 1442 of the High Priority Command (`Attenuator1` per
    /// `High_Priority_CC.v:186-189`). Used for dual-RX dual-ADC boards
    /// where RX1 sits on a separate ADC and needs independent gain.
    /// </summary>
    public void SetRx1Attenuator(int db)
    {
        byte next = (byte)Math.Clamp(db, 0, 31);
        if (_rx1StepAttnDb == next) return;
        _rx1StepAttnDb = next;
        if (CanSendCmdHighPriority) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Enable/disable ADC dither and the ADC digital-output randomizer in
    /// CmdRx bytes 5/6. Thetis drives these as global G2 options and writes
    /// the same value to ADC0..2, which Zeus mirrors through
    /// <see cref="AdcOptionMask"/>.
    /// </summary>
    public void SetAdcDitherRandom(bool ditherEnabled, bool randomEnabled)
    {
        _adcDitherEnabled = ditherEnabled;
        _adcRandomEnabled = randomEnabled;
        if (_rxTask is not null) SendCmdRx();
    }

    public void SetDriveByte(byte value)
    {
        _driveByte = value;
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    public void SetOcMasks(byte txMask, byte rxMask, byte tuneMask)
    {
        Interlocked.Exchange(ref _ocMasksPacked, PackOcMasks(txMask, rxMask, tuneMask));
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Anvelina-PRO3 DX OC masks (issue #407, EU2AV
    /// Open_Collector_Anvelina_DX spec). 4-bit masks: bit 0 = DX OUT 7,
    /// bit 1 = DX OUT 8, bit 2 = DX OUT 9, bit 3 = DX OUT 10. Narrowed
    /// to 0x0F on entry so spurious upper bits can't drift into the
    /// reserved [7:5] field on the wire. Stored unconditionally; the
    /// wire-encode in <see cref="SendCmdHighPriority"/> is the gate.
    /// </summary>
    public void SetOcDxMasks(byte txMask, byte rxMask)
    {
        _ocDxTxMask = (byte)(txMask & 0x0F);
        _ocDxRxMask = (byte)(rxMask & 0x0F);
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Set the per-band TX/RX antenna relays (external-ports plan — antenna
    /// slice, #804). <paramref name="txAntWire"/> / <paramref name="rxAntWire"/>
    /// are 1-based wire selectors (1=ANT1, 2=ANT2, 3=ANT3); out-of-range coerces
    /// to ANT1. <paramref name="hasTxAntennaRelays"/> is the board/variant relay
    /// gate (from <c>BoardCapabilities.HasTxAntennaRelays</c>) — when false the
    /// alex0[26:24] TX-antenna bits stay on ANT1 regardless of selection, so a
    /// non-relay variant never advertises ANT2/3.
    ///
    /// SAFETY: the Alex relay matrix must never be hot-switched while keyed.
    /// When MOX or TUNE is active this defers the new selection into
    /// <see cref="_pendingTxAntenna"/>/<see cref="_pendingRxAntenna"/> and does
    /// NOT re-push HighPriority; the deferred value is flushed and emitted on the
    /// next unkey edge (<see cref="SetMox"/>/<see cref="SetTune"/> off). PS / MOX
    /// / OC / duplex bytes are untouched here.
    /// </summary>
    public void SetAntennas(int txAntWire, int rxAntWire, bool hasTxAntennaRelays)
        => SetAntennas(txAntWire, rxAntWire, hasTxAntennaRelays, rxAuxInput: 0, mkiiBpfRxSelect: false, hasXvtrTxRelay: false);

    /// <summary>
    /// Overload that also sets the RX auxiliary input
    /// (<paramref name="rxAuxInput"/>: 0=base ANT, 1=EXT1, 2=EXT2, 3=XVTR,
    /// 4=BYPASS) and the MkII-BPF master RX-select gate. The K36/BYPASS pick is
    /// emitted on alex0 bit 11, but PureSignal external feedback OWNS that bit
    /// while PS is armed — the arbitration runs in SendCmdHighPriority AFTER the
    /// operator aux, so an aux=BYPASS choice can never steal the PS coupler (the
    /// PS-K36 firewall). Same mid-key deferral as the base antennas.
    /// </summary>
    public void SetAntennas(int txAntWire, int rxAntWire, bool hasTxAntennaRelays, int rxAuxInput, bool mkiiBpfRxSelect)
        => SetAntennas(txAntWire, rxAntWire, hasTxAntennaRelays, rxAuxInput, mkiiBpfRxSelect, hasXvtrTxRelay: false);

    /// <summary>
    /// Compatibility overload retaining the historical capability parameter.
    /// XVTR output state is no longer inferred from RX aux; callers must use
    /// <see cref="SetXvtrEnabled"/> with their resolved board/variant gate.
    /// </summary>
    public void SetAntennas(
        int txAntWire,
        int rxAntWire,
        bool hasTxAntennaRelays,
        int rxAuxInput,
        bool mkiiBpfRxSelect,
        bool hasXvtrTxRelay)
    {
        lock (_cmdHighPrioritySendLock)
            SetAntennasCore(txAntWire, rxAntWire, hasTxAntennaRelays, rxAuxInput, mkiiBpfRxSelect, hasXvtrTxRelay);
    }

    private void SetAntennasCore(int txAntWire, int rxAntWire, bool hasTxAntennaRelays,
        int rxAuxInput, bool mkiiBpfRxSelect, bool hasXvtrTxRelay)
    {
        _ = hasXvtrTxRelay;
        int tx = (txAntWire is 1 or 2 or 3) ? txAntWire : 1;
        int rx = (rxAntWire is 1 or 2 or 3) ? rxAntWire : 1;
        int aux = (rxAuxInput is >= 0 and <= 4) ? rxAuxInput : 0;
        if (_moxOn || _tuneActive)
        {
            // Keyed: stash the desired state, leave the live relay bits alone.
            _pendingTxAntenna = tx;
            _pendingRxAntenna = rx;
            _pendingRxAuxInput = aux;
            _pendingHasTxAntennaRelays = hasTxAntennaRelays ? 1 : 0;
            _pendingMkiiBpfRxSelect = mkiiBpfRxSelect ? 1 : 0;
            return;
        }

        bool changed = _txAntenna != tx || _rxAntenna != rx || _rxAuxInput != aux
            || _hasTxAntennaRelays != hasTxAntennaRelays || _mkiiBpfRxSelect != mkiiBpfRxSelect;
        _hasTxAntennaRelays = hasTxAntennaRelays;
        _mkiiBpfRxSelect = mkiiBpfRxSelect;
        _txAntenna = tx;
        _rxAntenna = rx;
        _rxAuxInput = aux;
        _pendingTxAntenna = -1;
        _pendingRxAntenna = -1;
        _pendingRxAuxInput = -1;
        _pendingHasTxAntennaRelays = -1;
        _pendingMkiiBpfRxSelect = -1;
        if (changed && _rxTask is not null) SendCmdHighPriority(run: true);
    }

    /// <summary>
    /// Set the normalized Thetis-style RF filter matrix. Custom ranges and
    /// bypass policies are resolved inside <see cref="ComputeAlexWord"/> so the
    /// wire path remains the single source of Alex bit truth. Mid-key edits are
    /// deferred with the antenna relays and flushed on the next unkey edge.
    /// An explicit filter board selects the physical PA/filter layout without
    /// changing the discovered transport board; null follows discovery.
    /// </summary>
    public void SetRfFilters(RfFilterRuntimeSettings? settings, HpsdrBoardKind? filterBoardKind = null)
    {
        lock (_cmdHighPrioritySendLock) SetRfFiltersCore(settings, filterBoardKind);
    }

    private void SetRfFiltersCore(RfFilterRuntimeSettings? settings, HpsdrBoardKind? filterBoardKind)
    {
        if (_moxOn || _tuneActive)
        {
            _pendingRfFilters = settings;
            _pendingRfFilterBoardKind = filterBoardKind;
            _hasPendingRfFilters = true;
            return;
        }

        bool changed = !Equals(_rfFilters, settings) || _rfFilterBoardKind != filterBoardKind;
        _rfFilters = settings;
        _rfFilterBoardKind = filterBoardKind;
        _pendingRfFilters = null;
        _pendingRfFilterBoardKind = null;
        _hasPendingRfFilters = false;
        if (changed && CanSendCmdHighPriority) SendCmdHighPriority(run: true);
    }

    // Apply any antenna selection deferred while keyed. Called on the unkey edge
    // from SetMox/SetTune AFTER the MOX/TUNE flag clears, so the relay/filter
    // re-push happens at idle, never under power. Returns true if a re-push is
    // warranted (the caller's SendCmdHighPriority covers it).
    private bool FlushPendingAntennas()
    {
        if (_pendingTxAntenna < 0
            && _pendingRxAntenna < 0
            && _pendingRxAuxInput < 0
            && Volatile.Read(ref _pendingXvtrEnabled) < 0
            && Volatile.Read(ref _pendingOrionMkIIVariant) < 0
            && !_hasPendingRfFilters)
            return false;
        int tx = _pendingTxAntenna >= 0 ? _pendingTxAntenna : _txAntenna;
        int rx = _pendingRxAntenna >= 0 ? _pendingRxAntenna : _rxAntenna;
        int aux = _pendingRxAuxInput >= 0 ? _pendingRxAuxInput : _rxAuxInput;
        bool hasRelays = _pendingHasTxAntennaRelays >= 0 ? _pendingHasTxAntennaRelays != 0 : _hasTxAntennaRelays;
        bool mkiiSelect = _pendingMkiiBpfRxSelect >= 0 ? _pendingMkiiBpfRxSelect != 0 : _mkiiBpfRxSelect;
        int pendingXvtr = Interlocked.Exchange(ref _pendingXvtrEnabled, -1);
        bool xvtrEnabled = pendingXvtr >= 0 ? pendingXvtr != 0 : _xvtrEnabled;
        bool changed = _txAntenna != tx || _rxAntenna != rx || _rxAuxInput != aux
            || _xvtrEnabled != xvtrEnabled || _hasTxAntennaRelays != hasRelays || _mkiiBpfRxSelect != mkiiSelect;
        _txAntenna = tx;
        _rxAntenna = rx;
        _rxAuxInput = aux;
        _hasTxAntennaRelays = hasRelays;
        _mkiiBpfRxSelect = mkiiSelect;
        _xvtrEnabled = xvtrEnabled;
        UpdateXvtrOutput();
        _pendingTxAntenna = -1;
        _pendingRxAntenna = -1;
        _pendingRxAuxInput = -1;
        _pendingHasTxAntennaRelays = -1;
        _pendingMkiiBpfRxSelect = -1;
        if (_hasPendingRfFilters)
        {
            changed |= !Equals(_rfFilters, _pendingRfFilters)
                || _rfFilterBoardKind != _pendingRfFilterBoardKind;
            _rfFilters = _pendingRfFilters;
            _rfFilterBoardKind = _pendingRfFilterBoardKind;
            _pendingRfFilters = null;
            _pendingRfFilterBoardKind = null;
            _hasPendingRfFilters = false;
        }
        int pendingVariant = Interlocked.Exchange(ref _pendingOrionMkIIVariant, -1);
        if (pendingVariant >= 0)
        {
            changed |= _variant != (OrionMkIIVariant)pendingVariant;
            SetOrionMkIIVariant((OrionMkIIVariant)pendingVariant);
        }
        return changed;
    }

    private void UpdateXvtrOutput()
    {
        lock (_dleOutputsLock)
        {
            _dleOutputs = _xvtrEnabled
                ? (byte)(_dleOutputs | 0x01)
                : (byte)(_dleOutputs & ~0x01);
        }
    }

    public void SetPaEnabled(bool enabled)
    {
        _paEnabled = enabled;
        if (_rxTask is not null) SendCmdGeneral();
    }

    public void SetMox(bool on)
    {
        lock (_cmdHighPrioritySendLock)
        {
            if (Volatile.Read(ref _cmdHighPriorityStopping) != 0) return;
            bool wasActive = _moxOn || _tuneActive;
            bool willBeActive = on || _tuneActive;
            if (!wasActive && willBeActive)
                _txBpfPsLatch = ComposesPsFeedbackWire(_psFeedbackEnabled, _boardKind);
            bool stageGround = CanSendCmdHighPriority && wasActive != willBeActive
                && (_rfFilterBoardKind ?? _boardKind) == HpsdrBoardKind.OrionMkII
                && _rfFilters?.GroundBpf2OnTx != false;
            bool stageBpf = CanSendCmdHighPriority && wasActive != willBeActive
                && SupportsRx6mLnaControl && _rfFilters is { } rf
                && (rf.Adc0Tx6mLnaDisabled || rf.RxBypassOnTx || (rf.RxBypassOnPureSignal && _txBpfPsLatch == true));
            bool stageLpf = CanSendCmdHighPriority && wasActive != willBeActive
                && NeedsG2TxLpfTransition();
            try
            {
                if ((stageGround || stageBpf || stageLpf) && !wasActive)
                {
                    _transitionGroundBpf2 = stageGround;
                    _transitionTxBpf1 = stageBpf;
                    _transitionTxLpf = stageLpf;
                    SendCmdHighPriority(run: true);
                }
                if (stageGround && wasActive) _transitionGroundBpf2 = true;
                if (stageBpf && wasActive) _transitionTxBpf1 = true;
                if (stageLpf && wasActive) _transitionTxLpf = true;
                _moxOn = on;
                ResetTxIq();
                if (CanSendCmdHighPriority) PushTransmitEdge(on);
                if (!on && !_tuneActive && FlushPendingAntennas() && CanSendCmdHighPriority)
                    SendCmdHighPriority(run: true);
            }
            finally
            {
                _transitionGroundBpf2 = false;
                _transitionTxBpf1 = false;
                _transitionTxLpf = false;
                if (!_moxOn && !_tuneActive) _txBpfPsLatch = null;
            }
            if ((stageGround || stageBpf || stageLpf) && !willBeActive) SendCmdHighPriority(run: true);
        }
    }

    public void SetTune(bool on)
    {
        lock (_cmdHighPrioritySendLock)
        {
            if (Volatile.Read(ref _cmdHighPriorityStopping) != 0) return;
            bool wasActive = _moxOn || _tuneActive;
            bool willBeActive = _moxOn || on;
            if (!wasActive && willBeActive)
                _txBpfPsLatch = ComposesPsFeedbackWire(_psFeedbackEnabled, _boardKind);
            bool stageGround = CanSendCmdHighPriority && wasActive != willBeActive
                && (_rfFilterBoardKind ?? _boardKind) == HpsdrBoardKind.OrionMkII
                && _rfFilters?.GroundBpf2OnTx != false;
            bool stageBpf = CanSendCmdHighPriority && wasActive != willBeActive
                && SupportsRx6mLnaControl && _rfFilters is { } rf
                && (rf.Adc0Tx6mLnaDisabled || rf.RxBypassOnTx || (rf.RxBypassOnPureSignal && _txBpfPsLatch == true));
            bool stageLpf = CanSendCmdHighPriority && wasActive != willBeActive
                && NeedsG2TxLpfTransition();
            try
            {
                if ((stageGround || stageBpf || stageLpf) && !wasActive)
                {
                    _transitionGroundBpf2 = stageGround;
                    _transitionTxBpf1 = stageBpf;
                    _transitionTxLpf = stageLpf;
                    SendCmdHighPriority(run: true);
                }
                if (stageGround && wasActive) _transitionGroundBpf2 = true;
                if (stageBpf && wasActive) _transitionTxBpf1 = true;
                if (stageLpf && wasActive) _transitionTxLpf = true;
                _tuneActive = on;
                ResetTxIq();
                if (CanSendCmdHighPriority) PushTransmitEdge(on);
                if (!on && !_moxOn && FlushPendingAntennas() && CanSendCmdHighPriority)
                    SendCmdHighPriority(run: true);
            }
            finally
            {
                _transitionGroundBpf2 = false;
                _transitionTxBpf1 = false;
                _transitionTxLpf = false;
                if (!_moxOn && !_tuneActive) _txBpfPsLatch = null;
            }
            if ((stageGround || stageBpf || stageLpf) && !willBeActive) SendCmdHighPriority(run: true);
        }
    }

    private bool NeedsG2TxLpfTransition()
    {
        if (!SupportsRx6mLnaControl) return false;
        uint tx = LpfBits(_txDucFreqHz, _rfFilters);
        uint rx2Hz = Volatile.Read(ref _rx2Enabled) != 0 ? _rx2FreqHz : _rxFreqHz;
        return tx != LpfBits(_rxFreqHz, _rfFilters) || tx != LpfBits(rx2Hz, _rfFilters);
    }

    /// <summary>
    /// Common MOX/TUNE transmit-edge wire push. When diversity shares DDC0/1
    /// with PureSignal, or a single-ADC board uses its existing time-mux path,
    /// the receive descriptor also changes on a keyed feedback burst.
    /// Key-down sends the feedback descriptor before asserting wire PTT;
    /// key-up drops wire PTT before restoring the receive descriptor (#870).
    /// A reset request is consumed on the RX thread before accumulating new
    /// feedback, preventing blocks from spanning ownership transitions.
    /// Other configurations retain the ordinary high-priority-only edge.
    /// </summary>
    private void PushTransmitEdge(bool keyDown)
    {
        bool timeMuxEdge = _psFeedbackEnabled && (TimeMuxesPsFeedbackOnDdc0(_boardKind)
            || (Volatile.Read(ref _diversitySourceEnabled) != 0 && ReservesPsFeedbackDdcs(_boardKind)));
        if (!timeMuxEdge)
        {
            SendCmdHighPriority(run: true);
            return;
        }

        if (keyDown)
        {
            Interlocked.Exchange(ref _psBlockResetPending, 1);
            SendCmdRx();                    // arm DDC0 feedback interleave first
            SendCmdHighPriority(run: true); // then assert MOX
        }
        else
        {
            SendCmdHighPriority(run: true); // drop wire MOX first (#870)
            Interlocked.Exchange(ref _psBlockResetPending, 1);
            SendCmdRx();                    // then revert DDC0 to user RX
        }
    }

    /// <summary>
    /// Arm or disarm PureSignal feedback streaming. The exact wire behaviour is
    /// board-specific and routed through the per-board predicates — this summary
    /// describes the two families the code actually composes.
    ///
    /// DUAL-ADC family (OrionMkII / Saturn / G2, <see cref="ReservesPsFeedbackDdcs"/>):
    ///   - <c>SendCmdRx</c> enables the dedicated DDC0+DDC1 feedback pair
    ///     alongside the user-visible RX on DDC2 and sets byte 1363 = 0x02 so the
    ///     radio streams paired DDC0/DDC1 IQ on port 1035.
    ///   - <c>SendCmdHighPriority</c> sets <c>ALEX_PS_BIT</c> and, during xmit,
    ///     mirrors the DDC0/DDC1 phase words to the TX-DUC frequency
    ///     (<see cref="ComposesPsFeedbackWire"/> is true).
    ///
    /// SINGLE-ADC time-mux family (ANAN-G2E / HermesC10 and ANAN-10E / HermesII,
    /// <see cref="TimeMuxesPsFeedbackOnDdc0"/>): the HermesC10 gateware forms the
    /// feedback pair INSIDE DDC0's packer, so the path is materially different
    /// from Orion and this method does NOT compose the Orion layout for it:
    ///   - <c>SendCmdRx</c> arms DDC0 ONLY — no DDC1 enable. The coupler
    ///     (rx_I[0] = temp_ADC) is interleaved with the hardwired internal TX-DAC
    ///     reference (rx_I[NR] = temp_DACD) coupler-first / reference-second by
    ///     the Rx0 FIFO controller under byte 1363 = 0x02 (SyncRx[0][1];
    ///     Hermes.v:717-720, Rx_specific_C&amp;C.v:181). The descriptor is armed
    ///     only during a TX burst (via <c>PushTransmitEdge</c>) and DDC0 reverts
    ///     to the operator's RX at rest.
    ///   - There is explicitly NO <c>ALEX_PS_BIT</c> and NO DDC0/DDC1 phase
    ///     mirror — that scheme is Orion-only and
    ///     <see cref="ComposesPsFeedbackWire"/>(HermesC10) is false.
    ///   - byte 59 (Angelia_atten_Tx0) is seeded to the protective floor while
    ///     armed (<see cref="SeedsTxAdcProtection"/>) so the DAC reference + PA
    ///     coupler cannot slam the single shared RX ADC at 0 dB on key-down.
    ///
    /// The packet decoder consumes the same coupler-first/reference-second paired
    /// format (6B + 6B per sample) for both families. When off the radio reverts
    /// to the standard non-PS RX layout, byte 59 is restored to the operator's
    /// prior value, and any in-flight paired packets are discarded.
    /// </summary>
    public void SetPsFeedbackEnabled(bool on)
    {
        lock (_cmdHighPrioritySendLock) SetPsFeedbackEnabledCore(on);
    }

    private void SetPsFeedbackEnabledCore(bool on)
    {
        if (_psFeedbackEnabled == on) return;
        _psFeedbackEnabled = on;
        // Reset accumulator so we don't mix old samples with new on a re-arm.
        _psBlockFill = 0;

        // Byte-59 TX-time ADC-overload protection seed (PureSignal hard rule).
        // On a single-ADC time-mux board (ANAN-10E / HermesII, gated dark by
        // Hermes10ePsTimeMuxOnAir) the TX-DAC reference + PA coupler land on the
        // one RX ADC during a key-down; byte 59 (Angelia_atten_Tx0) is the
        // gateware's TX-time attenuator for that ADC (Hermes.v:1483
        // `atten0 = FPGA_PTT ? atten0_on_Tx : Attenuator0`,
        // Tx_specific_C&C.v:182-183). Because ComposesPsFeedbackWire(HermesII) is
        // deliberately false, ComposeCmdTxBuffer takes the non-PS branch and
        // emits p[57]=p[58]=p[59]=_txStepAttnDb — so seeding _txStepAttnDb to the
        // protective floor while armed pushes byte 59 protective, and restoring
        // the operator's prior value on disarm returns the wire to normal. The
        // seed/restore is the ONLY non-byte-identical effect, and it is reached
        // only when SeedsTxAdcProtection is true. As of v0.10.8 (#960) that
        // covers BOTH single-shared-ADC boards — the 10E (HermesII) and the G2E
        // (HermesC10) — so each seeds the protective floor on a keyed PS burst.
        // Every other board, and either board with its kill-switch forced false,
        // takes the historical path untouched (the dual-ADC G2/OrionMkII never
        // qualifies, so its wire is provably unchanged).
        // HermesC10 (ANAN-G2E) honours a deliberately-set attenuation: once
        // the operator, the auto-attenuate dance, or the connect-time restore
        // of a persisted value has written the byte, the arm-time seed must
        // NOT slam it back to 31 dB. That force-override was the P2 field
        // deadlock on self-protecting external taps (#960/#1248): 31 dB on an
        // already-padded tap starves calcc below its fit floor, and the dance
        // only walks after a fit — so PS could never converge. Thetis keeps
        // the per-band stored value sticky (31 is only the fresh default,
        // console.cs:1748) and piHPSDR writes the persisted operator value;
        // this matches both single-ADC time-mux boards.
        bool honorExplicit = HonorsExplicitTxAdcProtection(_boardKind) && _txAttnExplicitlySet;
        bool seededTxAttn = false;
        if (SeedsTxAdcProtection(_boardKind) && !honorExplicit)
        {
            if (on)
            {
                _txAttnBeforePsSeed = _txStepAttnDb;
                if (_txStepAttnDb != PsTxAdcProtectFloorDb)
                {
                    _txStepAttnDb = PsTxAdcProtectFloorDb;
                    seededTxAttn = true;
                }
            }
            else if (_txAttnBeforePsSeed is byte restore)
            {
                if (_txStepAttnDb != restore)
                {
                    _txStepAttnDb = restore;
                    seededTxAttn = true;
                }
                _txAttnBeforePsSeed = null;
            }
        }

        if (_rxTask is not null)
        {
            // Re-emit RX-spec (DDC enables / sync bit) and HighPriority (PS
            // bit / DDC0/1 phase) so the radio honours the new state on the
            // very next sample window.
            SendCmdRx();
            // Push the seeded/restored byte 59 — only when the seed actually
            // moved the value, so non-10E (and flag-false) arms emit no extra
            // CmdTx and stay byte-identical to today.
            if (seededTxAttn) SendCmdTx();
            SendCmdHighPriority(run: true);
        }
    }

    /// <summary>
    /// Choose between Internal feedback coupler and External (Bypass)
    /// feedback antenna. Drives <c>ALEX_RX_ANTENNA_BYPASS</c> in alex0
    /// during xmit + PS armed (pihpsdr new_protocol.c:1284-1296). No
    /// effect on RxSpecific / TxSpecific buffers.
    /// </summary>
    public void SetPsFeedbackSource(bool external)
    {
        if (_psFeedbackExternal == external) return;
        _psFeedbackExternal = external;
        if (_rxTask is not null) SendCmdHighPriority(run: true);
    }

    public ChannelReader<PsFeedbackFrame> PsFeedbackFrames => _psFeedbackFrames.Reader;

    /// <summary>
    /// Push a block of interleaved float IQ (−1..+1) into the TX-DUC stream.
    /// The block is buffered; when the accumulator reaches 240 complex
    /// samples a 1444-byte P2 packet is sent to port 1029 (pihpsdr
    /// new_protocol.c:1909-1942 — new_protocol_txiq_thread). Caller owns the
    /// input buffer; we copy. Samples are scaled by pihpsdr's ggain=0.896
    /// (transmitter.c:1761) to compensate for the end-of-chain FIR gain and
    /// then quantized to signed 24-bit BE.
    /// </summary>
    public void ConfigureTxIqSafetyGate(Func<long, bool> gate) =>
        _txIqSafetyGate = gate ?? throw new ArgumentNullException(nameof(gate));

    public void SendTxIq(ReadOnlySpan<float> iqInterleaved) => SendTxIq(iqInterleaved, safetyRevision: 1);

    public void SendTxIq(ReadOnlySpan<float> iqInterleaved, long safetyRevision)
    {
        if (DatagramSinkForTesting is null && (_sock is null || _rxTask is null)) return;
        if (safetyRevision <= 0 || !(_txIqSafetyGate?.Invoke(safetyRevision) ?? true)) return;
        if ((iqInterleaved.Length & 1) != 0)
            throw new ArgumentException("interleaved length must be even (I,Q pairs)", nameof(iqInterleaved));

        Interlocked.Add(ref _txIqInputComplexSamples, iqInterleaved.Length / 2);
        lock (_txIqGate)
        {
            if (_txIqScratchCount > 0 && _txIqScratchRevision != safetyRevision)
                _txIqScratchCount = 0;
            _txIqScratchRevision = safetyRevision;
            int idx = 0;
            while (idx < iqInterleaved.Length)
            {
                int capacity = _txIqScratch.Length - _txIqScratchCount;
                int copyLen = Math.Min(capacity, iqInterleaved.Length - idx);
                iqInterleaved.Slice(idx, copyLen).CopyTo(_txIqScratch.AsSpan(_txIqScratchCount));
                _txIqScratchCount += copyLen;
                idx += copyLen;
                if (_txIqScratchCount >= _txIqScratch.Length)
                {
                    FlushTxIqLocked();
                }
            }
        }
    }

    public int FlushPendingTxIqTailPacket()
    {
        if (_sock is null || _rxTask is null) return 0;
        lock (_txIqGate)
        {
            int pendingComplexSamples = _txIqScratchCount / 2;
            if (pendingComplexSamples <= 0) return 0;

            Array.Clear(_txIqScratch, _txIqScratchCount, _txIqScratch.Length - _txIqScratchCount);
            _txIqScratchCount = _txIqScratch.Length;
            FlushTxIqLocked();
            return pendingComplexSamples;
        }
    }

    public bool WaitForTxIqQueueIdle(TimeSpan timeout)
    {
        // A short over may not fill a cadence. Tail drains explicitly release
        // startup before waiting; never hold the first syllable until unkey.
        Interlocked.Exchange(ref _txIqStartupDrainEpoch, Interlocked.Read(ref _txIqTimingEpoch));
        SignalTxIqQueue();
        long start = Stopwatch.GetTimestamp();
        long timeoutTicks = timeout <= TimeSpan.Zero
            ? 0
            : (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            var diag = TxIqDiagnosticsSnapshot();
            if (diag.ScratchComplexSamples == 0
                && diag.QueuedPackets == 0
                && Volatile.Read(ref _txIqPacketsInFlight) == 0)
                return true;
            if (timeoutTicks <= 0) return false;
            long elapsed = Stopwatch.GetTimestamp() - start;
            if (elapsed >= timeoutTicks) return false;
            Thread.Sleep(1);
        }
    }

    public void ResetTxIqForSafety() => ResetTxIq();

    /// <summary>
    /// Sends one all-zero TX-IQ packet while unkeyed and waits for its synchronous
    /// transport handoff. Legacy Protocol-2 gateware retains the TX FIFO output
    /// word when the FIFO empties and PTT only masks that word, so ending the
    /// unkeyed stream with zero prevents the previous TUNE word from reappearing
    /// on the next MOX edge. The packet is constructed here and accepts no caller
    /// IQ, so normal revision-gated TX-IQ remains closed during pre-key setup.
    /// </summary>
    internal bool PreloadZeroTxIqBeforeKeyDown()
    {
        // Socketless clients cannot put RF on the air. They are used by service
        // tests that exercise state transitions without a transport.
        if (_sock is null && _commandSinkForTesting is null) return true;

        var packet = new byte[BufLen];
        lock (_txIqGate)
        {
            WriteBeU32(packet, 0, _seqCmdTxIq++);
        }

        try
        {
            // Serialize behind any packet that passed the revision check just
            // before egress was revoked. The zero packet must be the final
            // port-1029 payload handed to the transport before wire MOX rises.
            lock (_txIqSendGate)
            {
                SendCommandPacket(packet, 1029);
                Interlocked.Increment(ref _txIqPacketsSent);
            }
            return true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            Interlocked.Increment(ref _txIqSendFailures);
            _log.LogWarning(ex, "p2.txiq pre-key zero preload failed");
            return false;
        }
    }

    private void ResetTxIq()
    {
        Interlocked.Increment(ref _txIqTimingEpoch);
        Interlocked.Exchange(ref _txIqSocketMaxTicks, 0);
        lock (_txIqGate)
        {
            _txIqScratchCount = 0;
            _txIqScratchRevision = 0;
            _txIqTimingExactTailQueued = false;
        }
        // Drain queued-but-unsent packets on BOTH transmit edges so a fresh
        // key-down starts from an empty client-side FIFO model and the radio
        // isn't fed the previous transmission's IQ when PTT re-engages.
        long drained = _txIqPacketPool.Drain(
            _txIqQueue.Reader,
            DecrementTxIqQueuedPacketsIfPositive);
        if (drained > 0)
        {
            Interlocked.Add(ref _txIqResetDrainedPackets, drained);
        }
        SignalTxIqQueue();
    }

    private void FlushTxIqLocked()
    {
        // The 0.896 trim pihpsdr applies in transmitter.c:1707-1712 is
        // CW-path-only — it compensates for the CW shaped pulse skipping
        // WDSP TXA's end-of-chain FIR. The regular TXA path (which is what
        // Zeus feeds — mic and TUN both go through TXA) takes the samples
        // unscaled (transmitter.c:1739-1754), so no pre-quantize trim here.
        var p = _txIqPacketPool.Rent();
        try
        {
            WriteBeU32(p, 0, _seqCmdTxIq++);
            int peakQuantized = 0;
            for (int i = 0; i < TxIqSamplesPerPacket; i++)
            {
                float fi = _txIqScratch[i * 2];
                float fq = _txIqScratch[i * 2 + 1];
                int vi = Int24Clamp(fi);
                int vq = Int24Clamp(fq);
                peakQuantized = Math.Max(peakQuantized, Math.Max(Math.Abs(vi), Math.Abs(vq)));
                int off = 4 + i * 6;
                p[off + 0] = (byte)((vi >> 16) & 0xff);
                p[off + 1] = (byte)((vi >> 8) & 0xff);
                p[off + 2] = (byte)(vi & 0xff);
                p[off + 3] = (byte)((vq >> 16) & 0xff);
                p[off + 4] = (byte)((vq >> 8) & 0xff);
                p[off + 5] = (byte)(vq & 0xff);
            }
            // Enqueue instead of sending inline. The sender task drains this at
            // the DAC rate so the radio's TX FIFO stays level — sending the full
            // 8-packet burst from one WDSP cycle straight to the wire overfills
            // then starves the FIFO, showing up as a pulsed carrier.
            DropStaleTxIqPacketsIfBackedUpLocked();
            var queued = new RevisionedTxIqPacket(p, _txIqScratchRevision, peakQuantized);
            // Publish the count before the packet. The sender can dequeue as
            // soon as TryWrite succeeds; incrementing afterward lets its
            // decrement observe zero and leaves a phantom queued packet that
            // makes WaitForTxIqQueueIdle time out forever.
            Interlocked.Increment(ref _txIqQueuedPackets);
            if (_txIqQueue.Writer.TryWrite(queued))
            {
                p = null!; // ownership transferred to the queue
                Interlocked.Increment(ref _txIqPacketsQueued);
                SignalTxIqQueue();
            }
            else
            {
                DecrementTxIqQueuedPacketsIfPositive();
                Interlocked.Increment(ref _txIqQueueWriteFailures);
            }
        }
        finally
        {
            _txIqPacketPool.Return(p);
        }
        _txIqScratchCount = 0;
    }

    private void DropStaleTxIqPacketsIfBackedUpLocked()
    {
        if (TxIqTimingExact)
            _txIqTimingExactTailQueued = true;
        else if (_txIqTimingExactTailQueued
                 && Volatile.Read(ref _txIqQueuedPackets) < TxIqVoiceMaxQueuedPackets)
            _txIqTimingExactTailQueued = false;

        // Applying the voice cap to an unplayed digital tail would cause the
        // exact phase jump the timing-exact cap exists to prevent.
        int maxQueuedPackets = _txIqTimingExactTailQueued
            ? TxIqTimingExactMaxQueuedPackets
            : TxIqVoiceMaxQueuedPackets;
        while (Volatile.Read(ref _txIqQueuedPackets) >= maxQueuedPackets
               && _txIqPacketPool.TryDrop(
                   _txIqQueue.Reader,
                   DecrementTxIqQueuedPacketsIfPositive))
        {
            Interlocked.Increment(ref _txIqStaleQueueDrops);
        }
    }

    /// <summary>
    /// Queued-but-unsent DUC IQ, in 48 kHz-equivalent samples (the DAC runs at
    /// 192 kHz). Excludes the paced radio-FIFO target, which is fixed.
    /// </summary>
    public int TxIqBacklogSamples48k =>
        (int)(Math.Max(0, Volatile.Read(ref _txIqQueuedPackets))
              * TxIqSamplesPerPacket * 48_000 / (long)TxDacSampleRate);

    /// <summary>Times the modeled radio TX FIFO ran dry mid-over.</summary>
    public long TxIqUnderruns => Interlocked.Read(ref _txIqUnderruns);

    private void DecrementTxIqQueuedPacketsIfPositive()
    {
        while (true)
        {
            long current = Volatile.Read(ref _txIqQueuedPackets);
            if (current <= 0) return;
            if (Interlocked.CompareExchange(ref _txIqQueuedPackets, current - 1, current) == current) return;
        }
    }

    private void SignalTxIqQueue()
    {
        lock (_txIqGate) Monitor.PulseAll(_txIqGate);
    }

    private bool WaitForTxIqPacket(CancellationToken ct)
    {
        // Direct producer wake-up keeps startup and cancellation independent
        // of ThreadPool availability, just like the steady-state sender.
        lock (_txIqGate)
        {
            while (!ct.IsCancellationRequested)
            {
                if (_txIqQueue.Reader.TryPeek(out _))
                {
                    long epoch = Interlocked.Read(ref _txIqTimingEpoch);
                    bool bypass = !_moxOn || _tuneActive || Volatile.Read(ref _cwActive)
                        || TxIqTimingExact || _txIqTimingExactTailQueued
                        || Interlocked.Read(ref _txIqStartupDrainEpoch) == epoch;
                    int waitMs = _txIqStartupBuffer.WaitMilliseconds(
                        epoch, Stopwatch.GetTimestamp(), Stopwatch.Frequency, bypass);
                    if (waitMs == 0) return true;
                    Monitor.Wait(_txIqGate, waitMs);
                    continue;
                }
                // Return to the sender to publish the short final content window
                // after unkey/reset, even though no next packet is queued.
                if (_txIqSilenceRuns.HasSamples
                    && _txIqSilenceRuns.Epoch != Interlocked.Read(ref _txIqTimingEpoch)) return true;
                if (_txIqQueue.Reader.Completion.IsCompleted) return false;
                Monitor.Wait(_txIqGate);
            }
            return false;
        }
    }

    private void TxIqSenderLoop(CancellationToken ct)
    {
        _txIqDiagnostics.Start();
        // Promote this dedicated sender to reduce scheduling contention with
        // rendering and other work. Windows matches Thetis's critical MMCSS
        // outbound priority; this does not guarantee deadlines. No await means
        // the loop never bounces to a ThreadPool
        // worker and loses the promotion mid-transmit. #559 desktop fix.
        RealtimeThreadPriority.PromoteCallingThreadToProAudio(_log, windowsCritical: true);
        using var pacingWait = TxPacingWaitFactory();
        _txIqPacingHighResolution = pacingWait.IsHighResolution;
        // Port of pihpsdr's new_protocol_txiq_thread (new_protocol.c:1909-1997).
        // Maintains a software model of the radio's TX FIFO fill level: each
        // packet adds 240 samples, wall-clock elapses drain at 192 kHz. When
        // the modeled level exceeds the target (1250 samples ≈ 6.5 ms) we hold
        // for 1 ms before sending the next packet. Below the target we send
        // as fast as the queue delivers — that's the startup ramp that fills
        // the radio's FIFO to its steady-state depth.
        var reader = _txIqQueue.Reader;
        var ep = new IPEndPoint(_radioEndpoint!.Address, 1029);
        double fifoSamples = 0.0;
        long primedEpoch = -1;
        long diagnosticEpoch = -1, diagnosticEpochStarted = 0;
        int diagnosticUnderrunEvents = 0;
        double diagnosticFirstUnderrunAgeMs = -1;
        double diagnosticUnderrunMsMax = 0;
        long lastTicks = Stopwatch.GetTimestamp();
        double ticksPerSecond = Stopwatch.Frequency;
        // 1 Hz TX-IQ rate log (mirrors P1's p1.tx.rate). The radio's DUC needs
        // 192 kHz = 800 packets/s of 240 samples. On Windows a coarse timer
        // floors Task.Delay-paced sends near ~380/s (the relay-hang symptom);
        // this line is how we confirm the timeBeginPeriod(1) fix restores 800/s.
        int rateCount = 0;
        long lastRateTicks = lastTicks;
        var sendTiming = new TxIqSendTiming();
        var silenceRuns = _txIqSilenceRuns;
        using var cancelWake = ct.UnsafeRegister(
            static state => ((Protocol2Client)state!).SignalTxIqQueue(), this);
        try
        {
            _log.LogInformation("p2.tx.pacing timer={Timer}",
                pacingWait.IsHighResolution ? "high-resolution" : "sleep");
            while (!ct.IsCancellationRequested)
            {
                long phaseStarted = Stopwatch.GetTimestamp();
                if (!WaitForTxIqPacket(ct)) break;
                long phaseEpoch = Interlocked.Read(ref _txIqTimingEpoch);
                sendTiming.RecordPhase(TxIqSendTiming.Phase.Input, Stopwatch.GetTimestamp() - phaseStarted, phaseEpoch);
                if (silenceRuns.Epoch != phaseEpoch)
                {
                    if (silenceRuns.HasSamples) LogTxIqContent(silenceRuns.TakeWindow(), "end");
                    silenceRuns.Observe(phaseEpoch, (int)TxDacSampleRate, 0, false, false);
                }
                if (!reader.TryRead(out var queued)) continue;
                // Transfer the packet from queued to in-flight without an
                // observable idle gap. Tail drains must not return while the
                // sender is still pacing or synchronously writing this packet.
                Interlocked.Increment(ref _txIqPacketsInFlight);
                try
                {
                    DecrementTxIqQueuedPacketsIfPositive();
                    var packet = queued.Buffer;
                    if (packet is null)
                    {
                        Interlocked.Increment(ref _txIqSendFailures);
                        _txIqDiagnostics.TryPublish(new(TxIqDiagnosticKind.NullPacket));
                        continue;
                    }

                    try
                    {
                        // Drain by wall-clock since the previous send.
                        long now = Stopwatch.GetTimestamp();
                        if (diagnosticEpoch != phaseEpoch)
                        {
                            diagnosticEpoch = phaseEpoch;
                            diagnosticEpochStarted = now;
                            diagnosticUnderrunEvents = 0;
                            diagnosticFirstUnderrunAgeMs = -1;
                            diagnosticUnderrunMsMax = 0;
                        }
                        double elapsedSec = (now - lastTicks) / ticksPerSecond;
                        fifoSamples -= elapsedSec * TxDacSampleRate;
                        if (fifoSamples < 0.0)
                        {
                            // Emptied since a send in this same keying epoch:
                            // the radio played out everything we gave it.
                            if (primedEpoch == phaseEpoch)
                            {
                                Interlocked.Increment(ref _txIqUnderruns);
                                diagnosticUnderrunEvents++;
                                double deficitMs = -fifoSamples * 1000 / TxDacSampleRate;
                                diagnosticUnderrunMsMax = Math.Max(diagnosticUnderrunMsMax, deficitMs);
                                if (diagnosticFirstUnderrunAgeMs < 0)
                                    diagnosticFirstUnderrunAgeMs = (now - diagnosticEpochStarted) * 1000 / ticksPerSecond;
                            }
                            fifoSamples = 0.0;
                        }
                        lastTicks = now;

                        // Above the modeled FIFO target, request a 1 ms wait.
                        // Its nominal duration fits the 6.5 ms target headroom,
                        // but scheduler delays can exceed it and cause underruns.
                        // Windows uses a high-resolution waitable timer so this
                        // stays ~1 ms after Windows 11 withdraws timeBeginPeriod
                        // (issue #3401); other platforms keep Thread.Sleep(1).
                        if (fifoSamples > TxFifoTargetSamples)
                        {
                            phaseStarted = Stopwatch.GetTimestamp();
                            pacingWait.WaitOneMillisecond();
                            sendTiming.RecordPhase(TxIqSendTiming.Phase.Pacing, Stopwatch.GetTimestamp() - phaseStarted, phaseEpoch);
                            if (ct.IsCancellationRequested) break;
                            now = Stopwatch.GetTimestamp();
                            elapsedSec = (now - lastTicks) / ticksPerSecond;
                            fifoSamples -= elapsedSec * TxDacSampleRate;
                            if (fifoSamples < 0.0) fifoSamples = 0.0;
                            lastTicks = now;
                        }

                        bool packetSent = false;
                        long sentEpoch = phaseEpoch;
                        try
                        {
                            // Decision 12: a packet dequeued before an unkey/trip
                            // must not escape after pacing. Re-check its exact
                            // transition revision immediately before the socket.
                            phaseStarted = Stopwatch.GetTimestamp();
                            lock (_txIqSendGate)
                            {
                                sendTiming.RecordPhase(TxIqSendTiming.Phase.SendGate, Stopwatch.GetTimestamp() - phaseStarted, phaseEpoch);
                                // ArrayPool may return a larger array; send exactly the
                                // 1444-byte Protocol-2 payload, synchronously, before reuse.
                                long timingEpoch = Interlocked.Read(ref _txIqTimingEpoch);
                                phaseStarted = Stopwatch.GetTimestamp();
                                try
                                {
                                    if (!SendTxIqDatagram(packet.AsSpan(0, BufLen), ep, ref fifoSamples, queued.SafetyRevision))
                                    {
                                        Interlocked.Increment(ref _txIqSendFailures);
                                        Interlocked.Increment(ref _txIqSafetyRejected);
                                        continue;
                                    }
                                }
                                finally
                                {
                                    sendTiming.RecordPhase(TxIqSendTiming.Phase.Datagram, Stopwatch.GetTimestamp() - phaseStarted, timingEpoch);
                                }
                                sendTiming.Record(Stopwatch.GetTimestamp(), timingEpoch);
                                rateCount++;
                                primedEpoch = timingEpoch;
                                Interlocked.Increment(ref _txIqPacketsSent);
                                sentEpoch = timingEpoch;
                                packetSent = true;
                            }
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException ex)
                        {
                            RecordTxIqSendFailure(ex, Stopwatch.GetTimestamp());
                        }

                        // Only actual successful egress contributes content. Producer
                        // stale drops, rejected revisions and socket failures do not.
                        if (packetSent)
                        {
                            silenceRuns.Observe(sentEpoch, (int)TxDacSampleRate, TxIqSamplesPerPacket,
                                queued.PeakQuantized == 0, queued.PeakQuantized <= 8388); // <= 0.001 full scale
                        }

                        if (now - lastRateTicks >= ticksPerSecond)
                        {
                            // Diagnostics must NEVER take down the TX-IQ sender — the
                            // outer catch exits the loop on any exception, so a bad log
                            // call here silently stops all TX. (It did: ChannelReader.Count
                            // throws NotSupportedException on an unbounded channel, which
                            // killed the sender 24ms into key-down — no TX output at all.)
                            try
                            {
                                Volatile.Write(ref _txIqLastPacketsPerSecond, rateCount);
                                Interlocked.Exchange(ref _txIqLastFifoModelSamples, (long)Math.Round(fifoSamples));
                                var sampleUtc = DateTimeOffset.UtcNow;
                                Interlocked.Exchange(ref _txIqLastRateUtcTicks, sampleUtc.UtcTicks);
                                var timing = sendTiming.TakeWindow();
                                var phases = sendTiming.TakePhases();
                                var unaccounted = sendTiming.TakeUnaccounted();
                                var gcCorrelation = sendTiming.TakeGcCorrelation();
                                long socketUs = TxIqSendTiming.Microseconds(Interlocked.Exchange(ref _txIqSocketMaxTicks, 0));
                                _txIqDiagnostics.TryPublish(new(TxIqDiagnosticKind.Rate,
                                    Rate: new(rateCount, fifoSamples, Interlocked.Read(ref _txIqSendFailures),
                                    _txIqSuppressedSendWarnings, 0L,
                                    Interlocked.Read(ref _txIqNotWritable), Interlocked.Read(ref _txIqSocketErrors),
                                    Interlocked.Read(ref _txIqSafetyRejected), Interlocked.Read(ref _txIqStaleQueueDrops),
                                    timing.MaxGapUs, timing.GapsOver10Ms,
                                    phases.InputUs, phases.PacingUs, phases.SendGateUs, phases.DatagramUs, socketUs,
                                    unaccounted.MaxUnaccountedUs, unaccounted.UnaccountedAtMaxGapUs,
                                    phaseEpoch, (now - diagnosticEpochStarted) * 1000 / ticksPerSecond,
                                    diagnosticUnderrunEvents, diagnosticUnderrunMsMax, diagnosticFirstUnderrunAgeMs,
                                    gcCorrelation.GcPauseDeltaUsAtMaxGap, sampleUtc)));
                                LogTxIqContent(silenceRuns.TakeWindow(), "window");
                                diagnosticUnderrunEvents = 0;
                                diagnosticUnderrunMsMax = 0;
                            }
                            catch { /* never let a diagnostic kill TX */ }
                            rateCount = 0;
                            lastRateTicks = now;
                        }
                    }
                    finally
                    {
                        _txIqPacketPool.Return(packet);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _txIqPacketsInFlight);
                }
            }
        }
        catch (Exception ex)
        {
            _txIqDiagnostics.TryPublish(new(TxIqDiagnosticKind.SenderError, Error: ex));
        }
        finally
        {
            if (silenceRuns.HasSamples) LogTxIqContent(silenceRuns.TakeWindow(), "end");
        }
    }

    private void LogTxIqContent(TxIqSilenceRuns.Window content, string phase) =>
        _txIqDiagnostics.TryPublish(new(TxIqDiagnosticKind.Content, Content: content, End: phase == "end"));

    private void WriteTxIqContent(TxIqSilenceRuns.Window content, string phase)
    {
        try
        {
            _log.LogInformation(
                "p2.tx.content phase={Phase} epoch={Epoch} samples={Samples} zeroSamples={Zeros} quietSamples={Quiet} sampleTimeMs={TimeMs:F2} currentZeroMs={ZeroMs:F2} maxZeroMs={ZeroMaxMs:F2} currentQuietMs={QuietMs:F2} maxQuietMs={QuietMaxMs:F2} initialQuietMs={InitialMs:F2} quietResumptionsGe50ms={Resumed} quietThreshold=0.001",
                phase, content.Epoch, content.Samples, content.ZeroSamples, content.QuietSamples,
                content.SampleTimeMs, content.CurrentZeroMs, content.MaxZeroMs,
                content.CurrentQuietMs, content.MaxQuietMs, content.InitialQuietMs,
                content.QuietResumptionsOver50Ms);
        }
        catch { /* never let a diagnostic kill TX */ }
    }

    internal void DrainTxIqDiagnosticsForTesting() => _txIqDiagnostics.Drain();

    internal void EmitTxIqRateDiagnosticForTesting(
        int pps, int gapsOver10Ms, long pacingUsMax, long sendGapUsMax, long staleDrops, long epoch)
    {
        WriteTxIqDiagnostic(new(TxIqDiagnosticKind.Rate, Rate: new(
            Pps: pps,
            Fifo: 0,
            Failures: 0,
            Suppressed: 0,
            GateBusy: 0,
            NotWritable: 0,
            SocketErrors: 0,
            SafetyRejected: 0,
            StaleDrops: staleDrops,
            GapUs: sendGapUsMax,
            Gaps: gapsOver10Ms,
            InputUs: 0,
            PacingUs: pacingUsMax,
            SendGateUs: 0,
            DatagramUs: 0,
            SocketUs: 0,
            UnaccountedUs: 0,
            UnaccountedAtMaxGapUs: 0,
            Epoch: epoch,
            AgeMs: 0,
            Underruns: 0,
            EmptyMs: 0,
            FirstAgeMs: 0,
            GcPauseDeltaUs: 0,
            SampleUtc: default)));
    }

    private enum TxIqDiagnosticKind { Rate, Content, NullPacket, SendFailure, SenderError }
    private readonly record struct TxIqDiagnostic(TxIqDiagnosticKind Kind,
        TxIqRate Rate = default, TxIqSilenceRuns.Window Content = default,
        bool End = false, Exception? Error = null, long Suppressed = 0, long Failures = 0);
    private readonly record struct TxIqRate(
        int Pps,
        double Fifo,
        long Failures,
        long Suppressed,
        long GateBusy,
        long NotWritable,
        long SocketErrors,
        long SafetyRejected,
        long StaleDrops,
        long GapUs,
        int Gaps,
        long InputUs,
        long PacingUs,
        long SendGateUs,
        long DatagramUs,
        long SocketUs,
        long UnaccountedUs,
        long UnaccountedAtMaxGapUs,
        long Epoch,
        double AgeMs,
        int Underruns,
        double EmptyMs,
        double FirstAgeMs,
        long GcPauseDeltaUs,
        DateTimeOffset SampleUtc);

    private void WriteTxIqDiagnostic(TxIqDiagnostic diagnostic)
    {
        switch (diagnostic.Kind)
        {
            case TxIqDiagnosticKind.Rate:
                var rate = diagnostic.Rate;
                _log.LogInformation("p2.tx.rate pkts/s={Pps} fifoModel={Fifo:F0} totalFailures={Failures} suppressedWarnings={Suppressed} txGateBusy={GateBusy} txNotWritable={NotWritable} txSocketErrors={SocketErrors} safetyRejected={SafetyRejected} staleQueueDrops={StaleDrops} sendGapUsMax={GapUs} gapsGt10ms={Gaps} inputWaitUsMax={InputUs} pacingUsMax={PacingUs} sendGateUsMax={SendGateUs} datagramUsMax={DatagramUs} socketUsMax={SocketUs} unaccountedUsMax={UnaccountedUs} unaccountedAtMaxGapUs={UnaccountedAtMaxGapUs} epoch={Epoch} txAgeMs={AgeMs:F0} modeledUnderruns={Underruns} modeledEmptyMsMax={EmptyMs:F2} firstModeledUnderrunAgeMs={FirstAgeMs:F2} gcPauseCounterDeltaAtMaxGapUs={GcPauseDeltaUs} sampleUtc={SampleUtc:O}",
                    rate.Pps, rate.Fifo, rate.Failures, rate.Suppressed, rate.GateBusy, rate.NotWritable, rate.SocketErrors, rate.SafetyRejected, rate.StaleDrops, rate.GapUs, rate.Gaps, rate.InputUs, rate.PacingUs, rate.SendGateUs, rate.DatagramUs, rate.SocketUs, rate.UnaccountedUs, rate.UnaccountedAtMaxGapUs, rate.Epoch, rate.AgeMs, rate.Underruns, rate.EmptyMs, rate.FirstAgeMs, rate.GcPauseDeltaUs, rate.SampleUtc);
                if (TxPacingHealth.IsDegraded(rate.Gaps, rate.PacingUs)
                    && TxPacingHealth.ShouldWarn(Stopwatch.GetTimestamp(), _txIqPacingDegradedLastWarnTicks))
                {
                    _txIqPacingDegradedLastWarnTicks = Stopwatch.GetTimestamp();
                    _log.LogWarning(
                        "p2.tx.pacing.degraded pkts/s={Pps} gapsGt10ms={Gaps} pacingUsMax={PacingUs} sendGapUsMax={GapUs} staleQueueDrops={StaleDrops} epoch={Epoch} timer={Timer}",
                        rate.Pps, rate.Gaps, rate.PacingUs, rate.GapUs, rate.StaleDrops, rate.Epoch,
                        _txIqPacingHighResolution ? "high-resolution" : "sleep");
                }
                break;
            case TxIqDiagnosticKind.Content:
                WriteTxIqContent(diagnostic.Content, diagnostic.End ? "end" : "window");
                break;
            case TxIqDiagnosticKind.NullPacket:
                _log.LogWarning("p2.txiq dropped null packet");
                break;
            case TxIqDiagnosticKind.SendFailure:
                _log.LogWarning(diagnostic.Error,
                    "p2.txiq send failed error={Error} suppressed={Suppressed} totalFailures={Failures}",
                    (diagnostic.Error as SocketException)?.SocketErrorCode, diagnostic.Suppressed, diagnostic.Failures);
                break;
            case TxIqDiagnosticKind.SenderError:
                _log.LogWarning(diagnostic.Error, "p2.txiq sender exited with error");
                break;
        }
    }

    internal static int Int24Clamp(float v)
    {
        if (!float.IsFinite(v)) return 0;
        if (v >  1.0f) v =  1.0f;
        if (v < -1.0f) v = -1.0f;
        // 8_388_607 = 2^23 - 1. Using the ceiling (8_388_608) would map +1.0
        // to a value that, when sign-extended on the far side, wraps to
        // −8_388_608 — a full-scale negative spike on the loudest sample.
        return (int)MathF.Round(v * 8_388_607.0f);
    }

    internal void RecordTxIqSendFailure(SocketException error, long timestamp)
    {
        long failures = Interlocked.Increment(ref _txIqSendFailures);
        if (error.SocketErrorCode is SocketError.WouldBlock or SocketError.NoBufferSpaceAvailable or SocketError.TimedOut)
            return;
        // Apply the gate before invoking the logger: formatting an exception
        // and flushing it to disk at 800 packets/s can prolong a NIC fault.
        if (_txIqSendWarningLogged
            && timestamp - _txIqLastSendWarningTimestamp < Stopwatch.Frequency)
        {
            _txIqPendingSendWarnings++;
            _txIqSuppressedSendWarnings++;
            return;
        }
        _txIqSendWarningLogged = true;
        _txIqLastSendWarningTimestamp = timestamp;
        long suppressed = _txIqPendingSendWarnings;
        _txIqPendingSendWarnings = 0;
        _txIqDiagnostics.TryPublish(new(TxIqDiagnosticKind.SendFailure, Error: error,
            Suppressed: suppressed, Failures: failures));
    }

    internal bool SendTxIqDatagram(ReadOnlySpan<byte> packet, IPEndPoint endpoint, ref double fifoSamples,
        long safetyRevision = 0)
    {
        // TX IQ bypasses command serialization so a descheduled control sender
        // cannot empty the radio FIFO. Retry only actual socket backpressure.
        long retryDeadline = 0;
        SpinWait retryWait = default;
        while (true)
        {
            if (!(_txIqSafetyGate?.Invoke(safetyRevision) ?? true)) return false;
            try
            {
                SendDatagram(packet, endpoint, requireImmediate: true);
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is
                SocketError.WouldBlock or SocketError.NoBufferSpaceAvailable)
            {
                long now = Stopwatch.GetTimestamp();
                if (retryDeadline == 0)
                    retryDeadline = now + Stopwatch.Frequency / 500; // 2 ms
                else if (now >= retryDeadline)
                    throw;
            }
            retryWait.SpinOnce(sleep1Threshold: -1);
        }
        // Failed sends leave the radio FIFO unchanged. Counting dropped
        // packets would delay recovery while waiting on imaginary samples.
        fifoSamples += TxIqSamplesPerPacket;
        return true;
    }

    private void SendCmdGeneral()
    {
        var p = new byte[60];
        WriteBeU32(p, 0, _seqCmdGeneral++);
        p[4] = 0x00;
        WriteBeU16(p, 5, 1025);
        WriteBeU16(p, 7, 1026);
        WriteBeU16(p, 9, 1027);
        WriteBeU16(p, 11, 1025);
        WriteBeU16(p, 13, 1028);
        WriteBeU16(p, 15, 1029);
        WriteBeU16(p, 17, 1035);
        WriteBeU16(p, 19, 1026);
        WriteBeU16(p, 21, WidebandDataPortBase);
        ComposeWidebandGeneralConfig(p, _widebandDisplayEnabled, _boardKind, _variant);
        // Matches pihpsdr new_protocol_general for ORION2/SATURN hardware.
        //
        // [37] = 0x08: pihpsdr writes this on ORION2/SATURN. The upstream
        // HDL `General_CC.v:136-140` (Hermes Protocol-2 v10.7 and
        // Orion_MkII v2.2.10) only decodes `cmd_data[0]` at byte 37
        // (Time_stamp/VITA_49/VNA — all driven from the same bit). Bit 3
        // is NOT read by `General_CC.v`, and the radio is already in
        // phase-word mode by default — `Hermes.v` / `Orion.v` wire the
        // host-supplied 32-bit phase word straight into the receiver
        // mixers (see `C122_phase_word` in Hermes.v line 1135 and 1284).
        // Kept at 0x08 for parity with pihpsdr; no observable effect on
        // this gateware revision. Issue #416.
        //
        // [38] = 0x01: hardware-timer enable (`HW_timer_enable`, decoded
        // at `General_CC.v:141`).
        p[37] = 0x08;
        p[38] = 0x01;
        // [58] bit 0 = PA enable (piHPSDR `new_protocol.c:658-677`; Thetis
        // `network.c` SendGeneral). The old hard-coded 0x01 became the
        // default; PaSettingsStore now owns the bit.
        p[58] = (byte)(_paEnabled ? 0x01 : 0x00);
        p[59] = 0x03;
        SendCommandPacket(p, 1024);
    }

    private void SendCommandPacket(byte[] packet, int destinationPort)
    {
        if (Volatile.Read(ref _streamYielded) != 0) return;
        var testSink = _commandSinkForTesting;
        if (testSink is not null)
            testSink(destinationPort, packet);
        else
            SendDatagram(packet, new IPEndPoint(_radioEndpoint!.Address, destinationPort));
    }

    internal static void ComposeWidebandGeneralConfig(
        Span<byte> packet,
        bool enabled,
        HpsdrBoardKind board,
        OrionMkIIVariant variant = OrionMkIIVariant.G2)
    {
        if (packet.Length < 29)
            throw new ArgumentException("Protocol-2 general packet must contain bytes 23 through 28.", nameof(packet));

        var geometry = WidebandGeometryFor(board, variant);
        packet[23] = enabled ? (byte)0x01 : (byte)0x00;
        BinaryPrimitives.WriteUInt16BigEndian(packet[24..], checked((ushort)geometry.SamplesPerPacket));
        packet[26] = 16;
        packet[27] = enabled ? checked((byte)geometry.UpdateRateMs) : (byte)0;
        packet[28] = checked((byte)geometry.PacketsPerFrame);
    }

    // macOS IP_BOUND_IF socket-option name. Defined in `netinet/in.h` as 25;
    // not exposed as a named constant in .NET so we declare it here.
    // Behavior: forces traffic on this socket to egress a specific interface
    // by ifindex, bypassing the routing table's interface selection.
    private const int IP_BOUND_IF = 25;

    /// <summary>
    /// Best-effort macOS ARP-priming workaround. Sends a single zero-byte
    /// UDP datagram to the radio's port 1024 bound (via IP_BOUND_IF) to the
    /// interface the kernel chose for the radio's IP. The kernel resolves
    /// ARP as a side effect so subsequent real packets ship promptly instead
    /// of racing the first SendTo. Mirrors deskhpsdr's <c>p2_prime_route()</c>
    /// at <c>src/new_protocol.c:453-474</c>.
    ///
    /// Caller is the only authority on platform gating — this helper assumes
    /// it's being invoked on macOS already. Every failure path is swallowed
    /// and logged; the priming is opportunistic, never load-bearing for the
    /// connect succeeding.
    /// </summary>
    internal static void PrimeMacOSUdpRoute(IPAddress radioIp, ILogger log)
    {
        try
        {
            // Step 1: ask the kernel which local IP it would use to reach
            // the radio. UDP Connect doesn't generate any traffic — it only
            // installs a "default destination" in the socket and resolves
            // the route — so LocalEndPoint after Connect is the local IP
            // the kernel routes through.
            int ifIndex;
            using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                probe.Connect(new IPEndPoint(radioIp, 1024));
                var localIp = (probe.LocalEndPoint as IPEndPoint)?.Address;
                if (localIp is null)
                {
                    log.LogDebug("p2.prime.macos no localIp for radio={Radio}", radioIp);
                    return;
                }
                ifIndex = FindInterfaceIndexForLocalAddress(localIp);
                if (ifIndex <= 0)
                {
                    log.LogDebug("p2.prime.macos no interface for local={Local} radio={Radio}", localIp, radioIp);
                    return;
                }
            }

            // Step 2: open a fresh UDP socket, bind it to that interface
            // index, and send a single byte to port 1024 on the radio. The
            // datagram is intentionally garbage — port 1024 (CmdGeneral
            // from-host) is one the radio's protocol layer ignores on a
            // payload it can't parse, but the link-layer ARP exchange that
            // *gets* it there is the whole point.
            using var prime = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var ifIndexBytes = BitConverter.GetBytes(ifIndex);
            prime.SetRawSocketOption(
                optionLevel: (int)SocketOptionLevel.IP,
                optionName: IP_BOUND_IF,
                optionValue: ifIndexBytes);
            prime.SendTo(new byte[] { 0 }, new IPEndPoint(radioIp, 1024));
            log.LogInformation("p2.prime.macos sent radio={Radio} ifIndex={Ix}", radioIp, ifIndex);
        }
        catch (Exception ex)
        {
            // ARP priming is opportunistic; the regular SendCmdGeneral that
            // follows will resolve ARP eventually. Don't fail the connect
            // over a priming hiccup.
            log.LogDebug(ex, "p2.prime.macos failed radio={Radio}", radioIp);
        }
    }

    /// <summary>
    /// Look up the OS interface index for the NIC that owns
    /// <paramref name="localAddr"/>. Returns 0 if no match — the priming
    /// caller treats that as "skip priming and continue."
    /// </summary>
    internal static int FindInterfaceIndexForLocalAddress(IPAddress localAddr)
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            var props = nic.GetIPProperties();
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.Equals(localAddr))
                {
                    var ipv4 = props.GetIPv4Properties();
                    return ipv4?.Index ?? 0;
                }
            }
        }
        return 0;
    }

    // Windows surfaces ICMP port-unreachable as SocketError 10054 on the next recv.
    // Disabling it at the ioctl level keeps the socket clean; the ConnectionReset
    // catch in RxLoop is a belt-and-suspenders fallback if the ioctl is unavailable.
    private const int SIO_UDP_CONNRESET = -1744830452; // 0x9800000C

    internal static void DisableUdpConnReset(Socket s)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { s.IOControl(SIO_UDP_CONNRESET, new byte[4], null); }
        catch (SocketException) { /* best effort — some Windows editions block the ioctl */ }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadIpv4SourcePort(SocketAddress sockAddr, out int srcPort)
    {
        srcPort = 0;
        if (sockAddr.Size < 4 || sockAddr.Family != AddressFamily.InterNetwork)
            return false;

        srcPort = (sockAddr[2] << 8) | sockAddr[3];
        return true;
    }

    private async Task<(LocalAddressSelection Selection, int ProbedCandidateCount)> SelectLocalAddressForRemoteAsync(
        IPAddress radioIp,
        CancellationToken ct)
    {
        var candidates = EnumerateLocalIpv4Addresses().ToArray();
        var routeProbeAddress = ProbeLocalAddressForRemote(radioIp, DiscoveryPort);
        var matches = NetworkAddressSelection.FindSubnetMatches(radioIp, candidates);
        var reachability = default(ReachabilityProbeResult);

        // With zero or one subnet match there is nothing to disambiguate. Keep
        // ordinary single-NIC LAN hosts on precisely the existing path: no
        // discovery packet, no added latency, and no change in selection.
        if (NetworkAddressSelection.ShouldProbeReachability(matches.Count))
        {
            reachability = await ProbeReachabilityAsync(
                radioIp,
                matches,
                routeProbeAddress,
                ct).ConfigureAwait(false);
        }

        return (
            NetworkAddressSelection.SelectLocalAddressForSubnet(
                radioIp,
                candidates,
                routeProbeAddress,
                reachability.Address),
            reachability.ProbedCandidateCount);
    }

    private async Task<ReachabilityProbeResult> ProbeReachabilityAsync(
        IPAddress radioIp,
        IReadOnlyList<LocalIpv4Address> matches,
        IPAddress? routeProbeAddress,
        CancellationToken ct)
    {
        var orderedCandidates = NetworkAddressSelection.GetReachabilityProbeCandidates(matches, int.MaxValue);
        var candidates = orderedCandidates
            .Take(NetworkAddressSelection.MaxReachabilityProbeCandidates)
            .ToArray();
        if (candidates.Length <= 1) return default;

        var droppedCandidates = orderedCandidates.Skip(candidates.Length).ToArray();
        var droppedCandidateCount = droppedCandidates.Length;
        if (droppedCandidateCount > 0)
        {
            _log.LogWarning(
                "p2.reachability.probe truncated subnetCandidates={CandidateCount} probedCandidates={ProbedCount} " +
                "droppedCandidates={DroppedCount} droppedNics={DroppedNics}",
                matches.Count,
                candidates.Length,
                droppedCandidateCount,
                FormatNicDisplays(droppedCandidates
                    .Select(LocalAddressSelection.DisplayNic)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReachabilityProbeTimeoutMs);
        var packet = RadioDiscoveryService.BuildDiscoveryPacket();
        var replies = await Task.WhenAll(candidates
            .Select(candidate => ProbeCandidateReachabilityAsync(
                radioIp,
                candidate,
                packet,
                timeout.Token)))
            .ConfigureAwait(false);
        var responders = replies.OfType<IPAddress>().ToArray();
        var reachableAddress = NetworkAddressSelection.SelectReachableAddress(
            candidates,
            responders,
            routeProbeAddress);
        if (reachableAddress is null)
        {
            _log.LogWarning(
                "p2.reachability.probe no responders candidateCount={CandidateCount} probedNics={ProbedNics}; " +
                "falling back to route answer",
                candidates.Length,
                FormatNicDisplays(candidates
                    .Select(LocalAddressSelection.DisplayNic)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()));
        }

        return new ReachabilityProbeResult(reachableAddress, candidates.Length);
    }

    private static async Task<IPAddress?> ProbeCandidateReachabilityAsync(
        IPAddress radioIp,
        LocalIpv4Address candidate,
        ReadOnlyMemory<byte> packet,
        CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            DisableUdpConnReset(socket);
            socket.Bind(new IPEndPoint(candidate.Address, 0));
            var radioEndpoint = new IPEndPoint(radioIp, DiscoveryPort);
            // Reuse discovery's retry count and gap: a freshly selected source
            // address has a cold ARP path, so the first UDP datagram may vanish.
            for (var attempt = 0; attempt < RadioDiscoveryService.SendAttempts; attempt++)
            {
                try
                {
                    await socket.SendToAsync(
                        packet,
                        SocketFlags.None,
                        radioEndpoint,
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception)
                {
                    // A failed attempt does not prevent the remaining ARP-warmup
                    // retransmissions or the established fallback ranking.
                }

                if (attempt < RadioDiscoveryService.SendAttempts - 1)
                {
                    try
                    {
                        await Task.Delay(RadioDiscoveryService.SendGap, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                }
            }

            var reply = new byte[ReachabilityReplyBufferSize];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!ct.IsCancellationRequested)
            {
                var received = await socket.ReceiveFromAsync(
                    reply,
                    SocketFlags.None,
                    any,
                    ct).ConfigureAwait(false);
                if (received.RemoteEndPoint is not IPEndPoint source ||
                    !source.Address.Equals(radioIp))
                {
                    continue;
                }

                if (ReplyParser.TryParse(
                    reply.AsSpan(0, received.ReceivedBytes),
                    source.Address,
                    out _))
                {
                    return candidate.Address;
                }
            }
        }
        catch (Exception)
        {
            // Reachability is evidence, never a gate. Any per-NIC failure,
            // timeout, or cancellation falls through to route/physical ranking.
        }

        return null;
    }

    private readonly record struct ReachabilityProbeResult(
        IPAddress? Address,
        int ProbedCandidateCount);

    // Deliberately mirrored in Protocol1Client. UDP Connect sends no traffic;
    // it asks the kernel to resolve the route and assign the source address.
    // Any platform or routing failure degrades to the established ranking.
    private IPAddress? ProbeLocalAddressForRemote(IPAddress radioIp, int port)
    {
        try
        {
            if (radioIp.AddressFamily != AddressFamily.InterNetwork)
            {
                _log.LogDebug("p2.route.probe unusable radio={Radio} reason=non-ipv4-radio", radioIp);
                return null;
            }
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(radioIp, port));
            var local = (probe.LocalEndPoint as IPEndPoint)?.Address;
            if (local is null)
            {
                _log.LogDebug("p2.route.probe unusable radio={Radio} reason=no-local-endpoint", radioIp);
                return null;
            }
            if (local.AddressFamily != AddressFamily.InterNetwork)
            {
                _log.LogDebug("p2.route.probe unusable radio={Radio} reason=non-ipv4-local", radioIp);
                return null;
            }
            if (local.Equals(IPAddress.Any))
            {
                _log.LogDebug("p2.route.probe unusable radio={Radio} reason=any-local", radioIp);
                return null;
            }
            return local;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "p2.route.probe failed radio={Radio}", radioIp);
            return null;
        }
    }

    private static string FormatNicDisplays(IReadOnlyList<string> displays) =>
        displays.Count == 0 ? "(none)" : string.Join(",", displays);

    private IEnumerable<LocalIpv4Address> EnumerateLocalIpv4Addresses()
        => SelectLocalIpv4Addresses(SnapshotNetworkInterfaces());

    private IEnumerable<NicSnapshot> SnapshotNetworkInterfaces()
    {
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex)
        {
            // Losing the whole enumeration leaves no subnet candidates, which the
            // caller cannot tell apart from "no NIC is on the radio's subnet" — it
            // silently degrades to an IPAddress.Any bind. Leave a breadcrumb.
            _log.LogDebug(ex, "p2.nic.enumerate failed");
            return Array.Empty<NicSnapshot>();
        }

        var snapshots = new List<NicSnapshot>(nics.Length);
        foreach (var nic in nics)
        {
            try
            {
                var properties = nic.GetIPProperties();

                int? ipv4InterfaceIndex = null;
                try
                {
                    ipv4InterfaceIndex = properties.GetIPv4Properties()?.Index;
                }
                catch (Exception ex)
                {
                    // Interfaces without IPv4 properties remain valid candidates;
                    // diagnostics use an explicit unknown-index placeholder.
                    _log.LogDebug(ex, "p2.nic.ipv4props unavailable nic={Nic}", SafeNicDescription(nic));
                }

                // Materialised inside the same guard as GetIPProperties: on a NIC
                // that disappears mid-enumeration (hot-unplugged USB dongle, a
                // filter driver in a bad state) address access can throw too, and
                // an escape here would fail the whole connect instead of skipping
                // one adapter.
                var addresses = new List<(IPAddress Address, IPAddress? Mask)>();
                foreach (var uni in properties.UnicastAddresses)
                    addresses.Add((uni.Address, uni.IPv4Mask));

                snapshots.Add(new NicSnapshot(
                    nic.Name,
                    nic.NetworkInterfaceType,
                    nic.OperationalStatus,
                    addresses,
                    SafeNicDescription(nic),
                    ipv4InterfaceIndex,
                    nic.Id));
            }
            catch (Exception ex)
            {
                // A skipped NIC vanishes from candidacy, and a radio-facing NIC
                // that vanishes reproduces exactly the rx-silence symptom this
                // selection exists to prevent. Never drop one silently.
                _log.LogDebug(ex, "p2.nic.skip nic={Nic}", SafeNicDescription(nic));
            }
        }

        return snapshots;
    }

    // Description access is itself part of the failing surface we are reporting
    // on, so it must never throw out of a diagnostic path.
    private static string SafeNicDescription(NetworkInterface nic)
    {
        try { return nic.Description; }
        catch (Exception) { return "(unknown adapter)"; }
    }

    // Pure projection mirrored from Protocol1Client: tunnel-typed NICs plus
    // macOS utun and Linux/Pi tun, wg, and ppp NICs reported as Unknown are
    // tagged behind physical NICs.
    internal static IEnumerable<LocalIpv4Address> SelectLocalIpv4Addresses(IEnumerable<NicSnapshot> nics)
    {
        var snapshotIndex = 0;
        foreach (var nic in nics)
        {
            snapshotIndex++;
            if (nic.Status != OperationalStatus.Up) continue;
            if (nic.Type == NetworkInterfaceType.Loopback) continue;
            var isTunnel = NetworkAddressSelection.IsTunnelInterface(nic.Name, nic.Type);
            var identity = string.IsNullOrWhiteSpace(nic.Identity)
                ? $"snapshot-{snapshotIndex}"
                : nic.Identity;
            foreach (var (address, mask) in nic.UnicastAddresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (mask is null || mask.Equals(IPAddress.Any)) continue;
                yield return new LocalIpv4Address(
                    address,
                    mask,
                    isTunnel,
                    identity,
                    nic.Description,
                    nic.Ipv4InterfaceIndex);
            }
        }
    }

    /// <summary>
    /// Per-board base DDC index for the user-visible RX. OrionMkII/Saturn/G2
    /// family reserves DDC0/DDC1 for PureSignal feedback so the operator's RX
    /// lives at DDC2. Single-ADC Hermes-class radios (Brick2 on wire byte
    /// 0x01; ANAN-10E / ANAN-100B on wire byte 0x02; ANAN-G2E / HermesC10 on
    /// wire byte 0x14) have no reserved PS feedback slots — the RX is at
    /// DDC0. Default OrionMkII preserves Zeus' historical P2 wire shape for
    /// every existing board.
    /// Reference: deskhpsdr <c>src/new_protocol.c:1692-1698</c> — only
    /// <c>NEW_DEVICE_ANGELIA / ORION / ORION2 / SATURN</c> use the
    /// <c>ddc = 2 + i</c> offset; <c>NEW_DEVICE_HERMES</c> and
    /// <c>NEW_DEVICE_HERMES2</c> both fall through to <c>ddc = i</c>.
    /// Thetis groups HermesC10 alongside Hermes/HermesII in its P2 channel
    /// setup (Console/console.cs:8610-8612) — the N1GP G2E firmware emulates
    /// a single-ADC Hermes-class device on the wire.
    /// </summary>
    public static int RxBaseDdc(HpsdrBoardKind board) => board switch
    {
        HpsdrBoardKind.Hermes    => HermesRxDdc,
        HpsdrBoardKind.HermesII  => HermesRxDdc,
        HpsdrBoardKind.HermesC10 => HermesRxDdc,
        _                        => G2RxDdc,
    };

    internal static int RxDiagDdc(HpsdrBoardKind board) => RxBaseDdc(board);

    /// <summary>
    /// True iff <b>Zeus</b> reserves the front DDC slots (DDC0/DDC1) for the
    /// PureSignal feedback pair on this board — i.e. the dual-ADC
    /// OrionMkII/Saturn/G2 family, where the user-visible RX lives at DDC2
    /// (<see cref="RxBaseDdc"/> == 2). False for the single-ADC Hermes-class
    /// radios (Hermes/0x01, HermesII/0x02, ANAN-G2E·HermesC10/0x14) where Zeus
    /// maps the operator's only RX to DDC0 (<see cref="RxBaseDdc"/> == 0).
    ///
    /// This is the single board predicate that decides whether Zeus may put PS
    /// feedback on DDC0 — both when composing the wire (compose side) and when
    /// demuxing inbound IQ (receive side). Deriving it from
    /// <see cref="RxBaseDdc"/> keeps the two sides from ever drifting: if a
    /// board's RX base is DDC0, Zeus must not also treat that DDC as a feedback
    /// slot. Issue #960 — on the single-ADC G2E the board-agnostic
    /// "DDC0 == PS feedback" assumption diverted the operator's only RX stream
    /// into the PS path the moment PS armed, killing RX audio.
    ///
    /// IMPORTANT — what this predicate does and does NOT mean: it does NOT mean
    /// the G2E hardware is incapable of PureSignal. The N1GP G2E gateware
    /// genuinely supports Orion-style PS on its single LTC2208 (Hermes.v: NR=2,
    /// no DDC2): with command byte 1363 (SyncRx[0]) set to 0x02 — the exact
    /// byte Zeus already writes to arm the Orion feedback pair — Rx_fifo_ctrl0
    /// (Hermes.v:717-720) muxes the TX-DAC reference (rx_I[NR]) and the ADC
    /// feedback (rx_I[0]) into DDC0 as the identical Orion interleaved pair, and
    /// the firmware comments record "PS works" (Hermes.v:139, ported from
    /// Angelia P2 v11.6, N1GP/Phil PS work at :174). The reason Zeus returns
    /// <c>false</c> here for the G2E is a SOFTWARE choice, not a hardware limit:
    /// because the G2E has only one ADC, arming that interleaved pair consumes
    /// DDC0 and the operator's user RX would have to relocate to DDC1
    /// (receiver_inst1, also fed from temp_ADC). Zeus does not yet implement
    /// that single-ADC relocation, so this predicate DISABLES PS on the G2E to
    /// protect RX audio — it does not make PS work. Making PS actually function
    /// on the G2E (keep writing byte 1363 = 0x02 AND move user RX to DDC1 while
    /// PS is armed) is a larger, G2E-bench-gated change tracked in #960.
    /// </summary>
    public static bool ReservesPsFeedbackDdcs(HpsdrBoardKind board)
        => RxBaseDdc(board) != 0;

    /// <summary>
    /// RX-thread dispatch decision (issue #960): should an inbound DDC0 packet
    /// (UDP src port 1035) be consumed as a PureSignal paired-feedback frame
    /// instead of a user-RX IQ frame? True only when PS feedback is armed AND
    /// the packet is on DDC0 AND the board actually reserves DDC0 for the PS
    /// feedback pair (<see cref="ReservesPsFeedbackDdcs"/>).
    ///
    /// On the dual-ADC OrionMkII/Saturn/G2 family DDC0 is a genuine reserved
    /// feedback slot (user RX lives at DDC2), so the board term is a constant
    /// <c>true</c> and this is bit-for-bit the historical
    /// <c>_psFeedbackEnabled &amp;&amp; ddcIndex == 0</c> behaviour. On the
    /// single-ADC Hermes-class boards (HermesC10/ANAN-G2E, Hermes, HermesII)
    /// Zeus maps DDC0 to the operator's only RX, so this returns <c>false</c>
    /// and the packet stays on the user-RX audio path — without the gate,
    /// arming PS diverted every RX0 packet into the feedback path and the WDSP
    /// RX0 audio channel starved (1.4M-sample underrun, dead receive).
    ///
    /// Note (#960): returning <c>false</c> on the G2E DISABLES PureSignal there
    /// to keep RX audio alive — it does NOT implement PS. The G2E gateware can
    /// do Orion-style PS on DDC0 (byte 1363 SyncRx[0]=0x02 interleave); making
    /// it work requires also relocating user RX to DDC1, a separate change.
    /// See <see cref="ReservesPsFeedbackDdcs"/>.
    /// </summary>
    /// <summary>
    /// Burn-zone interlock (PureSignal hard rule, issue #960). The G2E
    /// single-ADC time-multiplexed PS feedback path (compose + de-interleave,
    /// below) is fully wired but held DARK in production until BOTH coupled
    /// pre-conditions land with maintainer sign-off:
    ///   (A) the byte-59 (Angelia_atten_Tx0) protective seed is pushed to the
    ///       wire on connect/arm in
    ///       <c>RadioService.ApplyPsHwPeakForConnection</c>. The single shared
    ///       LTC2208's TX-time input attenuator is muxed by transmit state in
    ///       gateware — Hermes.v:1710
    ///       <c>assign atten0 = FPGA_PTT ? atten0_on_Tx : Attenuator0</c>, where
    ///       <c>atten0_on_Tx = Angelia_atten_Tx0 =</c> TxSpecific byte 59
    ///       (Tx_specific_C&amp;C.v:182-185). Zeus emits byte 59 on every
    ///       TxSpecific packet but only ever as <c>_txStepAttnDb</c>, which
    ///       defaults to 0 — it never seeds a PS-protective value there, so a
    ///       fresh G2E first key-down with PS armed would slam the PA coupler
    ///       into the one ADC at 0 dB. Seeding it touches a PS
    ///       calibration default — a PS-hard-rule change, NOT done autonomously.
    ///   (B) OK1BR bench-verifies first-key-down ADC-overload on a real G2E
    ///       (#289) — Zeus has no G2E bench.
    /// With this <c>false</c> the G2E path is byte-identical to the
    /// PS-disabled-on-single-ADC behaviour shipped in commit a7fc99b: RX audio
    /// survives, <c>ps.correcting</c> stays false. Flipping it true autonomously
    /// is forbidden — see CLAUDE.md "Hard Rules — PureSignal".
    /// </summary>
    /// <remarks>
    /// v0.10.8 (#960): ENABLED by default with KB2UKA sign-off, so single-ADC
    /// PureSignal engages on the normal PS arm for the ANAN-G2E — no separate
    /// operator switch, identical UX to any other PS board. The byte-59
    /// ADC-overload protection (<see cref="SeedsTxAdcProtection"/>) now covers
    /// HermesC10 too, so a first key-down with PS armed seeds the protective
    /// floor instead of slamming the coupler into the one ADC at 0 dB. Retained
    /// as an internal kill-switch (set false to disable) — there is NO
    /// operator-facing toggle. Experimental: validated in the virtual-radio
    /// loopback; real-G2E field validation in progress (#289).
    /// </remarks>
    internal static bool G2ePsTimeMuxOnAir = true;

    /// <summary>
    /// Burn-zone interlock (PureSignal hard rule) for the ANAN-10E
    /// (<see cref="HpsdrBoardKind.HermesII"/>) single-ADC time-multiplexed PS
    /// feedback path — the sibling of <see cref="G2ePsTimeMuxOnAir"/>, scoped to
    /// the 10E ONLY. It is held DARK (false) in production: while false the
    /// HermesII wire/behaviour is byte-identical to the PS-disabled-on-single-ADC
    /// path shipped today (RX audio survives, no feedback descriptor, no byte-59
    /// seed). Flipped true ONLY by tests / the gated loopback emulator.
    ///
    /// Firmware ground truth (the 10E is byte-for-byte the same wire as the G2E,
    /// differing only in the register name and the reference source):
    ///   - <c>anan-10e_100b/P2-gateware/Hermes_v10.3/Rx_specific_C&amp;C.v:181</c>
    ///     — command byte 1363 is the <c>Mux</c> register on the 10E
    ///     (<c>1363: Mux &lt;= udp_rx_data;</c>); the old SyncRx read is commented
    ///     out at :175-178. <c>Mux[1]</c> = the Rx1 PS select.
    ///   - <c>Hermes.v:1080-1093</c> — <c>receiver2 receiver_inst1</c> (Rx1→DDC1)
    ///     takes <c>in_data(Mux[1] ? temp_DACD : temp_ADC)</c>, slaving Rx1's
    ///     input to the TX-DAC reference when <c>Mux[1]</c> is set; rate/freq
    ///     slaved to Rx0.
    ///   - <c>Hermes.v:684-687</c> — Rx0's single FIFO controller interleaves
    ///     Sync-first (<c>rx_I[0]</c> = ADC coupler) then main
    ///     (<c>rx_I[1]</c> = DAC reference) under <c>.Sync(Mux)</c> — the exact
    ///     coupler-first / reference-second order the existing paired decoder
    ///     (<see cref="DecodePsPairForTest"/>) consumes. Host enables DDC0 ONLY.
    ///   - <c>Hermes.v:1483</c> <c>atten0 = FPGA_PTT ? atten0_on_Tx : Attenuator0</c>
    ///     with <c>Tx_specific_C&amp;C.v:182-183</c> mapping byte 59 to
    ///     <c>Angelia_atten_Tx0</c> — the TX-time ADC attenuator that protects the
    ///     one RX ADC from the DAC feedback during a key-down (the byte-59 seed).
    ///
    /// Flipping this true autonomously is forbidden — see CLAUDE.md
    /// "Hard Rules — PureSignal". The production flag flip and the final byte-59
    /// seed value (<see cref="PsTxAdcProtectFloorDb"/>) require maintainer sign-off
    /// plus 10E bench verification of first-key-down ADC overload.
    /// </summary>
    /// <remarks>
    /// v0.10.8 (#1209): ENABLED by default with KB2UKA sign-off, so single-ADC
    /// PureSignal engages on the normal PS arm for the ANAN-10E — no separate
    /// operator switch. The byte-59 ADC-overload protection
    /// (<see cref="SeedsTxAdcProtection"/>) seeds the protective floor on key-down.
    /// Retained as an internal kill-switch (set false to disable); NO
    /// operator-facing toggle. Experimental: validated in the virtual-radio
    /// loopback; real-10E field validation in progress.
    /// </remarks>
    internal static bool Hermes10ePsTimeMuxOnAir = true;

    /// <summary>
    /// Kill-switch for the plain Hermes (<see cref="HpsdrBoardKind.Hermes"/>,
    /// P2 board id 0x01: Hermes / ANAN-10 / ANAN-100 / Brick 2) single-ADC
    /// time-multiplexed PS feedback path, the sibling of
    /// <see cref="Hermes10ePsTimeMuxOnAir"/> (issue #3655, enabled by KB2UKA).
    ///
    /// Firmware ground truth (hermes/P2-gateware/Hermes_Protocol_2_v10.7, same
    /// contract in v10.3):
    ///   - <c>Rx_specific_C&amp;C.v:171</c> maps command byte 1363 to
    ///     <c>SyncRx[0]</c>; <c>Hermes.v:667-670</c> hands it to the Rx0 FIFO
    ///     controller, which emits <c>rx_I[0]</c> (Sync data, the ADC coupler)
    ///     first and <c>rx_I[1]</c> second. That is the coupler-first /
    ///     reference-second pair the existing decoder consumes.
    ///   - Unlike the 10E, nothing slaves Rx1 to the TX DAC. <c>Hermes.v:1149</c>
    ///     <c>select_input_RX[c] = C122_RxADC[c] == 8'd1 ? temp_DACD : temp_ADC</c>
    ///     and <c>receiver_inst1</c> (<c>:1180-1193</c>) keeps its own sample rate
    ///     and phase word. The host must therefore send DDC1 ADC select = 1,
    ///     DDC1 rate = DDC0 rate and DDC1 phase = TX phase for the burst
    ///     (<see cref="FeedsPsReferenceThroughDdc1"/>). Thetis does exactly this
    ///     for HERMES / ANAN10 / ANAN100: console.cs UpdateDDCs
    ///     <c>DDCEnable = DDC0; SyncEnable = DDC1; Rate[0] = Rate[1] = ps_rate;
    ///     cntrl1 = 4</c>, and network.c:936-945 points RX0 and RX1 at the TX
    ///     frequency while <c>ptt_out &amp;&amp; puresignal_run</c>.
    ///   - <c>Hermes.v:1620</c> <c>atten0 = FPGA_PTT ? atten0_on_Tx : Attenuator0</c>,
    ///     the same byte-59 TX-time ADC attenuator the 10E seeds.
    ///
    /// Validated against the virtual-radio wire tests only; Zeus has no plain
    /// Hermes or Brick 2 on a bench. Set false to disable; no operator toggle.
    /// </summary>
    internal static bool HermesPsTimeMuxOnAir = true;

    /// <summary>
    /// True iff this board's time-mux PS burst needs the host to point DDC1 at
    /// the TX DAC: ADC select 1, the feedback sample rate, and the TX phase word.
    /// Plain Hermes only (<see cref="HermesPsTimeMuxOnAir"/>). The 10E slaves Rx1
    /// in gateware through <c>Mux[1]</c> and the G2E uses a hardwired reference
    /// receiver, so both stay byte-identical.
    /// </summary>
    internal static bool FeedsPsReferenceThroughDdc1(HpsdrBoardKind board)
        => board == HpsdrBoardKind.Hermes && HermesPsTimeMuxOnAir;

    /// <summary>
    /// TX-time ADC-overload protection floor for the single-ADC time-mux PS
    /// path (the byte-59 / <c>Angelia_atten_Tx0</c> seed). On a single-ADC board
    /// the TX-DAC reference and PA coupler land on the one RX ADC during a TX
    /// burst; byte 59 attenuates that ADC's TX-time input (gateware muxes it in
    /// on <c>FPGA_PTT</c> — <c>Hermes.v:1483</c>, <c>Tx_specific_C&amp;C.v:182-183</c>).
    /// 31 dB = the maximum (safest) attenuation, seeded so a fresh first key-down
    /// with PS armed cannot slam the coupler into the ADC at 0 dB. The final
    /// production value is bench-cal pending and maintainer-gated.
    /// </summary>
    internal const byte PsTxAdcProtectFloorDb = 31;

    /// <summary>
    /// True iff Zeus must seed the byte-59 (<c>Angelia_atten_Tx0</c>) TX-time ADC
    /// attenuator to its protective floor (<see cref="PsTxAdcProtectFloorDb"/>)
    /// while PS feedback is armed on this board — the single-ADC time-mux case
    /// where the TX-DAC reference + PA coupler hit the one RX ADC on a TX burst.
    ///
    /// Covers BOTH single-ADC time-mux boards — the ANAN-10E
    /// (<see cref="HpsdrBoardKind.HermesII"/>) under
    /// <see cref="Hermes10ePsTimeMuxOnAir"/> and, as of v0.10.8 (#960) with
    /// KB2UKA sign-off, the ANAN-G2E (<see cref="HpsdrBoardKind.HermesC10"/>)
    /// under <see cref="G2ePsTimeMuxOnAir"/>. The G2E presents the identical
    /// single-shared-ADC hazard (Hermes.v:1483 `atten0 = FPGA_PTT ? atten0_on_Tx
    /// : Attenuator0`, Tx_specific_C&amp;C.v:182-183), so it seeds byte 59 to the
    /// same protective floor on key-down. Plain Hermes
    /// (<see cref="HpsdrBoardKind.Hermes"/>, #3655) has the same mux
    /// (Hermes_Protocol_2_v10.7/Hermes.v:1620) and joins under
    /// <see cref="HermesPsTimeMuxOnAir"/>. Any other board — and any of these
    /// boards with its kill-switch forced false — returns false and is
    /// byte-identical to the historical path.
    /// </summary>
    internal static bool SeedsTxAdcProtection(HpsdrBoardKind board)
        => (board == HpsdrBoardKind.HermesII && Hermes10ePsTimeMuxOnAir)
            || (board == HpsdrBoardKind.HermesC10 && G2ePsTimeMuxOnAir)
            || (board == HpsdrBoardKind.Hermes && HermesPsTimeMuxOnAir);

    internal static bool HonorsExplicitTxAdcProtection(HpsdrBoardKind board) =>
        TimeMuxesPsFeedbackOnDdc0(board);

    /// <summary>
    /// True iff this board does Orion-style PureSignal on a SINGLE ADC by
    /// time-multiplexing DDC0 (issue #960) — the N1GP ANAN-G2E / HermesC10
    /// gateware. With command byte 1363 (SyncRx[0]) bit 1 (0x02) the Rx0 FIFO
    /// controller interleaves the ADC coupler (rx_I[0] = temp_ADC, emitted
    /// FIRST) with the hardwired internal TX-DAC reference (rx_I[NR] =
    /// temp_DACD, emitted SECOND) onto DDC0 — Hermes.v:717-720 / :1229 / :1241,
    /// Rx_fifo_ctrl.v (Sync data first, then data), Rx_specific_C&amp;C.v:181
    /// maps byte 1363 -> SyncRx[0]. That coupler-first/reference-second order
    /// matches Zeus's existing paired decoder (<see cref="DecodePsPairForTest"/>:
    /// first slot -> rx, second slot -> tx), so the de-interleave is reused
    /// unchanged. Unlike the dual-ADC family (<see cref="ReservesPsFeedbackDdcs"/>)
    /// DDC0 is also the operator's only RX, so the feedback descriptor may be
    /// armed ONLY during a TX burst and DDC0 reverts to user RX at rest. Gated
    /// per board by its own burn-zone interlock so the on-air path stays dark
    /// until that board's byte-59 safety seed lands and it is bench-verified:
    ///   - <see cref="HpsdrBoardKind.HermesC10"/> (ANAN-G2E) →
    ///     <see cref="G2ePsTimeMuxOnAir"/>.
    ///   - <see cref="HpsdrBoardKind.HermesII"/> (ANAN-10E) →
    ///     <see cref="Hermes10ePsTimeMuxOnAir"/>. The 10E presents the identical
    ///     coupler-first/reference-second interleave on DDC0 via command byte
    ///     1363 — the <c>Mux</c> register on the 10E, where <c>Mux[1]</c> swings
    ///     Rx1's input to <c>temp_DACD</c> (the TX-DAC reference) — so the same
    ///     compose/decode machinery applies (anan-10e_100b/P2-gateware/
    ///     Hermes_v10.3/Hermes.v:684-687, :1080-1093, Rx_specific_C&amp;C.v:181).
    ///   - <see cref="HpsdrBoardKind.Hermes"/> (Hermes / ANAN-10 / ANAN-100 /
    ///     Brick 2) → <see cref="HermesPsTimeMuxOnAir"/> (#3655). Same Rx0 FIFO
    ///     interleave, but the host must also steer DDC1 to the TX DAC — see
    ///     <see cref="FeedsPsReferenceThroughDdc1"/>.
    /// </summary>
    public static bool TimeMuxesPsFeedbackOnDdc0(HpsdrBoardKind board)
        => board switch
        {
            HpsdrBoardKind.HermesC10 => G2ePsTimeMuxOnAir,
            HpsdrBoardKind.HermesII  => Hermes10ePsTimeMuxOnAir,
            HpsdrBoardKind.Hermes    => HermesPsTimeMuxOnAir,
            _                        => false,
        };

    /// <summary>
    /// RX-thread dispatch decision (issue #960) — should an inbound DDC0 packet
    /// (UDP src port 1035) be consumed as a PureSignal paired-feedback frame
    /// instead of a user-RX IQ frame? True when PS feedback is armed AND the
    /// packet is on DDC0 AND either:
    ///   - the board permanently reserves DDC0 for the feedback pair
    ///     (<see cref="ReservesPsFeedbackDdcs"/>, dual-ADC OrionMkII/Saturn/G2 —
    ///     <paramref name="txKeyed"/> irrelevant, the user RX is at DDC2), or
    ///   - the board time-multiplexes feedback onto DDC0
    ///     (<paramref name="timeMuxOnDdc0"/>, single-ADC G2E) AND transmit is
    ///     asserted (<paramref name="txKeyed"/> = MOX || TUNE). At rest DDC0 is
    ///     the operator's only RX, so feedback must NEVER engage off-burst.
    ///
    /// <paramref name="timeMuxOnDdc0"/> is passed explicitly (rather than read
    /// inside from <see cref="TimeMuxesPsFeedbackOnDdc0"/>) so the compose and
    /// dispatch sites share one freshly-derived value and the pure logic stays
    /// deterministically testable; production sites pass
    /// <c>TimeMuxesPsFeedbackOnDdc0(board)</c>, which is dark until the burn-zone
    /// interlock lifts.
    /// </summary>
    public static bool RoutesDdc0ToPsFeedback(
        bool psFeedbackEnabled, int ddcIndex, HpsdrBoardKind board,
        bool txKeyed, bool timeMuxOnDdc0, bool diversityEnabled = false)
        => psFeedbackEnabled && ddcIndex == 0
           && ((ReservesPsFeedbackDdcs(board) && (!diversityEnabled || txKeyed))
               || (timeMuxOnDdc0 && txKeyed));

    // Thetis shares DDC0/1 between receive diversity and keyed PS feedback.
    // The ordinary RX2 DDC remains independent in either role.
    internal static bool UsesDiversityPair(bool enabled, bool psEnabled, bool txKeyed,
        HpsdrBoardKind board, byte numAdc = 2) =>
        enabled && numAdc > 1 && ReservesPsFeedbackDdcs(board) && !(psEnabled && txKeyed);

    private bool DiversityPairActive => UsesDiversityPair(
        Volatile.Read(ref _diversitySourceEnabled) != 0, _psFeedbackEnabled,
        _moxOn || _tuneActive, _boardKind, _numAdc);

    /// <summary>
    /// Back-compat overload (dual-ADC semantics): no time-mux, not keyed. Equal
    /// to the historical
    /// <c>psFeedbackEnabled &amp;&amp; ddcIndex == 0 &amp;&amp; ReservesPsFeedbackDdcs(board)</c>
    /// for every board, so existing callers and the dual-ADC G2 path stay
    /// byte-identical.
    /// </summary>
    public static bool RoutesDdc0ToPsFeedback(
        bool psFeedbackEnabled, int ddcIndex, HpsdrBoardKind board)
        => RoutesDdc0ToPsFeedback(psFeedbackEnabled, ddcIndex, board,
            txKeyed: false, timeMuxOnDdc0: false);

    /// <summary>
    /// Wire-compose decision (issue #960), the compose-side twin of
    /// <see cref="RoutesDdc0ToPsFeedback"/>: may Zeus place PureSignal feedback
    /// bytes on ANY outbound command for this board when PS feedback is armed?
    /// True only when PS feedback is armed AND the board reserves the DDC0/DDC1
    /// feedback pair (<see cref="ReservesPsFeedbackDdcs"/>).
    ///
    /// This is the single predicate every PS wire-compose site funnels through —
    /// the RxSpecific DDC-enable/sync block, the TxSpecific PA-protection bytes
    /// (p[57..59]), and the HighPriority DDC0/DDC1 phase mirror + ALEX_PS /
    /// ALEX_RX_ANTENNA_BYPASS coupler bits. Routing them all through one board
    /// predicate keeps them consistent: on the single-ADC Hermes-class boards
    /// (incl. ANAN-G2E·HermesC10) NONE of those bytes ever reach the wire, so an
    /// "armed" PS state can no longer flip the RX front-end onto the feedback
    /// coupler (external K36 tap) during a TX burst for no benefit. On the
    /// dual-ADC OrionMkII/Saturn/G2 family this equals the bare
    /// <c>_psFeedbackEnabled</c> it replaces, so every wire command is
    /// byte-for-byte unchanged there.
    ///
    /// NB: this gates only the WIRE bytes — it does not change PS arm/disarm
    /// state, persistence, or the WDSP engine, all of which remain owned by the
    /// burn-zone PS path. On the G2E it therefore DISABLES PS (protecting RX
    /// audio); it does not implement it. See <see cref="ReservesPsFeedbackDdcs"/>.
    /// </summary>
    public static bool ComposesPsFeedbackWire(
        bool psFeedbackEnabled, HpsdrBoardKind board)
        => psFeedbackEnabled && ReservesPsFeedbackDdcs(board);

    internal static byte AdcOptionMask(byte numAdc)
    {
        // Thetis SetADCDither/SetADCRandom writes ADC0, ADC1, and ADC2
        // together, and CmdRx masks those three bits into bytes 5/6. For the
        // two-ADC G2 this preserves Thetis parity; firmware ignores any
        // non-present ADC bit.
        return numAdc == 0 ? (byte)0 : (byte)0x07;
    }

    internal static byte Rx2AdcSource(byte numAdc, HpsdrBoardKind boardKind)
    {
        // Default RX2 to RX1's ADC (ADC0 = the main receive antenna). A second
        // receiver listening on another band usually needs the same ADC to hear
        // the same antenna.
        //
        // The earlier code sourced ADC1 on dual-ADC Orion/Saturn/G2 boards on
        // the theory that ADC1 is "the RX2 input". On a G2 that is the separate
        // RX2/EXT antenna jack — empty on a normal single-antenna station, so
        // DDC3 clocked out at full rate but carried silence (verified on a live
        // G2: RX2 IQ RMS 9.6e-6 vs RX1 6.2e-4, a flat panadapter). Defaulting to
        // ADC0 makes RX2 work for the common same-antenna case. The manual
        // per-receiver ADC selector can opt RX2 back into ADC1 for true
        // diversity / a second feedline; ADC0 remains the correct default.
        _ = numAdc;
        _ = boardKind;
        return 0x00;
    }

    // Static byte composer — pure function over (seq, numAdc, sampleRateKhz,
    // psEnabled, boardKind, ADC options). Exposed internal so wire-format
    // tests don't need a live socket. SendCmdRx constructs the same bytes and
    // pushes to UDP. boardKind defaults to OrionMkII for backward compat —
    // every pre-Brick2 caller (and every pre-Brick2 test) keeps the DDC2 wire
    // shape and zero ADC option bytes.
    internal static byte[] ComposeCmdRxBuffer(
        uint seq,
        byte numAdc,
        ushort sampleRateKhz,
        bool psEnabled,
        HpsdrBoardKind boardKind = HpsdrBoardKind.OrionMkII,
        bool adcDitherEnabled = false,
        bool adcRandomEnabled = false,
        bool rx2Enabled = false,
        bool diversitySourceEnabled = false,
        bool g2eFeedbackBurst = false,
        byte rx1AdcSource = 0,
        byte? rx2AdcSource = null,
        byte? diversitySourceAdcSource = null,
        bool txKeyed = false)
    {
        var p = new byte[BufLen];
        WriteBeU32(p, 0, seq);
        p[4] = numAdc;
        byte adcMask = AdcOptionMask(numAdc);
        p[5] = adcDitherEnabled ? adcMask : (byte)0;
        p[6] = adcRandomEnabled ? adcMask : (byte)0;

        if (g2eFeedbackBurst)
        {
            // G2E single-ADC time-mux PS feedback descriptor (issue #960).
            // During a TX burst DDC0 carries the coupler(ADC)+TX-DAC-reference
            // interleave: byte 1363 = 0x02 arms the SyncRx[0][1] mux so the Rx0
            // FIFO controller interleaves rx_I[0]=temp_ADC (coupler, emitted
            // first) with rx_I[NR]=temp_DACD (the hardwired reference, emitted
            // second) — Hermes.v:717-720 / :1229 / :1241, Rx_specific_C&C.v:181.
            // ONLY DDC0 is enabled: the reference is the internal rx_I[NR]
            // receiver synced into Rx0, NOT a separate DDC, so no DDC1 enable
            // (Hermes.v Rx0_fifo_ctrl_inst .Sync_data_in_I(rx_I[0])). The user
            // RX is relinquished for the burst (we are transmitting). 192 kHz /
            // 24-bit, ADC0 — same feedback geometry the dual-ADC family uses.
            // Single-ADC only; never composed for boards that reserve the
            // DDC0/DDC1 pair. Caller gates this on
            // TimeMuxesPsFeedbackOnDdc0(board) && txKeyed, so it is dark in
            // production until the burn-zone interlock lifts.
            p[7] = 0x01;            // DDC0 enable only (no DDC1)
            p[17] = 0x00;           // DDC0 source = ADC0
            WriteBeU16(p, 18, 192); // DDC0 sample rate = 192 kHz (0x00C0 BE)
            p[22] = 24;             // DDC0 = 24-bit IQ
            p[1363] = 0x02;         // SyncRx[0][1] coupler/reference interleave
            if (FeedsPsReferenceThroughDdc1(boardKind))
            {
                // Plain Hermes (#3655): Rx1 is not slaved in gateware, so the
                // host selects the TX DAC as its input and matches its rate to
                // DDC0 (Hermes_Protocol_2_v10.7/Hermes.v:1149, :1180-1193;
                // Thetis UpdateDDCs cntrl1 = 4, Rate[1] = ps_rate). DDC1 stays
                // un-enabled: it reaches the wire only through the DDC0 sync.
                p[23] = 0x01;           // DDC1 source = TX DAC (temp_DACD)
                WriteBeU16(p, 24, 192); // DDC1 sample rate = DDC0's
                p[28] = 24;             // DDC1 = 24-bit IQ
            }
            return p;
        }

        int rxDdc = RxBaseDdc(boardKind);
        byte ddcEnable = (byte)(1 << rxDdc);

        if (psEnabled)
        {
            // This branch composes ONLY the dual-ADC Orion-style layout: the
            // dedicated DDC0+DDC1 feedback pair (byte 1363 sync) alongside the
            // user RX on DDC2, for boards where Zeus reserves the front DDCs for
            // feedback — the OrionMkII/Saturn/G2 family (ReservesPsFeedbackDdcs).
            //
            // The single-ADC Hermes-class radios (Hermes/0x01, HermesII/0x02,
            // HermesC10/0x14) do NOT take this branch — DDC0 is the operator's
            // only RX, so the Orion pair layout does not apply. This is NOT "PS
            // off" for the G2E/10E: as of v0.10.8 (#960) those boards perform
            // Orion-style PS by TIME-MUXING the feedback pair onto DDC0 during a
            // TX burst via the separate g2eFeedbackBurst descriptor above (byte
            // 1363 = 0x02 coupler/reference interleave, DDC0-only), gated by
            // TimeMuxesPsFeedbackOnDdc0 + txKeyed. Do NOT "restore" a disable
            // here or add the reserve-DDC layout for the G2E — that would break
            // the shipped single-ADC time-mux path and mis-route DDC0.
            // ReservesPsFeedbackDdcs is the same board set as the old explicit
            // `!= Hermes && != HermesII && != HermesC10` test (issue #960).
            if (ReservesPsFeedbackDdcs(boardKind))
            {
                ddcEnable |= 0x01;
                p[17] = 0x00;
                WriteBeU16(p, 18, 192);
                p[22] = 24;
                p[23] = numAdc;
                WriteBeU16(p, 24, 192);
                p[28] = 24;
                p[1363] = 0x02;
            }
        }

        // Second receiver (RX2): enable its own DDC (RxBaseDdc + 1) so it
        // streams an independent IQ flow we can tune to a different band. Skip
        // if it would collide with the primary RX DDC. The PS feedback pair
        // (DDC0/1 on Orion-family) is separate from RX2's DDC3.
        int rx2Ddc = Rx2Ddc(boardKind);
        bool rx2Active = rx2Enabled && rx2Ddc != rxDdc;
        if (rx2Active) ddcEnable |= (byte)(1 << rx2Ddc);

        p[7] = ddcEnable;
        int off = 17 + rxDdc * 6;
        p[off + 0] = rx1AdcSource;
        WriteBeU16(p, off + 1, sampleRateKhz);
        p[off + 5] = 24;

        if (rx2Active)
        {
            // RX2 DDC config block: source the same ADC as RX1 (ADC0, the main
            // receive antenna) so a second receiver on another band hears the
            // same feedline — see Rx2AdcSource. Sourcing ADC1 fed the empty
            // RX2/EXT jack and produced a silent DDC on a normal station.
            int off2 = 17 + rx2Ddc * 6;
            p[off2 + 0] = rx2AdcSource ?? Rx2AdcSource(numAdc, boardKind);
            WriteBeU16(p, off2 + 1, sampleRateKhz);
            p[off2 + 5] = 24;
        }
        if (UsesDiversityPair(diversitySourceEnabled, psEnabled, txKeyed, boardKind, numAdc))
            ConfigureSynchronizedDiversityPair(p, boardKind, sampleRateKhz, diversitySourceAdcSource ?? 1);
        return p;
    }

    // All supported dual-ADC P2 radios synchronize DDC0/1. The packet carries
    // ADC0 then ADC1; DDC1 is enabled by sync, not as a separate stream.
    internal static void ConfigureSynchronizedDiversityPair(byte[] packet, HpsdrBoardKind board,
        ushort sampleRateKhz, byte sourceAdc)
    {
        packet[7] = (byte)((packet[7] | 0x01) & ~0x02 & ~(1 << RxBaseDdc(board)));
        WriteDdcConfigBlock(packet, 0, 0, sampleRateKhz);
        WriteDdcConfigBlock(packet, 1, sourceAdc, sampleRateKhz);
        packet[1363] = 0x02;
    }

    /// <summary>
    /// A single user receiver's DDC assignment for the generalized
    /// Receive-Specific composer: which physical ADC feeds it (0 or 1 on a
    /// dual-ADC board) and its IQ sample rate in kHz. The DDC index is derived
    /// from the board's RX base (<see cref="RxBaseDdc"/>) plus the receiver's
    /// position in the list.
    /// </summary>
    internal readonly record struct DdcReceiverSpec(byte AdcSource, ushort SampleRateKhz);

    /// <summary>
    /// One public-listening guest receiver for <see cref="SetGuestDdcs"/>:
    /// the lease slot (tags its IQ with <see cref="GuestReceiverIndex"/>), the
    /// DDC NCO centre in Hz (before frequency correction) and the physical ADC.
    /// </summary>
    public readonly record struct GuestDdcSpec(int Slot, long FreqHz, byte Adc);

    // Wire form of a guest: frequency already corrected and clamped to u32.
    private readonly record struct GuestDdcWire(int Slot, uint FreqHz, byte Adc);

    /// <summary>
    /// Generalized "Receive Specific" composer for up to <see cref="MaxRxDdc"/>
    /// concurrent DDCs, each independently assignable to either ADC and to its
    /// own sample rate — the N-receiver foundation for full multi-RX operation.
    /// The legacy <see cref="ComposeCmdRxBuffer"/> covers the RX1(+RX2)(+PS)
    /// special case and stays byte-pinned by the wire tests; this method
    /// produces byte-identical output for the equivalent single-/dual-receiver
    /// inputs (see ComposeCmdRxBufferForReceiversTests) and extends cleanly to
    /// all DDCs within the connected hardware capacity.
    ///
    /// Receiver <c>i</c> is placed on DDC <c>RxBaseDdc(board) + i</c>.
    /// PureSignal, when armed on Orion-family boards, additionally claims
    /// DDC0/DDC1 for its feedback pair (192 kHz/24-bit + the byte-1363 sync)
    /// exactly as the legacy composer does; callers must not assign user
    /// receivers onto those reserved slots while PS is armed.
    /// </summary>
    internal static byte[] ComposeCmdRxBufferForReceivers(
        uint seq,
        byte numAdc,
        IReadOnlyList<DdcReceiverSpec> receivers,
        bool psEnabled = false,
        HpsdrBoardKind boardKind = HpsdrBoardKind.OrionMkII,
        bool adcDitherEnabled = false,
        bool adcRandomEnabled = false,
        int ddcCapacity = StandardRxDdcCapacity)
    {
        ArgumentNullException.ThrowIfNull(receivers);
        var p = new byte[BufLen];
        WriteBeU32(p, 0, seq);
        p[4] = numAdc;
        byte adcMask = AdcOptionMask(numAdc);
        p[5] = adcDitherEnabled ? adcMask : (byte)0;
        p[6] = adcRandomEnabled ? adcMask : (byte)0;

        int baseDdc = RxBaseDdc(boardKind);
        ushort ddcEnable = 0;

        // PS feedback pair (DDC0+DDC1, byte 1363 sync) — Zeus only composes it
        // for boards where it reserves the front DDCs for feedback (the dual-ADC
        // OrionMkII/Saturn/G2 family). Mirror the legacy composer exactly there;
        // no PS block on single-ADC Hermes-class. ReservesPsFeedbackDdcs is the
        // same board set as the old explicit `!= Hermes && != HermesII &&
        // != HermesC10` test (issue #960). NB: skipping the block on the G2E
        // DISABLES PS to protect its single-ADC RX — it is not a hardware limit
        // (the G2E gateware can do Orion-style PS on DDC0; see
        // ReservesPsFeedbackDdcs). Implementing it needs user RX relocated off
        // DDC0, a separate G2E-bench-gated change.
        bool psHardware = ReservesPsFeedbackDdcs(boardKind);
        if (psEnabled && psHardware)
        {
            ddcEnable |= 0x01;
            WriteDdcConfigBlock(p, ddc: 0, adc: 0x00, sampleRateKhz: 192);
            WriteDdcConfigBlock(p, ddc: 1, adc: numAdc, sampleRateKhz: 192);
            p[1363] = 0x02;
        }

        for (int i = 0; i < receivers.Count; i++)
        {
            int ddc = baseDdc + i;
            if (ddc >= Math.Clamp(ddcCapacity, 1, MaxRxDdc))
                throw new ArgumentOutOfRangeException(nameof(receivers),
                    $"receiver {i} maps to DDC{ddc}, exceeding the {ddcCapacity}-DDC hardware capacity");
            ddcEnable |= (ushort)(1 << ddc);
            WriteDdcConfigBlock(p, ddc, receivers[i].AdcSource, receivers[i].SampleRateKhz);
        }

        p[7] = (byte)ddcEnable;
        p[8] = (byte)(ddcEnable >> 8);
        return p;
    }

    // Writes one DDC's 6-byte Receive-Specific config block at offset
    // 17 + ddc*6: [+0] ADC source, [+1..2] sample rate (kHz, big-endian),
    // [+5] sample size (bit depth). Matches the inline writes in
    // ComposeCmdRxBuffer byte-for-byte; bits defaults to 24 (the only depth any
    // supported board uses).
    private static void WriteDdcConfigBlock(byte[] p, int ddc, byte adc, ushort sampleRateKhz, byte bits = 24)
    {
        int off = 17 + ddc * 6;
        p[off + 0] = adc;
        WriteBeU16(p, off + 1, sampleRateKhz);
        p[off + 5] = bits;
    }

    private void SendCmdRx()
    {
        // Mirrors pihpsdr new_protocol_receive_specific for the MkII:
        //   n_adc = G2 has two physical ADCs; DDC2 enabled by bit 2 in the
        //   enable mask; the DDC config block sits at 17 + 2*6 = 29. DDC0/1
        //   stay disabled by default — those slots are reserved by the radio
        //   for the PureSignal / Diversity hardware pair. When PS is armed,
        //   ComposeCmdRxBuffer also enables DDC0, configures DDC0/1 at
        //   192 kHz / 24-bit, and sets byte 1363 = 0x02 to sync DDC1→DDC0
        //   (pihpsdr new_protocol.c:1611-1630).
        int extras = Volatile.Read(ref _extraReceiverCount);
        bool psEnabled = _psFeedbackEnabled;
        bool txKeyed = _moxOn || _tuneActive;
        bool diversityPair = UsesDiversityPair(Volatile.Read(ref _diversitySourceEnabled) != 0,
            psEnabled, txKeyed, _boardKind, _numAdc);
        // G2E single-ADC time-mux PS (#960): during a TX burst with PS armed,
        // DDC0 carries the coupler+TX-DAC-reference interleave instead of the
        // user RX. Derived fresh, nothing persisted; dark in production until the
        // burn-zone interlock lifts (TimeMuxesPsFeedbackOnDdc0). The keepalive
        // re-emits this command ~5 Hz, so a dropped MOX edge self-heals from the
        // live state. The user RX (incl. RX2/extras) is relinquished for the
        // burst, so the feedback descriptor takes priority over the extras path.
        bool g2eFeedbackBurst = psEnabled
            && TimeMuxesPsFeedbackOnDdc0(_boardKind)
            && txKeyed;
        byte[] p;
        if (extras > 0 && !g2eFeedbackBurst)
        {
            // Full multi-DDC: RX1 + RX2 + RX3.. as a contiguous DDC run via the
            // N-receiver composer. For the RX1(+RX2)(+PS) subset this is
            // byte-identical to the legacy composer (ComposeCmdRxBufferForReceivers
            // tests), so existing behaviour is preserved; extras add DDC config
            // blocks for RxBaseDdc+2.. only. PS DDC0/1 handling is inside the
            // composer and untouched.
            byte rx1Adc = (byte)Volatile.Read(ref _rx1AdcSource);
            byte rx2Adc = (byte)Volatile.Read(ref _rx2AdcSource);
            var specs = new List<DdcReceiverSpec>(2 + extras)
            {
                new DdcReceiverSpec(rx1Adc, (ushort)_sampleRateKhz),  // RX1
                new DdcReceiverSpec(rx2Adc, (ushort)_sampleRateKhz),  // RX2
            };
            for (int k = 0; k < extras; k++)
                specs.Add(new DdcReceiverSpec(_extraRxAdc[2 + k], (ushort)_sampleRateKhz));
            p = ComposeCmdRxBufferForReceivers(
                _seqCmdRx++,
                _numAdc,
                specs,
                psEnabled,
                _boardKind,
                _adcDitherEnabled,
                _adcRandomEnabled,
                RxDdcCapacity);
        }
        else
        {
            p = ComposeCmdRxBuffer(
                _seqCmdRx++,
                _numAdc,
                (ushort)_sampleRateKhz,
                psEnabled,
                _boardKind,
                _adcDitherEnabled,
                _adcRandomEnabled,
                Volatile.Read(ref _rx2Enabled) != 0,
                false, // Both composer paths apply the shared pair below.
                g2eFeedbackBurst,
                (byte)Volatile.Read(ref _rx1AdcSource),
                (byte)Volatile.Read(ref _rx2AdcSource),
                (byte)Volatile.Read(ref _diversitySourceAdcSource),
                txKeyed: txKeyed);
        }
        // Apply to both composers; RX2, extras and the display retain their DDCs.
        if (diversityPair)
            ConfigureSynchronizedDiversityPair(p, _boardKind, (ushort)_sampleRateKhz,
                (byte)Volatile.Read(ref _diversitySourceAdcSource));
        // Guests: only enable bits and config blocks at or above the first free
        // operator DDC (>= 3 on the Orion family), after composition, so the
        // PureSignal DDC0/1 bits, blocks and byte 1363 are never written here.
        var guestPlacement = ActiveGuestPlacement();
        for (int g = 0; g < guestPlacement.Count; g++)
        {
            int guestDdc = guestPlacement.FirstDdc + g;
            if (guestDdc < 3 || guestDdc >= RxDdcCapacity) break;
            p[7 + guestDdc / 8] |= (byte)(1 << (guestDdc % 8));
            WriteDdcConfigBlock(p, guestDdc, guestPlacement.Guests[g].Adc, (ushort)_sampleRateKhz);
        }
        int displayDdc = EffectiveDisplayDdcIndex();
        if (displayDdc >= 2 && displayDdc < RxDdcCapacity)
        {
            p[7 + displayDdc / 8] |= (byte)(1 << (displayDdc % 8));
            WriteDdcConfigBlock(
                p,
                displayDdc,
                (byte)Volatile.Read(ref _displayDdcAdcSource),
                (ushort)_sampleRateKhz);
        }
        SendCommandPacket(p, 1025);
    }

    private void SendCmdTx()
    {
        var cw = new CwKeyerWireConfig
        {
            Active = Volatile.Read(ref _cwActive),
            Mode = _cwMode,
            SpeedWpm = _cwSpeedWpm,
            SidetoneHz = _cwSidetoneHz,
            SidetoneLevel = _cwSidetoneLevel,
            BreakIn = Volatile.Read(ref _cwBreakIn),
            HangMs = Volatile.Read(ref _cwHangMs),
            Weight = Volatile.Read(ref _cwWeight),
            PaddleReverse = Volatile.Read(ref _cwPaddleReverse),
            StrictSpacing = Volatile.Read(ref _cwStrictSpacing),
            RfDelayMs = Volatile.Read(ref _cwRfDelayMs) is var delay && delay >= 0 ? delay : null,
        };
        // Board-gate the PS-armed TxSpecific shape (p[57..59] PA-protection /
        // step-att for the TX-DAC reference) the same way every other PS wire
        // site is gated (#960): only boards that reserve the feedback DDCs emit
        // it. On the single-ADC G2E this keeps the TX command byte-identical to
        // the non-PS path even when PS is "armed" upstream. Byte-for-byte
        // unchanged on the dual-ADC OrionMkII/Saturn/G2 family.
        bool psWire = ComposesPsFeedbackWire(_psFeedbackEnabled, _boardKind);
        // The TX IQ sender runs at a fixed DAC rate, independently of RX decimation.
        var p = ComposeCmdTxBuffer(_seqCmdTx++, (ushort)(TxDacSampleRate / 1000), _txStepAttnDb, _paEnabled, psWire, _micControl, _lineInGain, cw);
        SendCommandPacket(p, 1026);
    }

    // One snapshot of the applied config keeps an audio block from seeing
    // the arm bit of one write together with the level of another.
    private enum KeyerMonitor { Off, Manual, BreakIn }
    private volatile KeyerMonitor _keyerMonitor;

    internal bool HardwareCwSidetoneActive(bool needsBreakInOrPtt) => _keyerMonitor switch
    {
        KeyerMonitor.BreakIn => true,
        KeyerMonitor.Manual => !needsBreakInOrPtt || _moxOn || _tuneActive,
        _ => false,
    };

    /// <summary>
    /// Configure the radio's <b>internal (FPGA) CW keyer</b> — issue #1032.
    /// On Protocol 2 the host does not key CW: setting this (in CW mode) arms
    /// the gateware so a physical key/paddle on the rear KEY jack keys the
    /// transmitter directly. Latches the operator values and re-pushes the
    /// TxSpecific packet so the radio honours them on the next transmit cycle
    /// (load-bearing — the radio keeps its last-remembered config otherwise,
    /// the same pihpsdr transmit_specific risk noted on the audio front-end).
    /// No-op on the wire until the RX task is live; the values are latched and
    /// emitted on the first CmdTx after connect.
    /// </summary>
    public void SetCwKeyerConfig(in CwKeyerWireConfig cw)
    {
        Volatile.Write(ref _cwActive, cw.Active);
        _cwMode = cw.Mode;
        _cwSpeedWpm = cw.SpeedWpm;
        _cwSidetoneHz = cw.SidetoneHz;
        _cwSidetoneLevel = cw.SidetoneLevel;
        Volatile.Write(ref _cwBreakIn, cw.BreakIn);
        Volatile.Write(ref _cwHangMs, cw.HangMs);
        Volatile.Write(ref _cwWeight, cw.Weight);
        Volatile.Write(ref _cwPaddleReverse, cw.PaddleReverse);
        Volatile.Write(ref _cwStrictSpacing, cw.StrictSpacing);
        Volatile.Write(ref _cwRfDelayMs, cw.RfDelayMs ?? -1);
        if (_rxTask is not null) SendCmdTx();
        _keyerMonitor = !cw.Active || cw.SidetoneLevel == 0 ? KeyerMonitor.Off
            : cw.BreakIn ? KeyerMonitor.BreakIn : KeyerMonitor.Manual;
    }

    /// <summary>
    /// Set the audio front-end from already-composed wire bytes
    /// (external-audio-jacks re-port). The TX-audio source model resolves
    /// byte-50 mic_control and byte-51 line_in_gain as pure functions of the
    /// selected <c>TxAudioSource</c> upstream (RadioService / ExternalPortEncoder),
    /// so the client just latches them and re-pushes CmdTx on the next TX cycle.
    /// With <c>micControl == 0 &amp;&amp; lineInGain == 0</c> (the Host source) the
    /// CmdTx tail is byte-identical to today. Re-pushing CmdTx on every change is
    /// load-bearing — the radio keeps its last-remembered input otherwise
    /// (pihpsdr transmit_specific risk).
    /// </summary>
    public void SetAudioFrontEndBytes(byte micControl, byte lineInGain)
    {
        _micControl = micControl;
        _lineInGain = lineInGain;
        if (_rxTask is not null) SendCmdTx();
    }

    // Test-seamed Compose for the CmdTx (TxSpecific) packet. Layout per
    // pihpsdr new_protocol.c new_protocol_tx_specific (1502-1594) and
    // saturnmain.c::saturn_handle_duc_specific:
    //   bytes 0..3   : sequence (BE)
    //   byte  4      : num_dac (1 on G2)
    //   bytes 14..15 : DAC sample rate kHz (BE), as in Thetis; Saturn ignores
    //   byte  57     : reserved on Saturn (FPGA does not read)
    //   byte  58     : ADC1 TX step attenuator (TX-DAC reference loopback)
    //   byte  59     : ADC0 TX step attenuator (PA-coupler feedback)
    //
    // pihpsdr's PA-protection / PS asymmetry (new_protocol.c:1540-1547):
    //   if (xmit && pa_enabled) { p[58]=31; p[59]=31; }   // protect both ADCs
    //   if (puresignal)         { p[59]=tx->attenuation; } // ONLY byte 59
    //
    // Byte 58 is NEVER overridden by PS — the TX-DAC reference ADC needs
    // its own protection independent of where AutoAttenuate parks the
    // PA-feedback ADC. If we let PS write to byte 58 too, the first
    // attenuator step drops the loopback reference in lockstep with the
    // feedback, leaving the gain ratio uncorrected and starving calcc.
    //
    // When PS is OFF we keep the historical Zeus shape (value across
    // 57/58/59) — operator's normal voice TX has been validated working
    // with that wire form on G2 MkII, so we don't ship a wire change
    // beyond the PS-armed window in this patch.
    internal static byte[] ComposeCmdTxBuffer(uint seq, ushort sampleRateKhz, byte txStepAttnDb, bool paEnabled, bool psEnabled, byte micControl = 0, byte lineInGain = 0, CwKeyerWireConfig cw = default)
    {
        var p = new byte[60];
        WriteBeU32(p, 0, seq);
        p[4] = 1;                 // num_dac
        WriteBeU16(p, 14, sampleRateKhz);

        // Internal (FPGA) CW keyer — issue #1032. Byte 5 is the CW mode_control
        // bitfield and is set ONLY in CW mode (cw.Active); bytes 6-13/17 carry
        // the keyer parameters. Layout = pihpsdr new_protocol.c
        // new_protocol_tx_specific (transmit_specific_buffer[5..17]) and
        // OpenHPSDR Ethernet Protocol v4.4 "Transmitter Specific" (pp.29-30).
        // When cw.Active is false byte 5 stays 0 and the CW bytes stay 0, so a
        // non-CW (SSB/AM/FM/DIG) transmit is byte-identical to the historical
        // wire form. The host never sets MOX for internal CW — the gateware
        // self-keys off the rear KEY jack once byte-5 bit-1 is set.
        if (cw.Active)
        {
            byte mode = CwModeCwSelected;
            mode |= cw.PaddleReverse ? CwModeReverse : (byte)0;
            // Straight = no element timing (external keyer/bug pass-through);
            // Iambic-A sets the iambic bit; Iambic-B sets iambic + Mode B.
            if (cw.Mode == CwKeyerMode.IambicA) mode |= CwModeIambic;
            else if (cw.Mode == CwKeyerMode.IambicB) mode |= (byte)(CwModeIambic | CwModeModeB);
            mode |= cw.SidetoneLevel != 0 ? CwModeSidetone : (byte)0;
            mode |= cw.StrictSpacing ? CwModeStrictSpacing : (byte)0;
            mode |= cw.BreakIn ? CwModeBreakIn : (byte)0;
            p[5] = mode;

            p[6] = (byte)(cw.SidetoneLevel & 0x7F);
            WriteBeU16(p, 7, (ushort)Math.Clamp(cw.SidetoneHz, 0, 0xFFFF));
            int wpm = Math.Clamp(cw.SpeedWpm, 1, 60);
            p[9] = (byte)wpm;
            p[10] = (byte)Math.Clamp(cw.Weight, 33, 66);
            WriteBeU16(p, 11, (ushort)Math.Clamp(cw.HangMs, 0, 1023));
            // RF (key-down) delay, clamped to 900/WPM — pihpsdr's documented
            // FPGA iambic-keyer-bug workaround (new_protocol.c:1500-1503).
            int rfDelay = Math.Min(cw.RfDelayMs ?? CwKeyerRfDelayMs, 900 / wpm);
            p[13] = (byte)Math.Clamp(rfDelay, 0, 255);
            p[17] = CwKeyerRampMs;
        }

        // Audio front-end (external-audio-jacks re-port). Byte 50 = mic_control
        // flags, byte 51 = line_in_gain — Thetis network.c:1234,1236. Both
        // default 0, so an untouched audio front-end is byte-identical to the
        // historical all-zero tail.
        p[50] = micControl;
        p[51] = lineInGain;

        if (psEnabled)
        {
            // PS-armed canonical pihpsdr shape: byte 58 holds PA-protection
            // for the TX-DAC reference; byte 59 takes the dynamic step-att
            // so calcc can read the post-PA envelope.
            p[57] = 0;
            p[58] = paEnabled ? (byte)31 : (byte)0;
            p[59] = txStepAttnDb;
        }
        else
        {
            // Historical Zeus shape — preserved so normal voice TX wire
            // form is unchanged. Revisit when bringing the full pihpsdr
            // PA-protection invariant to non-PS TX.
            p[57] = txStepAttnDb;
            p[58] = txStepAttnDb;
            p[59] = txStepAttnDb;
        }
        return p;
    }

    /// <summary>
    /// Set the TX step attenuator (0..31 dB) and re-emit the CmdTx packet
    /// so the radio honours the new value on the next transmit cycle. Bytes
    /// 57/58/59 — Thetis network.c:1238-1242. Used by the PS auto-attenuate
    /// loop to ramp feedback level into the 128..181 window when calcc
    /// rejects fits because the loopback is too hot or too quiet.
    /// </summary>
    /// <summary>Current TX feedback step attenuation in dB (the ATTOnTX value
    /// last written via <see cref="SetTxAttenuationDb"/>). Sticky across
    /// MOX/unkey — the radio holds it until changed — so the PureSignal
    /// auto-attenuate dance can read ground truth on re-arm instead of
    /// assuming 0 and desyncing its model from the radio.</summary>
    public byte TxStepAttnDb => _txStepAttnDb;

    public void SetTxAttenuationDb(byte db)
    {
        if (db > 31) db = 31;
        // Any explicit write — operator control, the auto-attenuate dance, or
        // the connect-time restore of a persisted per-board value — marks the
        // attenuation as deliberately chosen. The HermesC10 PS-arm protective
        // seed honours this and never overrides a deliberate value (Thetis /
        // piHPSDR parity: the stored per-band value is sticky; 31 dB is only
        // the virgin-store default). Recorded even when the value matches the
        // current byte so an explicit 0 counts as deliberate.
        _txAttnExplicitlySet = true;
        if (_txStepAttnDb == db) return;
        _txStepAttnDb = db;
        if (_rxTask is not null) SendCmdTx();
        _log.LogInformation("p2.txAttn db={Db}", db);
    }

    // RX front-end bytes of the CmdHighPriority (port 1027) packet. Grouped
    // so the Mercury-preamp bit and the two ADC step-attenuators have one
    // golden-byte seam to lock the wire offsets against regression. Issue
    // #126 — the preamp bit at byte 1403 was inert on Angelia / ANAN-100D
    // until the RadioService → DspPipelineService → Protocol2Client forwarding
    // landed; this offset must not silently move again. Byte-identical to the
    // inline writes it replaces.
    //   1403 — Mercury attenuator byte: bit 0 = RX0 preamp, bit 1 = RX1 preamp
    //          (Thetis network.c:1037)
    //   1442 — ADC1 step attenuator 0-31 dB (`Attenuator1`, High_Priority_CC.v:186-189)
    //   1443 — ADC0 step attenuator 0-31 dB (Thetis network.c:1057)
    internal static void WriteRxFrontEndBytes(
        Span<byte> p, bool preampOn, byte adc1StepAttnDb, byte adc0StepAttnDb)
    {
        p[1403] = (byte)(preampOn ? 0x01 : 0x00);
        p[1442] = adc1StepAttnDb;
        p[1443] = adc0StepAttnDb;
    }

    private void WriteDleOutputs(Span<byte> buffer)
    {
        buffer[1400] = _dleOutputs;
    }

    private void SendCmdHighPriority(bool run)
    {
        lock (_cmdHighPrioritySendLock) SendCmdHighPriorityCore(run);
    }

    private void SendCmdHighPriorityCore(bool run)
    {
        if (run && Volatile.Read(ref _cmdHighPriorityStopping) != 0) return;
        var p = new byte[BufLen];
        WriteBeU32(p, 0, _seqCmdHp++);
        bool moxOn = _moxOn;
        bool tuneActive = _tuneActive;
        bool psEnabled = _psFeedbackEnabled;
        bool diversityPair = UsesDiversityPair(Volatile.Read(ref _diversitySourceEnabled) != 0,
            psEnabled, moxOn || tuneActive, _boardKind, _numAdc);
        // PureSignal feedback bytes (DDC0/DDC1 phase mirror + ALEX_PS / bypass
        // coupler bits) may go on the wire ONLY when Zeus reserves the front
        // DDCs for feedback on this board (issue #960). On the single-ADC
        // Hermes-class boards (incl. ANAN-G2E·HermesC10) DDC0 is the operator's
        // only RX and Zeus disables PS, so this is false and NO PS bytes are
        // composed — even if the engine/state "armed" PS upstream. Without this
        // the ALEX_PS / bypass bits flipped the RX front-end onto the feedback
        // coupler during every TX burst (external K36 tap) for no benefit. On
        // the dual-ADC OrionMkII/Saturn/G2 family this is identical to the bare
        // `_psFeedbackEnabled` it replaces, so the wire is byte-for-byte
        // unchanged there.
        bool psWire = ComposesPsFeedbackWire(psEnabled, _boardKind);
        // Byte 4 bit 0 = run, bit 1 = PTT. Thetis network.c:924-925 and
        // pihpsdr new_protocol.c:746-757 both set bit 1 whenever the radio
        // should key — covers both mic-MOX and TUN. Without this bit the
        // radio stays in RX regardless of drive / tune state.
        p[4] = (byte)((moxOn || tuneActive ? 0x02 : 0x00) | (run ? 0x01 : 0x00));

        // Frequency field is a PHASE word (general[37] bit 3 set) — radio
        // reads a 32-bit phase increment, not Hz. pihpsdr computes this as
        //   phase = freq_hz * 2^32 / 122_880_000
        // The G2 MkII puts the user-visible RX0 at DDC slot 2, so the phase
        // goes to bytes 9 + 2*4 = 17..20. Hermes-class (Brick2) puts RX0 at
        // DDC slot 0, so the phase goes to bytes 9..12 (`9 + 0*4`). Bytes
        // not used by the active RX slot stay zero on the non-PS path. TX
        // DUC phase is written to 329..332 regardless of board.
        uint rxPhase = FrequencyHzToPhaseWord(_rxFreqHz);
        int rxDdc = RxBaseDdc(_boardKind);
        WriteBeU32(p, 9 + rxDdc * 4, rxPhase);
        // TX DUC NCO phase. The Zeus host programs this independently for every
        // P2 state so the user RX DDC above remains parked while the carrier
        // follows CTUN, XIT, split, and the selected TX receiver. The fallback
        // remains RX0 for isolated callers that have not supplied a TX DUC.
        uint txDucCommandHz = _txDucFreqHz;
        WriteBeU32(p, 329, FrequencyHzToPhaseWord(txDucCommandHz));

        // Second receiver (RX2): tune its own DDC's NCO to _rx2FreqHz so it
        // demodulates an independent band. Each DDC's phase word lives at
        // bytes 9 + ddc*4 (DDC3 -> 21..24 on Orion-family). Only written when
        // RX2 is enabled; otherwise the slot stays zero like the other unused
        // DDCs on the non-PS path.
        if (Volatile.Read(ref _rx2Enabled) != 0)
        {
            int rx2Ddc = Rx2Ddc(_boardKind);
            uint rx2Phase = FrequencyHzToPhaseWord(_rx2FreqHz);
            WriteBeU32(p, 9 + rx2Ddc * 4, rx2Phase);
        }

        // Extra receivers (RX3+): tune each contiguous DDC's NCO. Receiver index
        // 2+k maps to DDC RxBaseDdc+2+k, phase word at 9 + ddc*4. Additive — only
        // the configured extras are written; unused DDC slots stay zero. RX1/RX2
        // and the PureSignal DDC0/1 phase writes above are untouched.
        int extraN = Volatile.Read(ref _extraReceiverCount);
        if (extraN > 0)
        {
            int baseDdc = RxBaseDdc(_boardKind);
            for (int k = 0; k < extraN; k++)
            {
                int rcvr = 2 + k;
                uint phase = FrequencyHzToPhaseWord(_extraRxFreqHz[rcvr]);
                WriteBeU32(p, 9 + (baseDdc + rcvr) * 4, phase);
            }
        }

        var guestPlacement = ActiveGuestPlacement();
        for (int g = 0; g < guestPlacement.Count; g++)
        {
            int guestDdc = guestPlacement.FirstDdc + g;
            if (guestDdc < 3 || guestDdc >= RxDdcCapacity) break;
            WriteBeU32(p, 9 + guestDdc * 4, FrequencyHzToPhaseWord(guestPlacement.Guests[g].FreqHz));
        }
        int displayDdc = EffectiveDisplayDdcIndex();
        if (displayDdc >= 2 && displayDdc < RxDdcCapacity)
            WriteBeU32(p, 9 + displayDdc * 4, FrequencyHzToPhaseWord(_displayDdcFreqHz));

        // PureSignal feedback DDCs track the transmitted carrier during a keyed
        // burst. Dual-ADC boards reserve DDC0+DDC1 for feedback. Single-ADC
        // HermesC10/HermesII boards time-multiplex the keyed feedback pair on
        // DDC0, then restore that slot to the parked user RX at key-up (#960).
        bool txKeyed = moxOn || tuneActive;
        bool timeMuxPsBurst = psEnabled
            && TimeMuxesPsFeedbackOnDdc0(_boardKind)
            && txKeyed;
        if ((psWire && txKeyed) || timeMuxPsBurst)
        {
            uint txPhase = (uint)(_txDucFreqHz * HzToPhase);
            WriteBeU32(p, 9, txPhase);     // DDC0 = TX freq
            // DDC1 = TX freq on the dual-ADC pair, and on plain Hermes where
            // DDC1 is the host-steered TX-DAC reference (#3655; Thetis
            // network.c:942-945). It overrides the RX2 phase for the burst only.
            if (psWire || (timeMuxPsBurst && FeedsPsReferenceThroughDdc1(_boardKind)))
                WriteBeU32(p, 13, txPhase);
        }

        if (diversityPair)
        {
            WriteBeU32(p, 9, rxPhase);
            WriteBeU32(p, 13, rxPhase);
        }

        // Drive level (0..255) at byte 345. Set by RadioService after applying
        // per-band PA gain calibration. Honored by the radio only while run=1
        // and TX is keyed elsewhere (byte 4 bit 1). piHPSDR `new_protocol.c:860`.
        p[345] = _driveByte;

        // OC outputs (7-bit mask) shifted left by 1 into byte 1401. The TX
        // mask applies whenever MOX or TUN is on and the RX mask applies
        // otherwise. Additionally, when TUN is active the per-band OcTune mask
        // is ORed on top of OcTx (Wire = OcTx | OcTune during TUN — issue
        // #1325). The additive shape only ADDS bits on top of the band's
        // already-correct OcTx mask, so the band-select state stays intact —
        // distinct from the removed piHPSDR-style global "OCtune" override
        // (#124), which layered a single override across all bands and could
        // hand an external amp a confused band-select state during a steady
        // tune carrier.
        UnpackOcMasks(Volatile.Read(ref _ocMasksPacked), out byte ocTxMask, out byte ocRxMask, out byte ocTuneMask);
        p[1401] = ComposeOcMaskByte1401(moxOn, tuneActive, ocTxMask, ocRxMask, ocTuneMask);

        // Anvelina-PRO3 DX OC extension (USEROUT7..10) at byte 1397, bits
        // [4:1]. EU2AV's Open_Collector_Anvelina_DX for Thetis spec
        // (issue #407): bit 1 -> USEROUT7, bit 2 -> USEROUT8,
        // bit 3 -> USEROUT9, bit 4 -> USEROUT10. Bit 0 is reserved-internal
        // and bits [7:5] are reserved-future — both MUST be transmitted as
        // 0. Gated on board+variant so the byte stays at 0 on every other
        // 0x0A-family radio (G2 / G2_1K / 7000DLE / 8000DLE / OrionMkII
        // original / Red Pitaya), matching pre-#407 behaviour. Firmware
        // additionally gates with run=1 at the FPGA so the bytes are
        // harmless until streaming is up.
        if (_boardKind == HpsdrBoardKind.OrionMkII
            && _variant == OrionMkIIVariant.AnvelinaPro3)
        {
            byte dxBits = (moxOn || tuneActive) ? _ocDxTxMask : _ocDxRxMask;
            p[1397] = (byte)((dxBits & 0x0F) << 1);
        }

        // OrionMkII DLE gateware and Saturn/G2 p2_app both honor byte 1400;
        // the explicit bit-0 state is resolved by the caller because the former
        // drives the XVTR TX relay while the latter uses it as XVTR GPIO / PA
        // inhibit. Angelia latches an unconnected port; Hermes/
        // ANAN-10/100/10E/100B/200D, Metis, and G2E do not decode it. Issue #414.
        WriteDleOutputs(p);

        // RX front-end: Mercury preamp bit (1403) + ADC0/ADC1 step
        // attenuators (1443/1442). _rx1StepAttnDb / _rxStepAttnDb default to 0
        // and are set via SetRx1Attenuator on dual-RX dual-ADC boards (#415).
        WriteRxFrontEndBytes(p, _preampOn, _rx1StepAttnDb, _rxStepAttnDb);

        // Alex words. Bit positions and BPF selections per pihpsdr's alex.h +
        // new_protocol.c (function new_protocol_high_priority, device cases
        // NEW_DEVICE_ORION2 / NEW_DEVICE_SATURN). Offsets: Alex0 at 1432..1435,
        // Alex1 at 1428..1431. During TX both words need ALEX_TX_RELAY
        // (pihpsdr new_protocol.c:989-992) so the T/R relay on the LPF board
        // flips to the TX path; without it the TX signal reaches the antenna
        // through the RX filters and DAC images radiate as out-of-band
        // harmonics. Alex1 additionally gets RX_GNDonTX to short the RX input
        // while keyed, protecting the ADC.
        bool xmit = moxOn || tuneActive;
        bool rx2Enabled = Volatile.Read(ref _rx2Enabled) != 0;
        // TX-antenna relay select (external-ports plan — antenna slice, #804).
        // Gate the alex0[26:24] emission on the board/variant relay population: a
        // non-relay variant stays on ANT1 and never advertises ANT2/3. _txAntenna
        // is the 1-based wire selector and is only ever updated at idle (mid-key
        // changes defer), so the relay matrix is never hot-switched.
        int txAntWire = _hasTxAntennaRelays ? _txAntenna : 1;
        // alex0 ANT1/2/3 bits [26:24] are STATE-MULTIPLEXED (pihpsdr
        // new_protocol.c:1331-1357): during RX they reflect the RX antenna;
        // during TX — or when RX is on an aux input (EXT/XVTR/BYPASS), where the
        // ANT relay isn't used for RX — they reflect the TX antenna. alex1 ALWAYS
        // reflects TX. Without this, changing the TX antenna also moved the RX
        // path because alex0 always carried the TX antenna.
        int alex0AntWire = (xmit || _rxAuxInput != 0)
            ? txAntWire
            : ((_rxAntenna is 1 or 2 or 3) ? _rxAntenna : 1);
        // TX low-pass filter source. The alex LPF on BOTH words is a TX-path
        // filter and MUST follow the TX frequency, not RX1. _txDucFreqHz is the
        // TX-freq source of truth (== _rxFreqHz when not split, == VFO B for
        // dual-RX split TX). During RX the LPF is inert (TX relay open), so leave
        // it on _rxFreqHz to keep the non-TX wire byte-identical. WITHOUT this,
        // dual-RX split TX — where _rxFreqHz stays on VFO A while the DUC moves to
        // VFO B — left the TX LPF on the RX1 band and the filter board rejected
        // the VFO-B carrier, so there was NO RF output on a different band.
        uint txLpfFreqHz = xmit || _transitionTxLpf ? _txDucFreqHz : _rxFreqHz;
        // alex0 BPF follows RX1 (_rxFreqHz); LPF follows the TX freq.
        // A DIY radio can retain OrionMkII gateware while driving a classic
        // ANAN-200D filter board. Honor the operator's filter profile without
        // changing the discovered transport's DDC or feedback layout.
        var filterBoard = _rfFilterBoardKind ?? _boardKind;
        bool bpfPsWire = SupportsRx6mLnaControl && (xmit || _transitionTxBpf1)
            ? _txBpfPsLatch ?? psWire : psWire;
        uint alex0RxCenterHz = _rxFreqHz;
        uint alex0Common = ComputeAlexWord(
            alex0RxCenterHz,
            txLpfFreqHz,
            txAnt: txAntWire,
            board: filterBoard,
            rfFilters: _rfFilters,
            xmit: xmit,
            psEnabled: bpfPsWire,
            tx6mLnaControlSupported: SupportsRx6mLnaControl);
        // alex1 keeps the TX antenna from txAntWire; alex0 swaps in the
        // state-correct antenna (clear [26:24], re-OR via the shared encoder).
        uint alex0 = (alex0Common & ~ALEX_TX_ANTENNA_MASK) | EncodeTxAntennaBits(alex0AntWire)
                     | (xmit ? ALEX_TX_RELAY : 0u);
        uint alex1Rx1CenterHz = _rxFreqHz;
        uint alex1Rx2CenterHz = _rx2FreqHz;
        uint alex1 = ComposeAlex1Word(
            alex1Rx1CenterHz,
            alex1Rx2CenterHz,
            txLpfFreqHz,
            rx2Enabled,
            xmit,
            psWire,          // board-gated PS arm (#960): no ALEX_PS on single-ADC
            filterBoard,
            txAntWire,
            _rfFilters,
            g2PrimaryOnlyBypass: filterBoard == HpsdrBoardKind.OrionMkII
                && _variant is OrionMkIIVariant.G2 or OrionMkIIVariant.G2_1K,
            stageTxLpf: _transitionTxLpf);
        if (_transitionGroundBpf2) alex1 |= ALEX1_ANAN7000_RX_GNDonTX;
        // Receive-bank arbitration operates on allocated, corrected NCO centers.
        // Feedback and keyed packets retain their existing relay composition.
        var rfDemands = CollectReceiveRfDemands(diversityPair);
        uint? receiveAdc0FallbackHz = null;
        uint? receiveAdc1FallbackHz = null;
        string? receiveAdc0Reason = null;
        string? receiveAdc1Reason = null;
        if (!xmit && !psEnabled)
            (receiveAdc0FallbackHz, receiveAdc1FallbackHz, receiveAdc0Reason, receiveAdc1Reason) = ApplyReceiveRfBanks(filterBoard, rfDemands, ref alex0, ref alex1);
        if (_transitionTxBpf1)
        {
            uint staged = ComputeAlexWord(alex0RxCenterHz, txLpfFreqHz, txAntWire,
                filterBoard, _rfFilters, xmit: true, psEnabled: bpfPsWire,
                tx6mLnaControlSupported: SupportsRx6mLnaControl);
            alex0 = (alex0 & ~ReceiveFilterMask) | (staged & ReceiveFilterMask);
        }

        // RX auxiliary input select (external-ports plan — antenna slice, #804).
        // Emitted on alex0 — XVTR/EXT1/EXT2/BYPASS bits 8..11 (+ Saturn RX_SELECT
        // bit 14). ORDER IS LOAD-BEARING (the PS-K36 firewall): the operator aux
        // bits are composed FIRST, then the PureSignal feedback routing below is
        // applied AFTER and OWNS the K36/BYPASS (bit 11) relay while PS is armed.
        // An operator aux=BYPASS choice can never steal the PS coupler. Computed
        // via the shared pure helper so the golden test and the wire agree.
        alex0 |= ComposeRxAuxBits(_rxAuxInput, _mkiiBpfRxSelect);
        // ----- PureSignal feedback routing — applied AFTER operator aux. DO NOT
        //       MOVE OR MODIFY: this block must stay physically last so the PS
        //       coupler bit always wins over the operator aux (PS-K36 firewall).
        // ALEX_PS_BIT (0x00040000): pihpsdr new_protocol.c:994-998 ORs this
        // into alex0 (during xmit) and alex1 (always-on while PS armed).
        // ComposeAlex1Word owns the alex1 side because it also owns ADC1/RX2
        // filter-bank selection.
        if (psWire && xmit) alex0 |= AlexPsBit;
        // External (Bypass) feedback antenna — pihpsdr new_protocol.c:1284-
        // 1296 ORs ALEX_RX_ANTENNA_BYPASS into alex0 only during xmit when
        // PS is armed and the operator selected the external path. Internal
        // coupler leaves this bit clear.
        //
        // G2E (#960 follow-up): on the full-Orion dual-ADC wire psWire owns this,
        // but the single-ADC HermesC10 does time-mux PS with psWire=false — yet
        // its ONE ADC can only see an EXTERNAL sampler tap through this relay.
        // RoutesExternalPsFeedbackBypass adds ONLY the HermesC10 arm, so the 10E
        // and every other board stay byte-identical. G2ePsTimeMuxOnAir is true, so
        // this path is LIVE in production; it is "bench-gated" only in the sense
        // that no G2E is on our bench, so first-key-down behaviour is proven by
        // construction from the C10 gateware and confirmed on a real G2E via the
        // p2.ps.g2e log (peakFb going non-zero once the external tap is connected).
        if (RoutesExternalPsFeedbackBypass(_boardKind, _psFeedbackEnabled, _psFeedbackExternal)
            && xmit)
        {
            alex0 |= AlexRxAntennaBypass;
        }
        Volatile.Write(ref _receiveRfSnapshot, BuildReceiveRfSnapshot(
            filterBoard, rfDemands, alex0, alex1, xmit, psEnabled, rx2Enabled,
            alex0RxCenterHz, alex1Rx1CenterHz, alex1Rx2CenterHz, txDucCommandHz,
            receiveAdc0FallbackHz, receiveAdc1FallbackHz, receiveAdc0Reason, receiveAdc1Reason));
        WriteBeU32(p, 1428, alex1);
        WriteBeU32(p, 1432, alex0);
        // The high-priority-only seam wins when it is the one installed; every
        // other case (including the raw socket send) goes through the shared
        // helper so the four command destinations keep a single send path.
        var highPrioritySink = _cmdHighPrioritySinkForTesting;
        if (highPrioritySink is not null && _commandSinkForTesting is null)
            highPrioritySink(p);
        else
            SendCommandPacket(p, 1027);

        if (_cmdHpTxLogGate.ShouldLog(_stopwatch.ElapsedMilliseconds, run, moxOn, tuneActive))
        {
            _log.LogInformation(
                "p2.cmd_hp.tx run={Run} mox={Mox} tun={Tun} board={Board} variant={Variant} ocTx=0x{OcTx:X2} ocRx=0x{OcRx:X2} ocTune=0x{OcTune:X2} ocDxTx=0x{OcDxTx:X2} ocDxRx=0x{OcDxRx:X2} -> p[1401]=0x{B1401:X2} p[1397]=0x{B1397:X2}",
                run, moxOn, tuneActive, _boardKind, _variant,
                ocTxMask, ocRxMask, ocTuneMask, _ocDxTxMask, _ocDxRxMask,
                p[1401], p[1397]);
        }
    }

    // ANAN-7000 / Orion-II / Saturn (G2 MkII) BPF board constants. Copied
    // verbatim from pihpsdr's alex.h — these are the RX BPF selections the
    // MkII's filter board expects. The older ALEX_*_HPF constants used for
    // ANAN-100 / classic Alex do NOT work on MkII — the filter board
    // silently selects "nothing" and all RF is cut off at the ADC.
    private const uint ALEX_ANAN7000_RX_BYPASS_BPF = 0x00001000;
    private const uint ALEX_ANAN7000_RX_160_BPF    = 0x00000040;
    private const uint ALEX_ANAN7000_RX_80_60_BPF  = 0x00000020;
    private const uint ALEX_ANAN7000_RX_40_30_BPF  = 0x00000010;
    private const uint ALEX_ANAN7000_RX_20_15_BPF  = 0x00000002;
    private const uint ALEX_ANAN7000_RX_12_10_BPF  = 0x00000004;
    private const uint ALEX_ANAN7000_RX_6_PRE_BPF  = 0x00000008;

    // TX LPF constants (used during TX; harmless during RX but worth setting
    // correctly so the BPF board stays in a sane latched state if the radio
    // momentarily T/Rs).
    private const uint ALEX_160_LPF        = 0x00800000;
    private const uint ALEX_80_LPF         = 0x00400000;
    private const uint ALEX_60_40_LPF      = 0x00200000;
    private const uint ALEX_30_20_LPF      = 0x00100000;
    private const uint ALEX_17_15_LPF      = 0x80000000;
    private const uint ALEX_12_10_LPF      = 0x40000000;
    private const uint ALEX_6_BYPASS_LPF   = 0x20000000;

    // TX antenna select.
    private const uint ALEX_TX_ANTENNA_1   = 0x01000000;
    private const uint ALEX_TX_ANTENNA_2   = 0x02000000;
    private const uint ALEX_TX_ANTENNA_3   = 0x04000000;
    // TX-antenna field [26:24] — cleared before re-OR'ing the state-multiplexed
    // antenna in SendCmdHighPriority (external-ports plan — antenna slice, #804).
    private const uint ALEX_TX_ANTENNA_MASK = ALEX_TX_ANTENNA_1 | ALEX_TX_ANTENNA_2 | ALEX_TX_ANTENNA_3;

    // Flips the T/R relay on the LPF board so the TX path reaches the antenna
    // through the selected TX LPF instead of through the RX BPF path. OR'd
    // into both alex0 and alex1 during TX (pihpsdr new_protocol.c:989-992).
    private const uint ALEX_TX_RELAY       = 0x08000000;
    // PureSignal feedback-coupler enable. OR'd into alex1 always when PS is
    // armed and into alex0 during xmit (pihpsdr new_protocol.c:994-998).
    internal const uint AlexPsBit          = 0x00040000;
    // PS External (Bypass) antenna select — pihpsdr new_protocol.c:1284-1296
    // ORs ALEX_RX_ANTENNA_BYPASS into alex0 during xmit + PS armed when the
    // operator picks the external feedback path. Internal coupler leaves
    // this bit clear.
    internal const uint AlexRxAntennaBypass = 0x00000800;
    // Operator RX-auxiliary input select (external-ports plan — antenna slice,
    // #804). alex0 bits 8..10 — pihpsdr alex.h: XVTR=bit8, EXT1=bit9, EXT2=bit10
    // (BYPASS/K36 is bit 11 = AlexRxAntennaBypass above, shared with PS external
    // feedback). Alex0Anan7000RxSelect (bit 14) is the Saturn/MkII-BPF master
    // RX-select gate, OR'd alongside any non-base aux on those boards (alex.h).
    internal const uint AlexRxAntennaXvtr   = 0x00000100;
    internal const uint AlexRxAntennaExt1   = 0x00000200;
    internal const uint AlexRxAntennaExt2   = 0x00000400;
    internal const uint Alex0Anan7000RxSelect = 0x00004000;
    // Alex1-only: grounds the RX input while keyed so the hot TX field doesn't
    // back-feed into the Mercury ADC (pihpsdr alex.h ANAN7000_RX_GNDonTX).
    private const uint ALEX1_ANAN7000_RX_GNDonTX = 0x00000100;

    // Classic Alex RX HPF bits (Hermes / ANAN-10/100/100D/200D / HermesII).
    // pihpsdr alex.h:78-84. Note these bit positions collide with
    // ANAN7000 RX BPF bits — they're the same bits in the Alex0 word
    // but mean DIFFERENT filters depending on which board is connected.
    // Issue #413.
    private const uint ALEX_13MHZ_HPF  = 0x00000002;  // bit 1
    private const uint ALEX_20MHZ_HPF  = 0x00000004;  // bit 2
    private const uint ALEX_6M_PREAMP  = 0x00000008;  // bit 3 (35 MHz HPF + LNA)
    private const uint ALEX_9_5MHZ_HPF = 0x00000010;  // bit 4
    private const uint ALEX_6_5MHZ_HPF = 0x00000020;  // bit 5
    private const uint ALEX_1_5MHZ_HPF = 0x00000040;  // bit 6
    private const uint ALEX_BYPASS_HPF = 0x00001000;  // bit 12

    /// <summary>
    /// Should the RX-aux BYPASS relay (alex0 bit 11, <see cref="AlexRxAntennaBypass"/>)
    /// route an EXTERNAL PureSignal feedback tap into the RX ADC on this board?
    ///
    /// Two paths qualify:
    ///  • The full-Orion dual-ADC PS wire (<see cref="ComposesPsFeedbackWire"/>):
    ///    pihpsdr new_protocol.c:1284-1296 ORs the bit during xmit when PS is
    ///    armed and the operator selected the external path.
    ///  • The single-ADC HermesC10 / ANAN-G2E time-mux PS path (#960 follow-up):
    ///    here <see cref="ComposesPsFeedbackWire"/> is <c>false</c>, but the board's
    ///    ONE ADC can only see an external sampler tap (post-PA pad into the
    ///    RXbypass / K36 jack — how the real G2E operator runs PS) through this
    ///    same relay. Without the bit the external feedback never reaches the ADC
    ///    and calcc can never converge — the observed "PS doesn't work on the G2E".
    ///
    /// IMPORTANT — the <paramref name="psExternal"/> toggle is honoured ONLY on the
    /// dual-ADC family, where "Internal" selects the board's dedicated feedback ADC1.
    /// The single-ADC HermesC10 has NO internal feedback coupler: its one ADC is the
    /// raw LTC2208 (<c>temp_ADC = INA</c>, Hermes.v:1117-1130) with no internal mux,
    /// so PureSignal feedback is physically reachable ONLY through this external
    /// bypass relay (bit 11 "RX 1 Out", SPI.v:47). "Internal" is not a valid source
    /// on this board — it silently leaves the ADC on the antenna and the PS meter
    /// dead ("as if PS isn't on"). So on HermesC10 the relay is routed whenever PS is
    /// armed, regardless of the operator's Internal/External pick. Every OTHER board
    /// still requires <paramref name="psExternal"/> and stays byte-identical; the 10E
    /// (HermesII) is deliberately left off until a 10E owner can bench-confirm the
    /// same routing. The caller still ANDs the transmit-edge (xmit / MOX) condition.
    /// </summary>
    internal static bool RoutesExternalPsFeedbackBypass(
        HpsdrBoardKind board, bool psEnabled, bool psExternal)
    {
        if (!psEnabled) return false;
        // Single-ADC G2E: external tap is the ONLY feedback path — route it on any
        // PS-armed burst, independent of the (physically meaningless) Internal pick.
        if (board == HpsdrBoardKind.HermesC10) return G2ePsTimeMuxOnAir;
        // Dual-ADC family: honour the operator's Internal(ADC1)/External(bypass) pick.
        return psExternal && ComposesPsFeedbackWire(psEnabled, board);
    }

    /// <summary>
    /// Compose the alex0 word the way <see cref="SendCmdHighPriority"/>
    /// does, exposed internal so wire-format tests can assert the
    /// PureSignal-related bits without standing up a socket. Mirrors the
    /// in-line logic at SendCmdHighPriority &gt; alex0 calculation.
    /// </summary>
    internal static uint ComposeAlex0ForTest(
        uint rxFreqHz,
        bool moxOn,
        bool psEnabled,
        bool psExternal,
        HpsdrBoardKind board = HpsdrBoardKind.OrionMkII,
        int txAntWire = 1,
        bool hasTxAntennaRelays = false,
        int rxAuxInput = 0,
        bool mkiiBpfRxSelect = false,
        int rxAntWire = 1,
        RfFilterRuntimeSettings? rfFilters = null)
    {
        // Mirrors the SendCmdHighPriority alex0 path EXACTLY, in the same order,
        // so the golden test asserts real behaviour:
        //   1. base BPF/LPF bits + STATE-MULTIPLEXED ANT1/2/3 (RX ant on RX,
        //      TX ant on xmit / RX-on-aux) — pihpsdr new_protocol.c:1331-1357
        //   2. TX_RELAY during xmit
        //   3. operator RX-aux bits — composed FIRST
        //   4. PureSignal feedback routing — applied AFTER, owns K36 (firewall)
        // Default args (rx ant = tx ant = ANT1, no relays/aux) reproduce the
        // prior word, so the older golden tests stay byte-identical.
        int wire = hasTxAntennaRelays ? txAntWire : 1;
        int alex0AntWire = (moxOn || rxAuxInput != 0)
            ? wire
            : ((rxAntWire is 1 or 2 or 3) ? rxAntWire : 1);
        uint alexCommon = ComputeAlexWord(
            rxFreqHz,
            rxFreqHz,
            txAnt: wire,
            board: board,
            rfFilters: rfFilters,
            xmit: moxOn,
            psEnabled: psEnabled);
        uint alex0 = (alexCommon & ~ALEX_TX_ANTENNA_MASK) | EncodeTxAntennaBits(alex0AntWire)
                     | (moxOn ? ALEX_TX_RELAY : 0u);
        alex0 |= ComposeRxAuxBits(rxAuxInput, mkiiBpfRxSelect);
        // PS bit is the full-Orion dual-ADC wire ONLY — single-ADC boards
        // (HermesC10/G2E, HermesII/10E) never set ALEX_PS. Gate on the same
        // predicate the live path uses so this helper mirrors the wire exactly.
        if (ComposesPsFeedbackWire(psEnabled, board) && moxOn) alex0 |= AlexPsBit;
        if (RoutesExternalPsFeedbackBypass(board, psEnabled, psExternal) && moxOn)
            alex0 |= AlexRxAntennaBypass;
        return alex0;
    }

    internal static uint ComposeAlex1Word(
        uint rxFreqHz,
        uint rx2FreqHz,
        uint txLpfFreqHz,
        bool rx2Enabled,
        bool moxOn,
        bool psEnabled,
        HpsdrBoardKind board = HpsdrBoardKind.OrionMkII,
        int txAntWire = 1,
        RfFilterRuntimeSettings? rfFilters = null,
        bool g2PrimaryOnlyBypass = false,
        bool stageTxLpf = false)
    {
        // The alex1 word carries TWO independent filter selections that must NOT
        // share a frequency when RX2 / the TX VFO sit on different bands:
        //   • BPF (ComputeAlexWord's 1st arg) = the RX2 RECEIVE preselector —
        //     follows RX2's band when RX2 is enabled, else RX1.
        //   • LPF (2nd arg) = the TX LOW-PASS filter. Per pihpsdr
        //     (new_protocol.c) the LPF is a TX-path filter carried on BOTH alex
        //     words during TX, so it MUST follow the TX frequency, exactly like
        //     alex0. <paramref name="txLpfFreqHz"/> is the TX-freq source of truth
        //     (== RX1 when not split, == VFO B for dual-RX split TX).
        // History: the original code computed BOTH from RX2's frequency, so with
        // RX2 on a different band the alex1 LPF rejected the TX carrier (no RF).
        // The first fix used RX1's freq for the LPF, which is correct ONLY while
        // the TX shares RX1's LO; for dual-RX split TX (where RX1 stays on VFO A
        // and the TX DUC moves to VFO B independently) the LPF must follow the TX
        // freq explicitly — hence the dedicated txLpfFreqHz argument.
        //
        // During RX the LPF is inert (TX relay open); the caller passes RX1's
        // freq then so the alex1 word stays byte-identical outside of transmit.
        uint rx2BpfFreqHz = rx2Enabled ? rx2FreqHz : rxFreqHz;
        uint lpfFreqHz = moxOn || stageTxLpf ? txLpfFreqHz : rx2BpfFreqHz;
        // alex1 ALWAYS reflects the TX antenna (external-ports plan — antenna
        // slice, #804) — it never carries the RX antenna, so the TX-antenna
        // selector is threaded straight through here.
        // The G2 TX and PureSignal bypass policies control BPF1 only.
        // BPF2 retains its own band and All RX bypass selection.
        var secondaryFilters = g2PrimaryOnlyBypass && rfFilters is not null
            ? rfFilters with { RxBypassOnTx = false, RxBypassOnPureSignal = false }
            : rfFilters;
        uint alex1 = ComputeAlexWord(
            rx2BpfFreqHz,
            lpfFreqHz,
            txAnt: txAntWire,
            board: board,
            rfFilters: secondaryFilters,
            xmit: moxOn,
            psEnabled: psEnabled);
        if (moxOn)
        {
            alex1 |= ALEX_TX_RELAY;
            if (board != HpsdrBoardKind.OrionMkII || rfFilters?.GroundBpf2OnTx != false)
                alex1 |= ALEX1_ANAN7000_RX_GNDonTX;
        }
        if (psEnabled) alex1 |= AlexPsBit;
        return alex1;
    }

    /// <summary>
    /// Compose the alex1 word the way <see cref="SendCmdHighPriority"/> does,
    /// exposed internal so wire-format tests can assert the alex1 (offset 1428)
    /// PureSignal / TX-relay / RX-ground bits without standing up a socket.
    /// Single-RX, ANT1 default — the antenna-slice golden net pins these bits.
    /// </summary>
    internal static uint ComposeAlex1ForTest(
        uint rxFreqHz,
        bool moxOn,
        bool psEnabled,
        HpsdrBoardKind board = HpsdrBoardKind.OrionMkII,
        RfFilterRuntimeSettings? rfFilters = null)
    {
        uint alexCommon = ComputeAlexWord(
            rxFreqHz,
            rxFreqHz,
            txAnt: 1,
            board: board,
            rfFilters: rfFilters,
            xmit: moxOn,
            psEnabled: psEnabled);
        uint alex1 = alexCommon | (moxOn ? ALEX_TX_RELAY | ALEX1_ANAN7000_RX_GNDonTX : 0u);
        if (psEnabled) alex1 |= AlexPsBit;
        return alex1;
    }

    /// <summary>
    /// Compose the three Saturn Alex register images the Protocol-3 RF_PATH
    /// command carries (offsets 12/16/20), from the same inputs and through the
    /// same helpers as the live P2 alex0/alex1 path in
    /// <see cref="SendCmdHighPriority"/> — the P2 wire words ARE the register
    /// images, just re-sliced the way p2app's InHighPriority.c:170-208 slices
    /// them for saturnregisters.c:
    ///   • TX-filter register  = alex0[31:16] (TX word, state-muxed RX/TX ant)
    ///   • TX-antenna register = alex1[31:16] (TX word, always TX ant)
    ///   • RX register         = alex0[15:0] (RX1 filters) | alex1[15:0]&lt;&lt;16 (RX2)
    /// PureSignal bits are deliberately omitted (psEnabled: false) until the P3
    /// PureSignal path lands — PS feedback routing under P3 is owned by the
    /// PURESIGNAL_COMMAND, not the RF-path words. Everything else (BPF/LPF band
    /// splits, state-multiplexed antenna, TX relay + RX-ground on key-down,
    /// operator RX-aux relays, custom filter matrices) matches P2 bit-for-bit.
    /// </summary>
    public static (ushort TxFilterRegister, uint RxRegister, ushort TxAntennaRegister)
        ComposeSaturnAlexRegisterImages(
            uint rxFreqHz,
            uint rx2FreqHz,
            bool rx2Enabled,
            uint txFreqHz,
            bool xmit,
            int txAntWire,
            bool hasTxAntennaRelays,
            int rxAntWire,
            int rxAuxInput,
            bool mkiiBpfRxSelect,
            HpsdrBoardKind board = HpsdrBoardKind.OrionMkII,
            RfFilterRuntimeSettings? rfFilters = null)
    {
        // Mirrors SendCmdHighPriority's alex block in the same order: base
        // BPF/LPF + antenna, state-muxed alex0 antenna, TX relay, then aux.
        int wire = hasTxAntennaRelays ? txAntWire : 1;
        int alex0AntWire = (xmit || rxAuxInput != 0)
            ? wire
            : ((rxAntWire is 1 or 2 or 3) ? rxAntWire : 1);
        uint txLpfFreqHz = xmit ? txFreqHz : rxFreqHz;
        uint alex0Common = ComputeAlexWord(
            rxFreqHz,
            txLpfFreqHz,
            txAnt: wire,
            board: board,
            rfFilters: rfFilters,
            xmit: xmit,
            psEnabled: false);
        uint alex0 = (alex0Common & ~ALEX_TX_ANTENNA_MASK) | EncodeTxAntennaBits(alex0AntWire)
                     | (xmit ? ALEX_TX_RELAY : 0u);
        uint alex1 = ComposeAlex1Word(
            rxFreqHz,
            rx2FreqHz,
            txLpfFreqHz,
            rx2Enabled,
            xmit,
            psEnabled: false,
            board,
            wire,
            rfFilters);
        alex0 |= ComposeRxAuxBits(rxAuxInput, mkiiBpfRxSelect);
        return (
            (ushort)(alex0 >> 16),
            (alex0 & 0xFFFFu) | ((alex1 & 0xFFFFu) << 16),
            (ushort)(alex1 >> 16));
    }

    /// <summary>
    /// True when <paramref name="board"/> carries the classic Alex filter board
    /// (RX high-pass filters) rather than the ANAN-7000 / Saturn band-pass board.
    ///
    /// The two generations reuse the same low Alex0 bits with different per-band
    /// meanings, so selecting the wrong table can reject the tuned band. Thetis
    /// <c>console.cs:setAlex1HPF</c> sends only OrionMkII, Saturn, and HermesC10
    /// through its BPF path; pihpsdr <c>new_protocol.c</c> likewise reserves that
    /// path for NEW_DEVICE_ORION2, NEW_DEVICE_SATURN, and NEW_DEVICE_G1, with its
    /// default using the old ANAN-100/200 HPFs. The bit maps are documented
    /// separately in pihpsdr <c>alex.h</c>.
    ///
    /// This is deliberately a POSITIVE allow-list, not the references' inverted
    /// default — do NOT "simplify" it to
    /// <c>board is not (OrionMkII or HermesC10)</c>. Two boards are intentionally
    /// left on the ANAN-7000 branch so their wire bytes stay identical to the
    /// pre-#714 behaviour:
    /// <list type="bullet">
    /// <item><see cref="HpsdrBoardKind.Unknown"/> (0xFF) is the disconnected /
    /// unrecognised sentinel. A future unrecognised Apache board is far likelier
    /// to be Saturn-family, and pinning the sentinel keeps the wire unchanged if
    /// discovery ever degrades on a board that is otherwise known-good.</item>
    /// <item><see cref="HpsdrBoardKind.HermesLite2"/> (0x06) has no Alex filter
    /// board at all, so these bits are inert; it is pinned rather than moved.</item>
    /// </list>
    /// </summary>
    internal static bool IsClassicAlexBoard(HpsdrBoardKind board) => board is
        HpsdrBoardKind.Metis        // 0x00 Mercury+Penelope+Metis / Atlas
        or HpsdrBoardKind.Hermes    // 0x01 Hermes / ANAN-10 / ANAN-100
        or HpsdrBoardKind.HermesII  // 0x02 ANAN-10E / ANAN-100B
        or HpsdrBoardKind.Angelia   // 0x04 ANAN-100D (issue #714)
        or HpsdrBoardKind.Orion;    // 0x05 ANAN-200D (issue #714)

    internal static uint ComputeAlexWord(
        uint rxFreqHz,
        uint txFreqHz,
        int txAnt,
        HpsdrBoardKind board = HpsdrBoardKind.OrionMkII,
        RfFilterRuntimeSettings? rfFilters = null,
        bool xmit = false,
        bool psEnabled = false,
        bool tx6mLnaControlSupported = false)
    {
        uint word = 0;
        bool forceRxBypass = rfFilters is not null
            && (rfFilters.RxBypassAll
                || (xmit && rfFilters.RxBypassOnTx)
                || (xmit && psEnabled && rfFilters.RxBypassOnPureSignal));

        uint rxBits = IsClassicAlexBoard(board)
            ? BpfBitsClassicAlex(rxFreqHz, rfFilters, forceRxBypass)
            : BpfBitsAnan7000(rxFreqHz, rfFilters, forceRxBypass);
        // On verified G2 BPF1 hardware, disabling the 6m LNA while keyed
        // selects the receive bypass path, leaving LPF and BPF2 untouched.
        if (xmit && tx6mLnaControlSupported && board == HpsdrBoardKind.OrionMkII
            && rfFilters?.Adc0Tx6mLnaDisabled == true && rxBits == ALEX_ANAN7000_RX_6_PRE_BPF)
            rxBits = ALEX_ANAN7000_RX_BYPASS_BPF;
        word |= rxBits;
        // LPF bit positions and band thresholds are identical across both
        // filter-board generations (classic Alex on Hermes/ANAN-100 vs
        // ANAN-7000/Saturn BPF board) — confirmed against pihpsdr alex.h
        // and new_protocol.c. Same call for every board.
        word |= LpfBits(txFreqHz, rfFilters);
        word |= EncodeTxAntennaBits(txAnt);
        return word;
    }

    /// <summary>
    /// Pure encoder for the Protocol-2 alex0/alex1 TX-antenna bits [26:24]
    /// (external-ports plan — antenna slice, #804). Single source of the
    /// ANT1/2/3 → bit math, shared by <see cref="ComputeAlexWord"/>,
    /// <see cref="SendCmdHighPriority"/>'s state-mux re-OR, and the
    /// external-port encoder seam. Out-of-range → ANT1.
    /// </summary>
    internal static uint EncodeTxAntennaBits(int txAnt) => txAnt switch
    {
        1 => ALEX_TX_ANTENNA_1,
        2 => ALEX_TX_ANTENNA_2,
        3 => ALEX_TX_ANTENNA_3,
        _ => ALEX_TX_ANTENNA_1,
    };

    /// <summary>
    /// Pure encoder for the Protocol-2 alex0 RX-auxiliary-input bits
    /// (external-ports plan — antenna slice, #804). Single source of the
    /// aux-relay math, shared by <see cref="SendCmdHighPriority"/> and the
    /// PS-K36 arbitration golden test.
    ///
    /// <paramref name="rxAux"/> selects the aux feed: 0=base ANT (no aux bits),
    /// 1=EXT1, 2=EXT2, 3=XVTR, 4=BYPASS(K36). On MkII-BPF (Saturn) boards the
    /// master RX-select bit (bit 14) is OR'd in alongside any non-base aux so the
    /// jacks are actually gated onto the RX (alex.h); classic-Alex boards leave
    /// bit 14 clear. Returns 0 for the base ANT path — byte-identical to today's
    /// alex0 when no aux is selected.
    ///
    /// NOTE on the K36 (BYPASS) bit: this helper returns
    /// <see cref="AlexRxAntennaBypass"/> for an operator BYPASS pick, but the
    /// caller applies PureSignal feedback routing AFTER this, so PS owns the relay
    /// while armed (the PS-K36 firewall). This helper never inspects PS state —
    /// the arbitration is purely "PS OR runs last".
    /// </summary>
    internal static uint ComposeRxAuxBits(int rxAux, bool mkiiBpfRxSelect)
    {
        uint bits = rxAux switch
        {
            1 => AlexRxAntennaExt1,
            2 => AlexRxAntennaExt2,
            3 => AlexRxAntennaXvtr,
            4 => AlexRxAntennaBypass,
            _ => 0u,
        };
        if (bits != 0 && mkiiBpfRxSelect) bits |= Alex0Anan7000RxSelect;
        return bits;
    }

    // RX BPF band splits lifted from pihpsdr new_protocol.c
    // (function new_protocol_high_priority, ADC0 BPFfreq selection).
    // ANAN-7000 / Orion-II / Saturn filter board only — see
    // BpfBitsClassicAlex for the Hermes / ANAN-100 layout.
    internal static uint BpfBitsAnan7000(uint freqHz)
    {
        if (freqHz <  1_500_000u) return ALEX_ANAN7000_RX_BYPASS_BPF;
        if (freqHz <  2_100_000u) return ALEX_ANAN7000_RX_160_BPF;
        if (freqHz <  5_500_000u) return ALEX_ANAN7000_RX_80_60_BPF;
        if (freqHz < 11_000_000u) return ALEX_ANAN7000_RX_40_30_BPF;
        if (freqHz < 22_000_000u) return ALEX_ANAN7000_RX_20_15_BPF;
        if (freqHz < 35_000_000u) return ALEX_ANAN7000_RX_12_10_BPF;
        return ALEX_ANAN7000_RX_6_PRE_BPF;
    }

    private static uint BpfBitsAnan7000(uint freqHz, RfFilterRuntimeSettings? rfFilters, bool forceBypass)
    {
        if (forceBypass) return ALEX_ANAN7000_RX_BYPASS_BPF;
        if (rfFilters?.CustomMatrixEnabled == true)
        {
            var resolved = ResolveCustomFilterBits(
                rfFilters.Anan7000RxFilters,
                freqHz,
                Anan7000RxKeyToBits,
                ALEX_ANAN7000_RX_BYPASS_BPF);
            if (resolved.HasValue) return resolved.Value;
        }
        return BpfBitsAnan7000(freqHz);
    }

    // RX HPF band splits for the classic Alex filter board (Hermes,
    // ANAN-10, ANAN-100, ANAN-100D, ANAN-200D, HermesII / ANAN-10E,
    // ANAN-100B). Bit positions and thresholds lifted from pihpsdr
    // alex.h and new_protocol.c:1154-1168. Note these are high-pass
    // filters (not band-pass like the ANAN-7000 BPF board) — same low
    // bits in the Alex0 word but different semantic per board.
    // Issue #413.
    internal static uint BpfBitsClassicAlex(uint freqHz)
    {
        if (freqHz <  1_800_000u) return ALEX_BYPASS_HPF;
        if (freqHz <  6_500_000u) return ALEX_1_5MHZ_HPF;
        if (freqHz <  9_500_000u) return ALEX_6_5MHZ_HPF;
        if (freqHz < 13_000_000u) return ALEX_9_5MHZ_HPF;
        if (freqHz < 20_000_000u) return ALEX_13MHZ_HPF;
        if (freqHz < 50_000_000u) return ALEX_20MHZ_HPF;
        return ALEX_6M_PREAMP;
    }

    private static uint BpfBitsClassicAlex(uint freqHz, RfFilterRuntimeSettings? rfFilters, bool forceBypass)
    {
        if (forceBypass) return ALEX_BYPASS_HPF;
        if (rfFilters?.CustomMatrixEnabled == true)
        {
            var resolved = ResolveCustomFilterBits(
                rfFilters.ClassicAlexRxFilters,
                freqHz,
                ClassicAlexRxKeyToBits,
                ALEX_BYPASS_HPF);
            if (resolved.HasValue) return resolved.Value;
        }
        return BpfBitsClassicAlex(freqHz);
    }

    // TX LPF band splits. Thresholds match pihpsdr new_protocol.c:1204-1218
    // exactly (strict > rather than >= so the band edges route the way the
    // LPF board expects; off-by-one on a threshold lets the wrong filter
    // pass harmonics at e.g. 24.9 MHz or 16.4 MHz). Bit positions and
    // thresholds are identical across classic Alex and ANAN-7000 BPF
    // boards — only the RX filter selection differs per board. Issue #413
    // renamed this from LpfBitsAnan7000 to LpfBits to reflect the shared
    // scope.
    internal static uint LpfBits(uint freqHz)
    {
        if (freqHz > 35_600_000u) return ALEX_6_BYPASS_LPF;
        if (freqHz > 24_000_000u) return ALEX_12_10_LPF;
        if (freqHz > 16_500_000u) return ALEX_17_15_LPF;
        if (freqHz >  8_000_000u) return ALEX_30_20_LPF;
        if (freqHz >  5_000_000u) return ALEX_60_40_LPF;
        if (freqHz >  2_500_000u) return ALEX_80_LPF;
        return ALEX_160_LPF;
    }

    private static uint LpfBits(uint freqHz, RfFilterRuntimeSettings? rfFilters)
    {
        if (rfFilters?.CustomMatrixEnabled == true)
        {
            var resolved = ResolveCustomFilterBits(
                rfFilters.TxFilters,
                freqHz,
                TxLpfKeyToBits,
                ALEX_6_BYPASS_LPF);
            if (resolved.HasValue) return resolved.Value;
        }
        return LpfBits(freqHz);
    }

    private static uint? ResolveCustomFilterBits(
        IReadOnlyList<RfFilterRangeDto>? ranges,
        uint freqHz,
        Func<string, uint?> keyToBits,
        uint bypassBits)
    {
        if (ranges is null) return null;
        foreach (var range in ranges)
        {
            if (range is null) continue;
            long start = Math.Max(0L, range.StartHz);
            long end = Math.Max(start, range.EndHz);
            if (freqHz < start || freqHz > end) continue;
            if (range.ForceBypass) return bypassBits;
            return keyToBits(range.Key);
        }
        return null;
    }

    private static uint? Anan7000RxKeyToBits(string key) => NormalizeFilterKey(key) switch
    {
        "bypass" => ALEX_ANAN7000_RX_BYPASS_BPF,
        "160" => ALEX_ANAN7000_RX_160_BPF,
        "80_60" => ALEX_ANAN7000_RX_80_60_BPF,
        "40_30" => ALEX_ANAN7000_RX_40_30_BPF,
        "20_15" => ALEX_ANAN7000_RX_20_15_BPF,
        "12_10" => ALEX_ANAN7000_RX_12_10_BPF,
        "6_pre" => ALEX_ANAN7000_RX_6_PRE_BPF,
        _ => null,
    };

    private static uint? ClassicAlexRxKeyToBits(string key) => NormalizeFilterKey(key) switch
    {
        "bypass" => ALEX_BYPASS_HPF,
        "1_5" => ALEX_1_5MHZ_HPF,
        "6_5" => ALEX_6_5MHZ_HPF,
        "9_5" => ALEX_9_5MHZ_HPF,
        "13" => ALEX_13MHZ_HPF,
        "20" => ALEX_20MHZ_HPF,
        "6_pre" => ALEX_6M_PREAMP,
        _ => null,
    };

    private static uint? TxLpfKeyToBits(string key) => NormalizeFilterKey(key) switch
    {
        "160" => ALEX_160_LPF,
        "80" => ALEX_80_LPF,
        "60_40" => ALEX_60_40_LPF,
        "30_20" => ALEX_30_20_LPF,
        "17_15" => ALEX_17_15_LPF,
        "12_10" => ALEX_12_10_LPF,
        "6_bypass" => ALEX_6_BYPASS_LPF,
        _ => null,
    };

    private static string NormalizeFilterKey(string? key)
        => (key ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_');

    // Mirrors pihpsdr's new_protocol_timer_thread:
    //   HighPriority every 100 ms, RX/TX specific every 200 ms, General
    //   every 800 ms. The G2 MkII expects this cadence once the hardware
    //   watchdog is enabled in CmdGeneral[38] — without it the radio
    //   treats the stream as abandoned and freezes IQ within ~1 s.
    private async Task KeepaliveLoop(CancellationToken ct)
    {
        int cycle = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                // Skip sends only while a recovery restart is actually in
                // flight, and never for longer than the bounded window — a
                // stuck/delayed restart task must not starve the radio's
                // hardware watchdog of keepalives.
                if (Volatile.Read(ref _rxRecoveryRestartActive) != 0
                    && Environment.TickCount64 - Volatile.Read(ref _rxRecoveryRestartSetMs) < RxRecoveryKeepaliveSkipMaxMs)
                    continue;
                try
                {
                    cycle = SendKeepaliveCycle(cycle);
                }
                catch (SocketException ex)
                {
                    // A route flap or short NIC reset must not permanently kill
                    // the hardware-watchdog feed. RX silence recovery decides
                    // whether the overall session is still viable.
                    _log.LogWarning(ex, "p2.keepalive send failed; will retry on next cadence");
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "p2.keepalive exited with error");
            SignalDisconnected("keepalive-fault", ex);
        }
    }

    private int SendKeepaliveCycle(int cycle)
    {
        cycle = (cycle % 8) + 1;
        // General names this host as the destination. Saturn latches that on any
        // run edge, so the old controller's own restart cannot pull the stream
        // back while the takeover hold is active.
        if (IsTakeoverHoldActive()) SendCmdGeneral();
        SendCmdHighPriority(run: true);
        switch (cycle)
        {
            case 2: case 4: case 6:
                SendCmdRx();
                break;
            case 1: case 3: case 5: case 7:
                SendCmdTx();
                break;
            case 8:
                SendCmdRx();
                SendCmdGeneral();
                break;
        }
        return cycle;
    }

    internal int SendKeepaliveCycleForTest(int cycle) => SendKeepaliveCycle(cycle);

    /// <summary>
    /// Marks this session as an operator takeover of a radio another controller
    /// may still be driving. Call before <see cref="StartAsync"/>.
    /// </summary>
    public void BeginTakeoverHold() =>
        Volatile.Write(ref _takeoverHoldUntilMs, Environment.TickCount64 + TakeoverHoldMs);

    internal void BeginTakeoverHoldForTest(long untilMs) =>
        Volatile.Write(ref _takeoverHoldUntilMs, untilMs);

    private bool IsTakeoverHoldActive() =>
        Environment.TickCount64 < Volatile.Read(ref _takeoverHoldUntilMs);

    /// <summary><paramref name="reason"/> describes observed state and is only a blocking log reason when this returns true.</summary>
    internal bool IsRxRecoveryBlocked(out string reason)
    {
        bool psArmed = _psFeedbackEnabled;
        bool txActive = _moxOn || _tuneActive;
        reason = (psArmed, txActive) switch
        {
            (true, true) => "ps-armed,tx-active",
            (true, false) => "ps-armed",
            (false, true) => "tx-active",
            _ => "none"
        };
        return txActive;
    }

    private Task RequestStreamRestartForRecovery(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _rxRecoveryRestartActive, 1) != 0)
            return Task.CompletedTask;
        Volatile.Write(ref _rxRecoveryRestartSetMs, Environment.TickCount64);

        return Task.Run(async () =>
        {
            try
            {
                bool ShouldAbort() =>
                    ct.IsCancellationRequested || IsRxRecoveryBlocked(out _);

                if (ShouldAbort()) return;

                // A restart is a feedback-stream boundary. Discard any partial
                // armed block on the RX thread so pre-restart samples cannot be
                // completed with samples received after the radio re-latches its DDCs.
                if (_psFeedbackEnabled)
                    Interlocked.Exchange(ref _psBlockResetPending, 1);

                if (ShouldAbort()) return;
                bool takeover = IsTakeoverHoldActive();
                if (takeover) SendCmdGeneral();
                SendCmdHighPriority(run: false);
                await Task.Delay(50, ct).ConfigureAwait(false);
                // Aborting after run=false is safe: a key-down push or the 100 ms
                // keepalive re-latches run=true, so no stopped state can persist.
                if (ShouldAbort()) return;
                SendCmdGeneral();
                // FPGA gateware takes the destination from the last packet seen
                // while stopped, so run=1 has to beat the old controller's next
                // 100 ms keepalive. Rx/Tx were already sent when this session
                // started and the keepalive keeps refreshing them.
                if (takeover) SendCmdHighPriority(run: true);
                await Task.Delay(50, ct).ConfigureAwait(false);
                if (ShouldAbort()) return;
                SendCmdRx();
                await Task.Delay(50, ct).ConfigureAwait(false);
                if (ShouldAbort()) return;
                SendCmdTx();
                await Task.Delay(50, ct).ConfigureAwait(false);
                if (ShouldAbort()) return;
                SendCmdHighPriority(run: true);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException ex)
            {
                _log.LogWarning(ex, "p2.rx.recover restart failed");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "p2.rx.recover restart failed");
            }
            finally
            {
                Volatile.Write(ref _rxRecoveryRestartActive, 0);
            }
        }, CancellationToken.None);
    }

    internal Task RequestStreamRestartForRecoveryForTest(CancellationToken ct) =>
        RequestStreamRestartForRecovery(ct);

    private void RxLoop(CancellationToken ct, long streamStartTicks, long preclearTicks)
    {
        // Pro-audio promotion (#559): RX carries the PureSignal paired-DDC
        // feedback synchronously into FeedPsFeedbackBlock; at default priority
        // it contends with the Photino WebView render. Promote so feedback
        // timing stays tight under desktop load. Per-thread, dedicated thread
        // (StartAsync uses LongRunning).
        RealtimeThreadPriority.PromoteCallingThreadToProAudio(_log);
        var buf = new byte[2048];
        var sock = _sock!;
        sock.ReceiveTimeout = 500;
        int rxDdc = DiversityPairActive ? 0 : RxDiagDdc(_boardKind);
        // Reuse the receive address storage. The EndPoint overload constructs a
        // fresh IPEndPoint on every datagram; the SocketAddress overload updates
        // this instance in place. IPv4 source port bytes are network-order 2..3.
        var sockAddr = new SocketAddress(sock.AddressFamily);

        // Per-source-port IQ packet tally, rolled into _rxPortRateSnapshot once
        // per ~1 s for diagnostics (SnapshotRxPortPacketRates). Shows which DDC
        // ports the radio is actually streaming — the ground truth for RX2/
        // multi-receiver health. Single-threaded loop, so plain locals here.
        var portPkts = new long[MaxRxDdc];
        long lastPortRollMs = Environment.TickCount64;

        // #1148 RX-IQ delivery telemetry. User-RX datagram inter-arrival gap
        // distribution + per-window sequence-gap count, emitted at ~1 Hz
        // alongside the port-rate roll. The crux of the radio-speaker crackle
        // investigation: an OFF-vs-ON capture shows whether inbound IQ arrives
        // irregularly / under-rate (radio or physical clock coupling) versus
        // with host socket loss (NIC / scheduling). All locals — RxLoop is a
        // single dedicated thread. Allocation-light: one fixed gap ring + a
        // reusable sort scratch, plus running min/max/sum; the only per-second
        // work is a bounded Array.Sort in the emit branch.
        const int GapRingSize = 512; // power of two for the cheap index wrap
        var gapRingUs = new long[GapRingSize];
        var gapSortScratch = new long[GapRingSize];
        int gapRingPos = 0, gapRingFill = 0;
        long gapCount = 0, gapSumUs = 0, gapMinUs = long.MaxValue, gapMaxUs = 0;
        long lastRxArrivalTicks = 0;
        bool haveRxArrival = false;
        long lastDroppedSnapshot = Interlocked.Read(ref _droppedFrames);
        double usPerTick = 1_000_000.0 / Stopwatch.Frequency;
        var recoveryPolicy = new RxSilenceRecoveryPolicy(
            Environment.TickCount64,
            RxSilenceBeforeRecoveryMs,
            RxRecoveryAttemptSpacingMs,
            RxRecoveryMaxAttempts,
            RxSilenceRecoveryPolicy.DefaultDisplacedMinRunMs,
            RxSilenceRecoveryPolicy.DefaultDisplacedMaxRunMs,
            Volatile.Read(ref _takeoverHoldUntilMs));
        int toleratedConnectionResets = 0;
        long lastConnectionResetLogMs = 0;
        long lastNonIqErrorLogMs = 0;
        bool firstInboundPacketPending = true;
        var hiPri = CreateHiPriStatusCoalescer(buf.Length);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Dispatch coalesced hi-priority telemetry once the socket queue
                // has drained (we are current again) or the hold cap expires.
                if (hiPri.HasPending)
                    FlushHiPriStatusIfDue(hiPri, Stopwatch.GetTimestamp(), SocketHasQueuedDatagram(sock));

                int n;
                try
                {
                    n = sock.ReceiveFrom(buf, SocketFlags.None, sockAddr);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                {
                    HandleRxSilenceRecovery(Environment.TickCount64);
                    continue;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Windows WSAECONNRESET (10054): a prior SendTo provoked an ICMP
                    // port-unreachable and Windows surfaces it on the next recv.
                    // Linux silently discards this; without the catch here the IQ
                    // loop dies on the first stray ICMP → frozen panadapter.
                    toleratedConnectionResets++;
                    long nowMs = Environment.TickCount64;
                    if (lastConnectionResetLogMs == 0 || nowMs - lastConnectionResetLogMs >= 1000)
                    {
                        lastConnectionResetLogMs = nowMs;
                        _log.LogInformation(
                            "p2.rx.connreset tolerated count={Count}",
                            toleratedConnectionResets);
                    }
                    HandleRxSilenceRecovery(nowMs);
                    continue;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.Interrupted
                                              || ex.SocketErrorCode == SocketError.OperationAborted)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    _log.LogWarning(ex, "p2.rx socket failed; disconnecting session");
                    SignalDisconnected("rx-socket-fault", ex);
                    break;
                }

                // Raw sockaddr family bytes are platform-specific: BSD/macOS leads
                // with sin_len ([0] is 16) and stores the family at [1]. The
                // SocketAddress.Family property is the only portable family read;
                // port bytes 2..3 are network-order on every platform. Keep
                // malformed/foreign shapes on the silent-skip path.
                if (!TryReadIpv4SourcePort(sockAddr, out int srcPort))
                {
                    // Malformed/foreign datagrams can still keep ReceiveFrom
                    // returning and prevent the socket timeout from firing, so
                    // tick the IQ-silence watchdog before discarding the packet.
                    HandleRxSilenceRecovery(Environment.TickCount64);
                    continue;
                }

                // Issue 838 field diagnostic: how long after the start burst the
                // radio first answered on ANY of its ports. Deliberately placed
                // after the source-port decode so a malformed or foreign datagram
                // cannot consume the one-shot and hide continued radio silence.
                if (firstInboundPacketPending)
                {
                    firstInboundPacketPending = false;
                    long firstPacketTicks = _stopwatch.ElapsedTicks;
                    _log.LogInformation(
                        "p2.rx.first_packet srcPort={SrcPort} afterStartMs={AfterStart} preclearBeforeStartMs={PreclearLead}",
                        srcPort,
                        (firstPacketTicks - streamStartTicks) * 1000 / Stopwatch.Frequency,
                        (streamStartTicks - preclearTicks) * 1000 / Stopwatch.Frequency);
                }

                if (srcPort >= RxDataPortBase && srcPort < RxDataPortBase + RxDdcCapacity)
                {
                    int ddc = srcPort - RxDataPortBase;
                    if (n == BufLen)
                    {
                        long packetNowMs = Environment.TickCount64;
                        if (recoveryPolicy.RecordPacket(packetNowMs) is { } recovered
                            && recovered.Attempts > 0)
                        {
                            _log.LogInformation(
                                "p2.rx.recover ok attempts={Attempts} silenceMs={Silence}",
                                recovered.Attempts,
                                recovered.SilenceMs);
                        }
                    }
                    portPkts[ddc]++;

                    // Measure inter-arrival on the user RX stream that feeds the
                    // DSP tick (and the radio-speaker sink). Its sequence-gap
                    // counter (_droppedFrames) follows the same board-specific DDC,
                    // so the two correlate in one log line.
                    if (ddc == rxDdc)
                    {
                        long arr = Stopwatch.GetTimestamp();
                        if (haveRxArrival)
                        {
                            long gapUs = (long)((arr - lastRxArrivalTicks) * usPerTick);
                            gapCount++;
                            gapSumUs += gapUs;
                            if (gapUs < gapMinUs) gapMinUs = gapUs;
                            if (gapUs > gapMaxUs) gapMaxUs = gapUs;
                            gapRingUs[gapRingPos] = gapUs;
                            gapRingPos = (gapRingPos + 1) & (GapRingSize - 1);
                            if (gapRingFill < GapRingSize) gapRingFill++;
                        }
                        lastRxArrivalTicks = arr;
                        haveRxArrival = true;
                    }

                    long nowMs = Environment.TickCount64;
                    if (nowMs - lastPortRollMs >= 1000)
                    {
                        rxDdc = DiversityPairActive ? 0 : RxDiagDdc(_boardKind);
                        long rxPkts = portPkts[rxDdc];
                        lock (_rxPortRateLock)
                        {
                            Array.Copy(portPkts, _rxPortRateSnapshot, MaxRxDdc);
                            _rxPortRateWindowMs = nowMs;
                        }
                        Array.Clear(portPkts);
                        lastPortRollMs = nowMs;

                        long droppedNow = Interlocked.Read(ref _droppedFrames);
                        long seqGaps = droppedNow - lastDroppedSnapshot;
                        lastDroppedSnapshot = droppedNow;

                        long meanUs = gapCount > 0 ? gapSumUs / gapCount : 0;
                        long minUs = gapCount > 0 ? gapMinUs : 0;
                        long p99Us = DiagStats.Percentile(gapRingUs, gapSortScratch, gapRingFill, 0.99);

                        // sockDrops=na: .NET's Socket exposes no portable
                        // per-socket dropped-datagram counter, so OS recv-buffer
                        // overflow is invisible from here. The discriminator the
                        // reporter needs: seqGaps WITHOUT a matching host drop ⇒
                        // the radio under-sent / streamed irregularly (radio or
                        // physical clock coupling); seqGaps WITH host drops ⇒
                        // NIC / scheduling. Reconcile seqGaps against the OS
                        // (`ss -u` / `netstat -su` RcvbufErrors) when an
                        // ON-vs-OFF radio-speaker capture diverges.
                        if (rxDdc == 0)
                        {
                            _log.LogInformation(
                                "p2.rxdiag ddc0pkts/s={Pps} seqGaps={SeqGaps} gapUs(min/mean/max/p99)={Min}/{Mean}/{Max}/{P99} sockDrops=na",
                                rxPkts, seqGaps, minUs, meanUs, gapMaxUs, p99Us);
                        }
                        else
                        {
                            _log.LogInformation(
                                "p2.rxdiag rxDdc={RxDdc} pkts/s={Pps} seqGaps={SeqGaps} gapUs(min/mean/max/p99)={Min}/{Mean}/{Max}/{P99} sockDrops=na",
                                rxDdc, rxPkts, seqGaps, minUs, meanUs, gapMaxUs, p99Us);
                        }

                        gapCount = 0; gapSumUs = 0; gapMinUs = long.MaxValue; gapMaxUs = 0;
                        gapRingPos = 0; gapRingFill = 0;
                    }
                }
                if (srcPort >= RxDataPortBase && srcPort < RxDataPortBase + RxDdcCapacity && n == BufLen)
                {
                    int ddcIndex = srcPort - RxDataPortBase;
                    HandleRxDdcPacket(buf, ddcIndex);
                }
                else
                {
                    try
                    {
                        if (srcPort == 1025 && n >= HiPriStatusMinBytes)
                        {
                            // Hi-priority status (issue #174). Thetis decodes this at
                            // network.c:683-756 (case portIdx == 0). The fields we
                            // surface drive the operator's TX power meter — without
                            // this, the bar reads zero on every P2-connected radio
                            // because TxMetersService had no telemetry feed.
                            // Queued into the coalescer; dispatched at the top of
                            // the loop once the socket backlog has drained.
                            QueueHiPriStatusPacket(
                                hiPri,
                                buf.AsSpan(HiPriSeqHeaderBytes, n - HiPriSeqHeaderBytes),
                                Stopwatch.GetTimestamp());
                        }
                        else if (srcPort == 1026)
                        {
                            // Radio-mic stream (external-audio-jacks re-port): the
                            // radio's digitised analog jack (mic / line-in /
                            // balanced-XLR), 4-byte BE seq + 64 × int16 BE @ 48 kHz =
                            // 132 bytes (pihpsdr new_protocol.c process_mic_data).
                            // Dropped unless a radio audio source is armed AND a handler
                            // is attached — the volatile read is the only added cost
                            // under Host. The handler decodes + re-blocks synchronously
                            // on this thread.
                            DispatchRadioMicPacket(new ReadOnlySpan<byte>(buf, 0, n));
                        }
                        else if (srcPort >= WidebandDataPortBase && srcPort < WidebandDataPortBase + WidebandAdcCount)
                        {
                            if (_widebandDisplayEnabled && _widebandFrameHandler is not null)
                                HandleWidebandPacket(buf, n, srcPort - WidebandDataPortBase);
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        long nowMs = Environment.TickCount64;
                        if (lastNonIqErrorLogMs == 0 || nowMs - lastNonIqErrorLogMs >= 1000)
                        {
                            lastNonIqErrorLogMs = nowMs;
                            _log.LogWarning(ex, "p2.rx non-IQ packet handler failed for srcPort={SrcPort} len={Length}", srcPort, n);
                        }
                    }

                    // Any non-IQ packet can keep sock.ReceiveFrom returning before
                    // the 500 ms timeout (hi-priority ~100 ms, radio-mic ~1.45 ms,
                    // wideband when enabled), so the IQ-silence watchdog must tick
                    // on every non-IQ branch. _lastPacketMs still only advances on
                    // IQ packets via RecordPacket, above, so we are timing IQ
                    // silence, not overall socket activity.
                    HandleRxSilenceRecovery(Environment.TickCount64);
                }
            }
        }
        finally
        {
            _iqFrames.Writer.TryComplete();
        }

        void HandleRxSilenceRecovery(long nowMs)
        {
            bool blocked = IsRxRecoveryBlocked(out var reason);
            var decision = recoveryPolicy.Tick(
                nowMs,
                streamingExpected: !ct.IsCancellationRequested,
                recoveryBlocked: blocked);
            ApplyRxSilenceDecision(decision, reason, ct);
        }
    }

    private void ApplyRxSilenceDecision(
        RxSilenceRecoveryDecision decision,
        string reason,
        CancellationToken ct)
    {
        switch (decision.Action)
        {
            case RxSilenceRecoveryAction.None:
                return;
            case RxSilenceRecoveryAction.Blocked:
                _log.LogWarning(
                    "p2.rx.recover skip reason={Reason} silenceMs={Silence} - no DDC IQ packets; automatic restart is disabled while TX is active",
                    reason,
                    decision.SilenceMs);
                return;
            case RxSilenceRecoveryAction.AttemptRestart:
                if (IsRxRecoveryBlocked(out reason))
                {
                    _log.LogWarning(
                        "p2.rx.recover skip reason={Reason} silenceMs={Silence} - no DDC IQ packets; automatic restart is disabled while TX is active",
                        reason,
                        decision.SilenceMs);
                    return;
                }
                _log.LogWarning(
                    "p2.rx.recover attempt={Attempt}/{Max} silenceMs={Silence} - no DDC IQ packets; restarting stream",
                    decision.Attempt,
                    decision.MaxAttempts,
                    decision.SilenceMs);
                _ = RequestStreamRestartForRecovery(ct);
                return;
            case RxSilenceRecoveryAction.Exhausted:
                _log.LogWarning(
                    "p2.rx.recover failed attempts={Max} silenceMs={Silence} - the radio may still be sending to a previous session because its stream destination stayed locked while the radio was running; secondary network causes include direct-connect/link-local addressing, an isolated switch, DHCP renewal, NIC power management, firewall filtering, or WiFi/Ethernet route selection; boundNic={BoundNic} rejectedNics={RejectedNics}",
                    decision.MaxAttempts,
                    decision.SilenceMs,
                    _boundNicDisplay,
                    _rejectedBindNicDisplays);
                SignalDisconnected("rx-silence");
                return;
            case RxSilenceRecoveryAction.Displaced:
                Volatile.Write(ref _streamYielded, 1);
                _log.LogWarning(
                    "p2.rx.displaced silenceMs={Silence} - IQ returned after a stream restart and was lost again, so another live controller is taking this radio; releasing it without a stop so the new owner keeps its stream",
                    decision.SilenceMs);
                SignalDisconnected("displaced");
                return;
        }
    }

    internal void ApplyRxSilenceDecisionForTest(
        RxSilenceRecoveryDecision decision,
        CancellationToken ct) =>
        ApplyRxSilenceDecision(decision, "none", ct);

    private void SignalDisconnected(string reason, Exception? error = null)
    {
        if (Interlocked.Exchange(ref _disconnectSignaled, 1) != 0) return;

        if (error is null)
            _log.LogWarning("p2.disconnected reason={Reason}", reason);
        else
            _log.LogWarning(error, "p2.disconnected reason={Reason}", reason);

        try { Disconnected?.Invoke(); }
        catch (Exception ex) { _log.LogWarning(ex, "p2 Disconnected handler threw"); }
    }

    internal void SignalDisconnectedForTest() => SignalDisconnected("test");

    private void HandleWidebandPacket(byte[] buf, int n, int adcIndex)
    {
        // Zeus enables ADC0 only for now. Multi-ADC wideband would need either
        // separate display panes or an explicit source selector; silently ignore
        // any unexpected source so one radio quirk cannot corrupt ADC0 frames.
        if (adcIndex != 0) return;

        var handler = _widebandFrameHandler;
        if (!_widebandDisplayEnabled || handler is null) return;
        var geometry = WidebandGeometryFor(_boardKind, _variant);
        if (n < 4 + geometry.PayloadBytes)
        {
            ResetWidebandAssembler();
            return;
        }

        uint seq = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(0, 4));
        if (seq == 0)
        {
            _widebandPacketIndex = 0;
            _widebandExpectedSeq = 0;
            _widebandCollecting = true;
        }

        if (!_widebandCollecting || seq != _widebandExpectedSeq)
        {
            ResetWidebandAssembler();
            return;
        }

        int dst = _widebandPacketIndex * geometry.SamplesPerPacket;
        int src = 4;
        for (int i = 0; i < geometry.SamplesPerPacket; i++, src += 2)
            _widebandFrameSamples[dst + i] = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(src, 2));

        _widebandPacketIndex++;
        _widebandExpectedSeq++;
        if (_widebandPacketIndex < geometry.PacketsPerFrame) return;

        _widebandCollecting = false;
        _widebandPacketIndex = 0;
        _widebandExpectedSeq = 0;
        handler(adcIndex, _widebandFrameSamples.AsSpan(0, geometry.FrameSamples), WidebandAdcSampleRateHz);
    }

    internal void HandleWidebandPacketForTest(byte[] packet, int adcIndex = 0) =>
        HandleWidebandPacket(packet, packet.Length, adcIndex);

    internal void HandleRxDdcPacket(byte[] buf, int ddcIndex)
    {
        bool psEnabled = _psFeedbackEnabled;
        bool txKeyed = _moxOn || _tuneActive;
        bool requested = Volatile.Read(ref _diversitySourceEnabled) != 0;
        bool diversity = UsesDiversityPair(requested, psEnabled, txKeyed, _boardKind, _numAdc);
        if (diversity && (ddcIndex == 1 || ddcIndex == RxBaseDdc(_boardKind))) return;
        if (diversity && ddcIndex == 0)
        {
            HandleDdcPacket(buf, ddcIndex, paired: true);
            return;
        }
        if (RoutesDdc0ToPsFeedback(psEnabled, ddcIndex, _boardKind,
                txKeyed: txKeyed,
                timeMuxOnDdc0: TimeMuxesPsFeedbackOnDdc0(_boardKind),
                diversityEnabled: requested))
        {
            HandlePsPairedPacket(buf);
            return;
        }
        // Discard in-flight paired data after diversity/feedback releases DDC0.
        if (ddcIndex < RxBaseDdc(_boardKind)) return;
        HandleDdcPacket(buf, ddcIndex, paired: false);
        if (ddcIndex == 0 && ShouldLogSingleAdcPsWireDiag(
                _boardKind, _psFeedbackEnabled, _moxOn || _tuneActive))
            MaybeEmitSingleAdcPsDiag();
    }

    private void HandleDdcPacket(byte[] buf, int ddcIndex, bool paired)
    {
        var seq = BinaryPrimitives.ReadUInt32BigEndian(buf);
        if (paired || ddcIndex == RxDiagDdc(_boardKind))
        {
            if (_haveFirstRxDiagSeq && _lastRxDiagDdc == ddcIndex && seq != unchecked(_lastRxDiagSeq + 1))
                Interlocked.Increment(ref _droppedFrames);
            _haveFirstRxDiagSeq = true;
            _lastRxDiagDdc = ddcIndex;
            _lastRxDiagSeq = seq;
        }

        // Public Listening: IQ still in flight on a port that WAS a guest (or
        // the display DDC displaced by guests) must never fall back to the
        // operator's RX1 routing below. See IsStrayGuestPort.
        if (!paired && IsStrayGuestPort(ddcIndex))
        {
            Interlocked.Increment(ref _strayGuestIqDropped);
            return;
        }

        // 238 complex words hold either one ADC or 119 simultaneous ADC pairs.
        int samplesPerPacket = paired ? DiscoverySamplesPerPacket / 2 : DiscoverySamplesPerPacket;
        int sampleDoubles = DiscoverySamplesPerPacket * 2;
        // Pool the IQ buffer when a synchronous sink is attached (the normal DSP
        // path): OnIqFrame copies the samples inline (engine.FeedIq) and the
        // RxIqAvailable contract requires subscribers to copy, so the array is
        // dead the instant OnIqFrame returns and we recycle it in the finally
        // below. At 1536 kHz (~6.5k packets/s) this removes ~24 MB/s of Gen0
        // garbage whose GC pauses were a direct cause of worker stalls. The
        // channel fallback (no sink) hands the array to an async reader with no
        // return back-channel, so it keeps plain GC allocation.
        var sinkSnap = Volatile.Read(ref _rxSink);
        bool pooled = sinkSnap != null;
        double[] samples = pooled
            ? ArrayPool<double>.Shared.Rent(sampleDoubles)
            : new double[sampleDoubles];
        // 1/2^23 normalises int24 to [-1,+1]; the per-board correction is 1.0
        // for everything except Hermes@48 kHz (Brick2 quirk — see IqGainCorrection).
        double scale = (1.0 / 8388608.0) * IqGainCorrection(_boardKind, _sampleRateKhz);
        for (int i = 0; i < samplesPerPacket; i++)
        {
            int off = 16 + i * (paired ? 12 : 6);
            int iRaw = (buf[off] << 16) | (buf[off + 1] << 8) | buf[off + 2];
            if ((iRaw & 0x800000) != 0) iRaw |= unchecked((int)0xFF000000);
            int qRaw = (buf[off + 3] << 16) | (buf[off + 4] << 8) | buf[off + 5];
            if ((qRaw & 0x800000) != 0) qRaw |= unchecked((int)0xFF000000);
            samples[i * 2] = iRaw * scale;
            samples[i * 2 + 1] = qRaw * scale;
            if (paired)
            {
                int sourceOffset = off + 6;
                int si = (buf[sourceOffset] << 16) | (buf[sourceOffset + 1] << 8) | buf[sourceOffset + 2];
                int sq = (buf[sourceOffset + 3] << 16) | (buf[sourceOffset + 4] << 8) | buf[sourceOffset + 5];
                if ((si & 0x800000) != 0) si |= unchecked((int)0xFF000000);
                if ((sq & 0x800000) != 0) sq |= unchecked((int)0xFF000000);
                samples[samplesPerPacket * 2 + i * 2] = si * scale;
                samples[samplesPerPacket * 2 + i * 2 + 1] = sq * scale;
            }
        }

        // Map the incoming RX IQ stream to a logical receiver so the DSP can
        // route RX2 to its own channel without per-board DDC knowledge. Some
        // firmware uses source port 1035 + logical stream index (RX2 == 1);
        // other builds expose the DDC slot number (Orion/G2 RX2 == DDC3).
        var guestPlacement = ActiveGuestPlacement();
        Span<int> guestSlotByDdc = guestPlacement.Count > 0 ? stackalloc int[MaxRxDdc] : [];
        if (guestPlacement.Count > 0)
        {
            guestSlotByDdc.Fill(-1);
            for (int g = 0; g < guestPlacement.Count; g++)
            {
                int guestDdc = guestPlacement.FirstDdc + g;
                if (guestDdc < 3 || guestDdc >= RxDdcCapacity) break;
                guestSlotByDdc[guestDdc] = guestPlacement.Guests[g].Slot;
            }
        }
        int receiverIndex = ReceiverIndexForRxStream(
            ddcIndex,
            _boardKind,
            Volatile.Read(ref _rx2Enabled) != 0,
            Volatile.Read(ref _extraReceiverCount),
            diversitySourceEnabled: false,
            EffectiveDisplayDdcIndex(),
            guestSlotByDdc);

        var frame = new IqFrame(
            InterleavedSamples: new ReadOnlyMemory<double>(samples, 0, samplesPerPacket * 2),
            SampleCount: samplesPerPacket,
            SampleRateHz: _sampleRateKhz * 1000,
            Sequence: seq,
            TimestampNs: _stopwatch.ElapsedTicks * 1_000_000_000L / Stopwatch.Frequency,
            ReceiverIndex: paired ? 0 : receiverIndex,
            DiversitySourceSamples: paired
                ? new ReadOnlyMemory<double>(samples, samplesPerPacket * 2, samplesPerPacket * 2)
                : default);

        Interlocked.Increment(ref _totalFrames);
        // iter5: prefer the synchronous sink (snapshotted above) — bypasses the
        // Channel<T> hop that costs a TP wake-up per frame on the consumer.
        if (pooled)
        {
            try { sinkSnap!.OnIqFrame(in frame); }
            catch (Exception ex) { _log.LogError(ex, "p2.rx.sink_threw kind=iq"); }
            finally { ArrayPool<double>.Shared.Return(samples); }
        }
        else
        {
            _iqFrames.Writer.TryWrite(frame);
        }
    }

    // 1 Hz log throttle for hi-pri status. The first packet logs immediately
    // so a fresh connect produces a clear "we're seeing the radio's
    // telemetry" line; subsequent packets log at most once per second. Read
    // and written only on the RX thread, so plain ticks are fine.
    private long _lastHiPriLogTicks;

    /// <summary>
    /// Decode the Protocol-2 hi-priority status packet (UDP 1025). Field
    /// offsets mirror Thetis <c>network.c:689-716</c>:
    /// <list type="bullet">
    ///   <item>byte 0 — bit 0 PTT, bit 1 Dot, bit 2 Dash, bit 4 PLL locked, bit 7 sidetone</item>
    ///   <item>byte 1 — ADC0..7 overload bits</item>
    ///   <item>bytes 2..3 — exciter power ADC (BE u16)</item>
    ///   <item>bytes 10..11 — PA forward power ADC (BE u16)</item>
    ///   <item>bytes 18..19 — PA reverse power ADC (BE u16)</item>
    ///   <item>bytes 26..27 — hardware LEDs</item>
    ///   <item>bytes 35..38 — ADC0/ADC1 max magnitude</item>
    ///   <item>bytes 45..55 — supply volts, user ADCs, user digital input</item>
    /// </list>
    /// Pure function — exposed for unit tests against captured radio
    /// payloads. The power fields require the 0..19 range; newer diagnostic
    /// fields are decoded opportunistically when the payload reaches their
    /// offsets.
    /// </summary>
    public static P2TelemetryReading DecodeHiPriStatus(ReadOnlySpan<byte> buf)
    {
        ushort exciter = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(2, 2));
        ushort fwd = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(10, 2));
        ushort rev = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(18, 2));
        bool ptt = (buf[0] & 0x01) != 0;
        bool dot = (buf[0] & 0x02) != 0;
        bool dash = (buf[0] & 0x04) != 0;
        bool pll = (buf[0] & 0x10) != 0;
        bool sidetone = (buf[0] & 0x80) != 0;
        return new P2TelemetryReading(
            FwdAdc: fwd,
            RevAdc: rev,
            ExciterAdc: exciter,
            PttIn: ptt,
            PllLocked: pll,
            DotIn: dot,
            DashIn: dash,
            SidetoneActive: sidetone,
            AdcOverloadBits: buf.Length > 1 ? buf[1] : (byte)0,
            Adc0MaxMagnitude: ReadBeU16OrZero(buf, 35),
            Adc1MaxMagnitude: ReadBeU16OrZero(buf, 37),
            SupplyVoltsAdc: ReadBeU16OrZero(buf, 45),
            UserAdc0: ReadBeU16OrZero(buf, 53),
            UserAdc1: ReadBeU16OrZero(buf, 51),
            UserAdc2: ReadBeU16OrZero(buf, 49),
            UserAdc3: ReadBeU16OrZero(buf, 47),
            UserDigitalIn: buf.Length > 55 ? buf[55] : (byte)0,
            HardwareLeds: ReadBeU16OrZero(buf, 26));
    }

    private static ushort ReadBeU16OrZero(ReadOnlySpan<byte> buf, int offset) =>
        buf.Length >= offset + 2
            ? BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(offset, 2))
            : (ushort)0;

    // Radio packets folded into an earlier dispatch by the hi-priority
    // coalescer. Written and read only on the RX thread (1 Hz log line).
    private long _hiPriCoalescedPackets;
    private long _g2TxFifoUnderflowReports;
    private long _g2TxFifoPendingReports;
    private long _g2TxFifoLastLogTicks;
    private bool _g2TxFifoLogged;

    private void ObserveG2TxFifo(ReadOnlySpan<byte> payload, long nowTicks)
    {
        // Saturn P2_app/OutHighPriority.c: raw byte 30 bit 2 is DUC
        // underflow; bytes 35..36 hold the raw FIFO monitor count. This
        // payload excludes the four-byte sequence. Other 0x0A boards can
        // assign these extension bytes differently; never infer from board ID.
        if (_boardKind != HpsdrBoardKind.OrionMkII
            || (_variant != OrionMkIIVariant.G2 && _variant != OrionMkIIVariant.G2_1K)
            || payload.Length < 33) return;
        if ((payload[26] & 4) != 0)
        {
            _g2TxFifoUnderflowReports++;
            _g2TxFifoPendingReports++;
        }
        if (_g2TxFifoPendingReports == 0
            || (_g2TxFifoLogged && nowTicks - _g2TxFifoLastLogTicks < Stopwatch.Frequency)) return;
        _g2TxFifoLogged = true;
        _g2TxFifoLastLogTicks = nowTicks;
        _log.LogInformation("p2.g2.tx_fifo underflowReports={Reports} windowReports={Window} lastCountRaw={Count} mox={Mox}",
            _g2TxFifoUnderflowReports, _g2TxFifoPendingReports,
            BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(31, 2)), _moxOn);
        _g2TxFifoPendingReports = 0;
    }

    internal static HiPriStatusCoalescer CreateHiPriStatusCoalescer(int capacity) =>
        new(capacity, Stopwatch.Frequency * HiPriMaxHoldMs / 1000);

    /// <summary>
    /// RX-thread intake for one hi-priority status payload (the bytes after
    /// the 4-byte sequence header — Thetis network.c:531
    /// <c>memcpy(bufp, readbuf + 4, 56)</c>; reading the sequence bytes as
    /// exciter/fwd/rev was issue #174). Folds it into
    /// <paramref name="coalescer"/>; a payload carrying a different PTT / key
    /// / PLL / user-input state first flushes the pending one so no edge is
    /// ever merged away.
    /// </summary>
    internal void QueueHiPriStatusPacket(HiPriStatusCoalescer coalescer, ReadOnlySpan<byte> payload, long nowTicks)
    {
        Interlocked.Increment(ref _hiPriPackets);
        // Observe before latest-wins coalescing can erase a transient FIFO bit.
        ObserveG2TxFifo(payload, nowTicks);
        if (coalescer.HasPending && !coalescer.CanMerge(payload))
            FlushHiPriStatus(coalescer);
        coalescer.Add(payload, nowTicks);
    }

    /// <summary>
    /// Dispatch the pending hi-priority payload when the socket has no
    /// further datagram queued (the loop is current) or the hold cap has
    /// expired. While a backlog is still queued the newer packets behind it
    /// supersede this one, so dispatching it would only replay stale meter
    /// and protection data.
    /// </summary>
    internal void FlushHiPriStatusIfDue(HiPriStatusCoalescer coalescer, long nowTicks, bool moreDatagramsQueued)
    {
        if (!coalescer.HasPending) return;
        if (moreDatagramsQueued && !coalescer.HeldTooLong(nowTicks)) return;
        FlushHiPriStatus(coalescer);
    }

    private void FlushHiPriStatus(HiPriStatusCoalescer coalescer)
    {
        int packets = coalescer.PendingPacketCount;
        try
        {
            _hiPriCoalescedPackets += packets - 1;
            DispatchHiPriStatus(coalescer.Pending);
        }
        finally
        {
            coalescer.Clear();
        }
    }

    // FIONREAD: > 0 whenever at least one datagram is queued on every
    // platform (Windows / macOS report total bytes, Linux the next datagram).
    private static bool SocketHasQueuedDatagram(Socket sock)
    {
        try { return sock.Available > 0; }
        catch (SocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// Decode one (possibly coalesced) hi-priority payload via
    /// <see cref="DecodeHiPriStatus"/>, throttle-log at 1 Hz, and dispatch to
    /// <see cref="HiPriorityStatusPayloadReceived"/> and
    /// <see cref="TelemetryReceived"/> subscribers.
    /// </summary>
    private void DispatchHiPriStatus(ReadOnlySpan<byte> payload)
    {
        var reading = DecodeHiPriStatus(payload);

        var rawHandler = HiPriorityStatusPayloadReceived;
        if (rawHandler is not null)
        {
            try { rawHandler(payload.ToArray()); }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "p2.hi_pri.raw_handler threw");
            }
        }

        // Throttled log so an operator (or a rack-test session for #174) can
        // confirm the path is alive without spamming. Cadence matches P1's
        // `p1.tx.rate` line: one line / second while a stream is active.
        // Promoted to Information so `dotnet run` / journalctl renders it
        // without a debug-level config tweak — the operator's first
        // post-fix sanity check needs to be friction-free.
        long nowTicks = _stopwatch.ElapsedTicks;
        long elapsedMs = (nowTicks - _lastHiPriLogTicks) * 1000 / Stopwatch.Frequency;
        if (_lastHiPriLogTicks == 0 || elapsedMs >= 1000)
        {
            _lastHiPriLogTicks = nowTicks;
            _log.LogInformation(
                "p2.hi_pri.rx pkts={Pkts} coalesced={Coalesced} fwd={Fwd} rev={Rev} exc={Exc} ptt={Ptt} pll={Pll} ov=0x{Ov:X2} supply={Supply}",
                Interlocked.Read(ref _hiPriPackets),
                _hiPriCoalescedPackets,
                reading.FwdAdc, reading.RevAdc, reading.ExciterAdc,
                reading.PttIn, reading.PllLocked,
                reading.AdcOverloadBits, reading.SupplyVoltsAdc);
        }

        // Subscriber list is captured once so a handler that unsubscribes
        // mid-invocation doesn't NRE. Same pattern P1 uses.
        var handler = TelemetryReceived;
        if (handler is not null)
        {
            try { handler(reading); }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "p2.hi_pri.handler threw");
            }
        }
    }

    /// <summary>
    /// Test seam: run a hi-priority status body (the bytes that follow the
    /// 4-byte sequence header — i.e. payload[0] is the PTT/Dot/Dash/PLL byte)
    /// through the exact decode + dispatch path the UDP-1025 RX loop uses,
    /// raising <see cref="TelemetryReceived"/>. Lets higher layers
    /// integration-test the telemetry wiring (e.g. PTT-IN → MOX) against a real
    /// client instance without standing up a socket. Not a hot path.
    /// </summary>
    internal void RaiseHiPriStatusForTest(ReadOnlySpan<byte> bodyAfterSeqHeader)
    {
        Interlocked.Increment(ref _hiPriPackets);
        DispatchHiPriStatus(bodyAfterSeqHeader);
    }

    // PS-armed packet shape on UDP 1035: 16-byte header (4 seq, 8 timestamp,
    // 4 reserved) followed by 119 sample pairs at 12 bytes each (6B DDC0 +
    // 6B DDC1). 16 + 119*12 = 1444 = BufLen. We accumulate into the 1024-
    // sample paired buffers and emit a PsFeedbackFrame per full block.
    //
    // Sample layout per pair (big-endian, signed 24-bit), per pihpsdr
    // new_protocol.c:1615-1616:
    //   off+0..2 : DDC0 I  (PS_RX_FEEDBACK — post-PA coupler — pscc's "rx")
    //   off+3..5 : DDC0 Q
    //   off+6..8 : DDC1 I  (PS_TX_FEEDBACK — TX-DAC loopback — pscc's "tx")
    //   off+9..11: DDC1 Q
    private void HandlePsPairedPacket(byte[] buf)
    {
        var seq = BinaryPrimitives.ReadUInt32BigEndian(buf);
        // Read samplesperframe from the packet header (pihpsdr
        // new_protocol.c:2475). G2 at 192 kHz emits 238 samples/frame
        // = 119 pairs/packet — the prior hardcoded literal happened to
        // match. Defensive bounds check + fallback to 119 on any garbage
        // value keeps the decoder working if the radio reports something
        // unexpected (older firmware, future variants).
        int samplesPerFrame = (buf[14] << 8) | buf[15];
        int samplesPerPacket = samplesPerFrame / 2;
        if (samplesPerPacket <= 0 || samplesPerPacket > 200)
        {
            _log.LogWarning(
                "p2.psPaired bad samplesPerFrame={N}, falling back to 119",
                samplesPerFrame);
            samplesPerPacket = 119;
        }

        // Single-ADC PS wire instrumentation gate — computed once per packet
        // (see field block near _psBlockStartSeq). When true we track the peak
        // coupler/reference magnitudes in the decode loop below and emit a ~1 Hz
        // diagnostic. Dual-ADC boards also reach this method but are excluded by
        // ShouldLogSingleAdcPsWireDiag.
        bool g2eDiag = ShouldLogSingleAdcPsWireDiag(
            _boardKind, _psFeedbackEnabled, _moxOn || _tuneActive);

        // Consume a pending recovery-restart reset once per packet, not per
        // sample: the flag is set at most once per rare restart, and a packet
        // (~85 paired samples) is already finer than the >=200 ms stream gap
        // the reset guards, so per-packet granularity is semantically
        // identical while keeping the full-barrier Interlocked off the
        // per-sample RX hot path (matters on Raspberry Pi / arm64).
        if (Interlocked.Exchange(ref _psBlockResetPending, 0) == 1)
            _psBlockFill = 0;

        for (int i = 0; i < samplesPerPacket; i++)
        {
            int off = 16 + i * 12;
            // DecodePsPairForTest is the canonical mapping (DDC0=rx, DDC1=tx).
            // Reusing it here keeps the test-asserted contract identical to
            // the live decode path so the regression guard is real.
            var (sampleRxI, sampleRxQ, sampleTxI, sampleTxQ) =
                DecodePsPairForTest(new ReadOnlySpan<byte>(buf, off, 12));
            if (g2eDiag)
            {
                // Peak |coupler| (rx_I[0]) and |reference| (rx_I[NR]) as a cheap
                // max-of-|I|,|Q| — the level the next real-G2E bench needs to see.
                float couplerMag = MathF.Max(MathF.Abs(sampleRxI), MathF.Abs(sampleRxQ));
                float refMag = MathF.Max(MathF.Abs(sampleTxI), MathF.Abs(sampleTxQ));
                if (couplerMag > _g2ePsDiagPeakCoupler) _g2ePsDiagPeakCoupler = couplerMag;
                if (refMag > _g2ePsDiagPeakReference) _g2ePsDiagPeakReference = refMag;
            }
            _psRxI[_psBlockFill] = sampleRxI;
            _psRxQ[_psBlockFill] = sampleRxQ;
            _psTxI[_psBlockFill] = sampleTxI;
            _psTxQ[_psBlockFill] = sampleTxQ;

            if (_psBlockFill == 0) _psBlockStartSeq = seq;
            _psBlockFill++;

            if (_psBlockFill >= PsFeedbackBlockSize)
            {
                // Copy out — caller may reuse the buffers immediately.
                var txI = new float[PsFeedbackBlockSize];
                var txQ = new float[PsFeedbackBlockSize];
                var rxI = new float[PsFeedbackBlockSize];
                var rxQ = new float[PsFeedbackBlockSize];
                Array.Copy(_psTxI, txI, PsFeedbackBlockSize);
                Array.Copy(_psTxQ, txQ, PsFeedbackBlockSize);
                Array.Copy(_psRxI, rxI, PsFeedbackBlockSize);
                Array.Copy(_psRxQ, rxQ, PsFeedbackBlockSize);
                var psFrame = new PsFeedbackFrame(txI, txQ, rxI, rxQ, _psBlockStartSeq);
                // iter5: prefer the synchronous sink when attached.
                var psSinkSnap = Volatile.Read(ref _rxSink);
                if (psSinkSnap != null)
                {
                    try { psSinkSnap.OnPsFeedbackFrame(in psFrame); }
                    catch (Exception ex) { _log.LogError(ex, "p2.rx.sink_threw kind=psfb"); }
                }
                else
                {
                    _psFeedbackFrames.Writer.TryWrite(psFrame);
                }
                _psBlockFill = 0;
            }
        }

        if (g2eDiag)
        {
            _g2ePsDiagFramesInWindow++;
            MaybeEmitSingleAdcPsDiag();
        }
    }

    /// <summary>
    /// Emit the ~1 Hz HermesC10 (ANAN-G2E) PS wire diagnostic when the window has
    /// elapsed, then reset the window. Called from two places, both on the RX
    /// thread (no synchronisation needed): once per PS-paired packet in
    /// <see cref="HandlePsPairedPacket"/> (with <c>frames</c> already incremented),
    /// AND as a keyed heartbeat from the RX dispatch loop on every DDC0 packet
    /// during a keyed PS burst. The heartbeat is load-bearing for the bench: without
    /// it the line only prints when feedback pairs actually arrive, so a totally
    /// dead feedback path emits NOTHING and the tester cannot tell "zero frames"
    /// (routing/burst broken) from "frames but flat level" (byte-59 / pad too high).
    /// With it the tester always gets a line, and <c>frames=0</c> vs <c>frames=N,
    /// peakFb≈0</c> is the one-line discriminator (see the #1249 bench notes).
    /// </summary>
    private void MaybeEmitSingleAdcPsDiag()
    {
        long nowMs = Environment.TickCount64;
        if (_g2ePsDiagWindowStartMs == 0) _g2ePsDiagWindowStartMs = nowMs;
        if (nowMs - _g2ePsDiagWindowStartMs < 1000) return;

        // Mirrors the existing p1.tx.rate / p2.rxdiag 1 Hz cadence.
        //   arm     = byte 1363 = 0x02 (SyncRx[0][1]) is on the wire whenever this
        //             path runs;
        //   external= the operator's Internal/External feedback pick;
        //   bypass  = whether alex0 bit 11 (RX 1 Out) is actually routed on the wire
        //             for this keyed PS burst — the single-ADC G2E's ONLY tap path,
        //             now armed regardless of the Internal/External pick (#960);
        //   atten   = the byte-59 (Angelia_atten_Tx0) TX-time ADC attenuation the
        //             host is sending (stacks on the operator's external pad);
        //   frames  = DDC0 feedback packets on port 1035 in the window;
        //   peakFb / peakRef = de-interleaved coupler/reference magnitudes (0..1).
        // Read-only diagnostic.
        bool bypass = RoutesExternalPsFeedbackBypass(
                          _boardKind, _psFeedbackEnabled, _psFeedbackExternal)
                      && (_moxOn || _tuneActive);
        _log.LogInformation(
            "p2.ps.singleAdc arm={Arm} external={External} bypass={Bypass} atten={Atten} frames={Frames} peakFb={PeakFb:F4} peakRef={PeakRef:F4}",
            1, _psFeedbackExternal, bypass, _txStepAttnDb, _g2ePsDiagFramesInWindow,
            _g2ePsDiagPeakCoupler, _g2ePsDiagPeakReference);
        _g2ePsDiagWindowStartMs = nowMs;
        _g2ePsDiagFramesInWindow = 0;
        _g2ePsDiagPeakCoupler = 0f;
        _g2ePsDiagPeakReference = 0f;
    }

    /// <summary>
    /// Gate for the read-only HermesC10 (ANAN-G2E) PS wire instrumentation
    /// (<c>p2.ps.g2e</c>): emit ONLY on the ANAN-G2E, and only while PS feedback
    /// is armed AND transmit is asserted (the single-ADC time-mux burst is the
    /// only time DDC0 carries feedback). Deliberately excludes dual-ADC boards
    /// (which also reach the paired-packet decoder via
    /// <see cref="ReservesPsFeedbackDdcs"/>), so it is inert everywhere else.
    /// Pure predicate, no side effects — unit-testable without sockets.
    /// </summary>
    internal static bool ShouldLogSingleAdcPsWireDiag(
        HpsdrBoardKind board, bool psFeedbackEnabled, bool txKeyed)
        => TimeMuxesPsFeedbackOnDdc0(board) && psFeedbackEnabled && txKeyed;

    internal static bool ShouldLogG2ePsWireDiag(
        HpsdrBoardKind board, bool psFeedbackEnabled, bool txKeyed)
        => ShouldLogSingleAdcPsWireDiag(board, psFeedbackEnabled, txKeyed);

    private static int SignExtend24(int raw)
    {
        if ((raw & 0x800000) != 0) raw |= unchecked((int)0xFF000000);
        return raw;
    }

    /// <summary>
    /// Test seam — decode a single sample-pair from a PS paired packet and
    /// return the (rxI, rxQ, txI, txQ) destination assignments per the
    /// pihpsdr DDC0=RX_FEEDBACK / DDC1=TX_FEEDBACK contract. Used by tests
    /// to guard against re-introducing the round-1 swap bug.
    /// </summary>
    internal static (float rxI, float rxQ, float txI, float txQ)
        DecodePsPairForTest(ReadOnlySpan<byte> pair)
    {
        if (pair.Length < 12) throw new ArgumentException("pair must be 12 bytes", nameof(pair));
        const float scale = 1f / 8388608f;
        int d0i = SignExtend24((pair[0]  << 16) | (pair[1]  << 8) | pair[2]);
        int d0q = SignExtend24((pair[3]  << 16) | (pair[4]  << 8) | pair[5]);
        int d1i = SignExtend24((pair[6]  << 16) | (pair[7]  << 8) | pair[8]);
        int d1q = SignExtend24((pair[9]  << 16) | (pair[10] << 8) | pair[11]);
        // DDC0 -> rx, DDC1 -> tx.
        return (d0i * scale, d0q * scale, d1i * scale, d1q * scale);
    }

    public void Dispose()
    {
        try { StopAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
        DisposeGuestRetuneTimer();
        _txIqDiagnostics.Dispose();
        _sock?.Dispose();
        _sock = null;
        _speakerAudioEndpoint = null;
        _rxCts?.Dispose();
        _rxCts = null;
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        DisposeGuestRetuneTimer();
        _txIqDiagnostics.Dispose();
        _sock?.Dispose();
        _sock = null;
        _speakerAudioEndpoint = null;
        _rxCts?.Dispose();
        _rxCts = null;
    }

    private void DisposeGuestRetuneTimer()
    {
        lock (_guestDdcLock)
        {
            _guestRetunePending = false;
            _guestRetuneTimer?.Dispose();
            _guestRetuneTimer = null;
        }
    }

    private static void WriteBeU16(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)((value >> 8) & 0xff);
        buf[offset + 1] = (byte)(value & 0xff);
    }

    private static void WriteBeU32(byte[] buf, int offset, uint value)
    {
        buf[offset] = (byte)((value >> 24) & 0xff);
        buf[offset + 1] = (byte)((value >> 16) & 0xff);
        buf[offset + 2] = (byte)((value >> 8) & 0xff);
        buf[offset + 3] = (byte)(value & 0xff);
    }
}
