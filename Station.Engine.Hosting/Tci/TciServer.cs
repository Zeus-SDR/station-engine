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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using Microsoft.Extensions.Options;
using Zeus.Contracts;

namespace Zeus.Server.Tci;

/// <summary>
/// TCI (Transceiver Control Interface) server. Accepts ExpertSDR3-compatible
/// WebSocket clients on a dedicated Kestrel listener (default :40001) wired
/// in Program.cs via a port-branched middleware. Spoken by loggers (Log4OM,
/// N1MM+), digital-mode apps (JTDX, WSJT-X), and SDR display tools. Implements
/// TCI v1.8 per the ExpertSDR3 spec.
/// </summary>
// Hosted lifetime here only wires/unwires radio-event subscriptions and closes
// live sessions on shutdown — the HTTP accept loop lives in Kestrel, not here.
// (HttpListener on Windows needs a per-user urlacl for wildcard binds; Kestrel
// binds sockets directly, so clone-and-run works without elevation. See #30.)
public sealed class TciServer : IHostedService, IDisposable
{
    private readonly ILogger<TciServer> _log;
    private readonly TciOptions _options;
    private readonly TciListenerBinding _listener;
    private readonly RadioService _radio;
    private readonly TxService _tx;
    private readonly DspPipelineService _pipeline;
    private readonly TxMetersService _txMeters;
    private readonly SpotManager _spots;
    private readonly TxAudioIngest _txAudioIngest;
    private readonly CwEngine _cwEngine;
    private readonly CwSettingsStore _cwSettings;
    private readonly TransverterSettingsStore _transverterSettings;
    private readonly LayoutStore _layouts;
    private readonly ILoggerFactory _loggerFactory;
    // Whether the CW keyer had work (playing, aborting, or a message waiting)
    // at the last engine status, so cw_macros_empty fires once per drain and
    // not on every Idle-stays-Idle status broadcast. See CwQueueDrained.
    private bool _cwQueueBusy;

    private readonly ConcurrentDictionary<Guid, TciSession> _clients = new();
    private bool _subscribed;

    // TX_CHRONO demand-driven pacing — mirrors Thetis cmaster.serviceTCITxProtocol.
    // WSJT-X generates all FT8 audio as fast as TX_CHRONO arrives, so we MUST
    // pace at exactly real-time (1 chrono per 2048 samples @ 48 kHz = 42.6667 ms).
    // Integer-millisecond pacing would leave a 1.6% rate error, so compute the
    // spacing in stopwatch ticks (sub-ms) and pace off a monotonic Stopwatch so
    // DateTime jumps can't disturb TX timing.
    internal const int TciTxBlockSamples = 2048;
    internal const int TciTxBlockRate = 48000;
    internal const int TciTxBurstCount = 3;
    internal static readonly long TciTxChronoSpacingSwTicks =
        (long)Math.Round((double)TciTxBlockSamples * Stopwatch.Frequency / TciTxBlockRate);

    private int _tciTxSamplesInPipeline;
    private long _tciTxLastChronoSwTicks;
    private readonly Stopwatch _txChronoClock = new();
    private readonly object _tciTxStateLock = new();
    private Timer? _txChronoTimer;

    internal void NotifyTxAudioQueued(int monoSamplesQueued)
    {
        lock (_tciTxStateLock)
        {
            _tciTxSamplesInPipeline += monoSamplesQueued;
        }
    }

    internal void NotifyWdspConsumed(int monoSamplesConsumed)
    {
        lock (_tciTxStateLock)
        {
            _tciTxSamplesInPipeline = Math.Max(0, _tciTxSamplesInPipeline - monoSamplesConsumed);
        }
    }

    public TciServer(
        IOptions<TciOptions> options,
        TciListenerBinding listener,
        RadioService radio,
        TxService tx,
        DspPipelineService pipeline,
        TxMetersService txMeters,
        SpotManager spots,
        TxAudioIngest txAudioIngest,
        CwEngine cwEngine,
        CwSettingsStore cwSettings,
        TransverterSettingsStore transverterSettings,
        LayoutStore layouts,
        ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger<TciServer>();
        _options = options.Value;
        _listener = listener;
        _radio = radio;
        _tx = tx;
        _pipeline = pipeline;
        _txMeters = txMeters;
        _spots = spots;
        _txAudioIngest = txAudioIngest;
        _cwEngine = cwEngine;
        _cwSettings = cwSettings;
        _transverterSettings = transverterSettings;
        _layouts = layouts;
        _loggerFactory = loggerFactory;
    }

    public int ClientCount => _clients.Count;

    public Task StartAsync(CancellationToken ct)
    {
        if (!_listener.IsActive)
        {
            if (_listener.Error is null)
                _log.LogInformation("tci.disabled (set Tci:Enabled=true to enable)");
            else
                _log.LogWarning("tci.listener.inactive error={Error}", _listener.Error);
            return Task.CompletedTask;
        }

        _radio.StateChanged += OnRadioStateChanged;
        _radio.Connected += OnRadioConnected;
        _radio.Disconnected += OnRadioDisconnected;
        _radio.PreampChanged += OnPreampChanged;
        _radio.MoxChanged += OnMoxChanged;
        _pipeline.RxMeterUpdated += OnRxMeterUpdated;
        _pipeline.RxIqAvailable += OnRxIqAvailable;
        _pipeline.ReceiverAudioAvailable += OnRxAudioAvailable;
        _txMeters.TxMetersUpdated += OnTxMetersUpdated;
        _cwEngine.Status += OnCwEngineStatus;
        _transverterSettings.Changed += OnTransverterSettingsChanged;
        _layouts.ActiveTransverterEnabledChanged += OnActiveTransverterEnabledChanged;
        _subscribed = true;

        _log.LogInformation("tci.listening bind={Bind} port={Port}", _listener.BindAddress, _listener.Port);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_subscribed)
        {
            _radio.StateChanged -= OnRadioStateChanged;
            _radio.Connected -= OnRadioConnected;
            _radio.Disconnected -= OnRadioDisconnected;
            _radio.PreampChanged -= OnPreampChanged;
            _radio.MoxChanged -= OnMoxChanged;
            _pipeline.RxMeterUpdated -= OnRxMeterUpdated;
            _pipeline.RxIqAvailable -= OnRxIqAvailable;
            _pipeline.ReceiverAudioAvailable -= OnRxAudioAvailable;
            _txMeters.TxMetersUpdated -= OnTxMetersUpdated;
            _cwEngine.Status -= OnCwEngineStatus;
            _transverterSettings.Changed -= OnTransverterSettingsChanged;
            _layouts.ActiveTransverterEnabledChanged -= OnActiveTransverterEnabledChanged;
            _subscribed = false;
        }

        StopTciTxService();

        _log.LogInformation("tci.stopping active={Count}", _clients.Count);

        foreach (var session in _clients.Values)
        {
            session.Dispose();
        }
        _clients.Clear();

        await Task.CompletedTask;
    }

    /// <summary>
    /// Handle an incoming HTTP request on the TCI listener port. Upgrades to a
    /// WebSocket, registers a session, and runs it to completion. Invoked from
    /// the port-branch middleware in Program.cs.
    /// </summary>
    public async Task AcceptAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        WebSocket ws;
        try
        {
            ws = await context.WebSockets.AcceptWebSocketAsync(CreateWebSocketAcceptContext());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "tci websocket upgrade failed");
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }

        var id = Guid.NewGuid();
        var sessionLog = _loggerFactory.CreateLogger<TciSession>();
        var session = new TciSession(
            id,
            ws,
            sessionLog,
            _radio,
            _tx,
            _pipeline,
            _spots,
            _options,
            _cwEngine,
            _cwSettings,
            _txAudioIngest,
            this,
            _transverterSettings,
            _layouts);

        _clients[id] = session;
        _log.LogInformation("tci.client.connected id={Id} total={Count}", id, _clients.Count);

        try
        {
            await session.RunAsync(context.RequestAborted);
        }
        finally
        {
            _clients.TryRemove(id, out _);
            session.Dispose();
            _log.LogInformation("tci.client.disconnected id={Id} total={Count}", id, _clients.Count);
        }
    }

    internal static WebSocketAcceptContext CreateWebSocketAcceptContext() => new()
    {
        // Naive TCI clients can drop on unsolicited control frames; #1401's
        // disconnect cadence matched the inherited 20 s WebSocket keepalive.
        KeepAliveInterval = TimeSpan.Zero,
    };

    // --- Event handlers: broadcast state changes to all connected clients ---

    private int _lastBroadcastAttenDb = int.MinValue;
    private StateDto? _lastBroadcastState;
    private FrequencyBroadcast? _lastFrequencyBroadcast;
    private readonly object _broadcastDiffSync = new();

    // Snapshot of the frequency frames last pushed to TCI clients. RadioService
    // raises StateChanged for any state mutation — including an idempotent
    // external VFO set that lands on the frequency the radio is already on —
    // and every raise previously re-emitted the full vfo/dds/tx_frequency
    // block. A logger that echoes the frequency back (Log4OM, N1MM+ in TCI
    // control mode) then sees Zeus resend it, resends its own copy, and the two
    // ping-pong: the client's frequency field flickers and the session floods.
    // Suppress unchanged frequency frames on the ordinary StateChanged path so
    // an unchanged frequency never leaves the server. Transverter / layout
    // changes (includeVfoLimits:true) still force a full re-broadcast.
    private readonly record struct FrequencyBroadcast(
        long Vfo00,
        long Vfo01,
        long Dds0,
        long Vfo10,
        long Vfo11,
        long Dds1,
        long TxFrequency,
        bool Rx2Enabled,
        bool TxUsesVfoB);

    private void OnRadioStateChanged(StateDto state)
    {
        // RadioService raises StateChanged outside its mutation lock, so two
        // client commands can land here concurrently. Serialize diff + latch +
        // enqueue so clients never receive the field pushes out of order
        // (Broadcast only enqueues to per-session send queues — cheap).
        lock (_broadcastDiffSync)
        {
            foreach (var cmd in TciStateBroadcast.DiffCommands(_lastBroadcastState, state))
                Broadcast(cmd);
            _lastBroadcastState = state;
        }

        BroadcastFrequencyState(state, includeVfoLimits: false);

        // Mode and filter are less frequent — send immediately
        string tciMode = TciProtocol.ModeToTci(state.Mode);
        var rx2 = state.Rx2();
        Broadcast(TciProtocol.Command("modulation", 0, tciMode));
        Broadcast(TciProtocol.Command("modulation", 1, TciProtocol.ModeToTci(rx2.Mode)));
        Broadcast(TciProtocol.Command("rx_filter_band", 0, state.FilterLowHz, state.FilterHighHz));
        Broadcast(TciProtocol.Command("rx_filter_band", 1, rx2.FilterLowHz, rx2.FilterHighHz));

        // IF limits on sample rate change
        int halfRate = state.SampleRate / 2;
        Broadcast(TciProtocol.Command("if_limits", -halfRate, halfRate));

        // Step attenuator change → rx_step_att_ex (spec §5.4 S→C push)
        if (state.AttenDb != _lastBroadcastAttenDb)
        {
            _lastBroadcastAttenDb = state.AttenDb;
            Broadcast(TciProtocol.Command("rx_step_att_ex", 0, state.AttenDb));
        }
    }

    private void OnTransverterSettingsChanged() =>
        BroadcastFrequencyState(_radio.Snapshot(), includeVfoLimits: true);

    private void OnActiveTransverterEnabledChanged(string radioKey, bool enabled)
    {
        if (string.Equals(
                radioKey,
                _radio.ConnectedBoardKind.ToString(),
                StringComparison.Ordinal))
            BroadcastFrequencyState(_radio.Snapshot(), includeVfoLimits: true);
    }

    private void BroadcastFrequencyState(StateDto state, bool includeVfoLimits)
    {
        var transverter = _transverterSettings.GetForConnectedRadio(_layouts, _radio);

        var next = new FrequencyBroadcast(
            Vfo00: state.VfoHz,
            Vfo01: RadioFrequencyResolver.TxDialFrequencyHz(state),
            Dds0: TciSession.EffectiveReceiverLoHz(state, 0),
            Vfo10: TciSession.ResolveVfoChannelHz(state, 1, 0),
            Vfo11: TciSession.ResolveVfoChannelHz(state, 1, 1),
            Dds1: TciSession.EffectiveReceiverLoHz(state, 1),
            TxFrequency: RadioFrequencyResolver.TxFrequencyHz(state),
            Rx2Enabled: state.Rx2Enabled,
            TxUsesVfoB: TciExtendedFrequency.TxUsesVfoB(state));

        // Transverter / layout switches (includeVfoLimits:true) intentionally
        // re-affirm the dial under the new profile context, so force a full
        // re-broadcast. Otherwise only emit the frames whose value actually
        // changed, so an idempotent StateChanged doesn't echo the frequency
        // back to loggers (see FrequencyBroadcast).
        lock (_broadcastDiffSync)
        {
            var last = _lastFrequencyBroadcast;
            bool force = includeVfoLimits || last is null;

            // VFO/DDS events can fire rapidly during tuning, so retain the
            // existing per-session coalescing. State is already operator-facing
            // external RF; IF translation belongs exclusively to the hardware
            // egress seam.
            if (force || last!.Value.Vfo00 != next.Vfo00)
                BroadcastRateLimited("vfo:0,0", TciProtocol.Command("vfo", 0, 0, next.Vfo00));
            if (force || last!.Value.Vfo01 != next.Vfo01)
                BroadcastRateLimited("vfo:0,1", TciProtocol.Command("vfo", 0, 1, next.Vfo01));
            if (force || last!.Value.Dds0 != next.Dds0)
                BroadcastRateLimited("dds:0", TciProtocol.Command("dds", 0, next.Dds0));
            if (force || last!.Value.Vfo10 != next.Vfo10)
                BroadcastRateLimited("vfo:1,0", TciProtocol.Command("vfo", 1, 0, next.Vfo10));
            if (force || last!.Value.Vfo11 != next.Vfo11)
                BroadcastRateLimited("vfo:1,1", TciProtocol.Command("vfo", 1, 1, next.Vfo11));
            if (force || last!.Value.Dds1 != next.Dds1)
                BroadcastRateLimited("dds:1", TciProtocol.Command("dds", 1, next.Dds1));
            if (force || last!.Value.TxFrequency != next.TxFrequency)
                Broadcast(TciProtocol.Command("tx_frequency", next.TxFrequency));
            if (force
                || last!.Value.TxFrequency != next.TxFrequency
                || last!.Value.Rx2Enabled != next.Rx2Enabled
                || last!.Value.TxUsesVfoB != next.TxUsesVfoB)
                Broadcast(TciExtendedFrequency.Command(
                    next.TxFrequency, next.Rx2Enabled, next.TxUsesVfoB));

            _lastFrequencyBroadcast = next;
        }

        if (includeVfoLimits)
        {
            long minimumVfoHz = TransverterFrequencyConverter.MinimumRadioFrequencyHz;
            long maximumVfoHz = TransverterFrequencyConverter.MaximumRadioFrequencyHz;
            if (transverter.Enabled
                && TransverterFrequencyConverter.TryResolveActiveBand(transverter, out var activeBand))
            {
                minimumVfoHz = activeBand.BeginFrequencyHz;
                maximumVfoHz = activeBand.EndFrequencyHz;
            }
            Broadcast(TciProtocol.Command(
                "vfo_limits",
                minimumVfoHz,
                maximumVfoHz));
        }
    }

    private void OnPreampChanged(bool on)
    {
        // rx_preamp_att_ex:<rx>,<int>  — combined preamp/attenuator push.
        // Spec format is loose; emit a single int (1=preamp on, 0=off).
        Broadcast(TciProtocol.Command("rx_preamp_att_ex", 0, on ? 1 : 0));
    }

    private void OnRadioConnected(Protocol1.IProtocol1Client client)
    {
        // A new radio session may re-affirm the same dial; clear the frequency
        // diff so the first post-connect StateChanged re-broadcasts in full.
        lock (_broadcastDiffSync) _lastFrequencyBroadcast = null;
        Broadcast(TciProtocol.Command("start"));
    }

    private void OnRadioDisconnected()
    {
        lock (_broadcastDiffSync) _lastFrequencyBroadcast = null;
        Broadcast(TciProtocol.Command("stop"));
    }

    private void OnRxMeterUpdated(int channelId, double dbm)
    {
        // TCI rx_smeter event: rx_smeter:<rx>,<chan>,<dbm>
        // Rate-limited to avoid flooding during rapid meter updates
        BroadcastRateLimited($"rx_smeter:0,{channelId}", TciProtocol.Command("rx_smeter", 0, channelId, (int)Math.Round(dbm)));

        // Spec §5.6 rx_channel_sensors:<rx>,...,<dBm> — combined-frame
        // telemetry, sent only to clients that opted in via rx_sensors_enable.
        if (_clients.IsEmpty) return;
        int dbmRounded = (int)Math.Round(dbm);
        var frame = TciProtocol.Command("rx_channel_sensors", 0, channelId, dbmRounded);
        foreach (var session in _clients.Values)
        {
            if (session.WantsRxSensors) session.Send(frame);
        }
    }

    private void OnRxIqAvailable(int receiver, int sampleRateHz, ReadOnlyMemory<double> interleavedIQ)
    {
        // The pooled IQ buffer is only valid for the duration of this call.
        // Build the binary frame synchronously (which copies samples into a
        // freshly allocated byte[]) so the enqueued payload outlives the buffer.
        if (_clients.IsEmpty) return;

        // Cheap pre-flight: skip the allocate+copy if no client wants this RX.
        bool anyWants = false;
        foreach (var session in _clients.Values)
        {
            if (session.WantsIqStream(receiver)) { anyWants = true; break; }
        }
        if (!anyWants) return;

        var payload = TciStreamPayload.BuildIqFromDoubles(receiver, sampleRateHz, interleavedIQ.Span);
        foreach (var session in _clients.Values)
        {
            if (session.WantsIqStream(receiver))
                session.SendBinary(payload);
        }
    }

    private void OnRxAudioAvailable(int receiver, int sampleRateHz, ReadOnlyMemory<float> samples)
    {
        if (_clients.IsEmpty) return;

        foreach (var session in _clients.Values)
        {
            if (session.TryBuildRxAudioFrame(receiver, sampleRateHz, samples.Span, out var payload)
                && payload is not null)
                session.SendBinary(payload);
        }
    }

    private void OnTxMetersUpdated(float fwdWatts, float refWatts, float swr, float alcPk, float alcGr)
    {
        // Standalone TX meter events broadcast to all clients
        // tx_power:<watts> — forward power
        var fwdStr = fwdWatts.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        Broadcast(TciProtocol.Command("tx_power", fwdStr));
        // tx_forward_power:<watts> — alias many clients listen for
        Broadcast(TciProtocol.Command("tx_forward_power", fwdStr));
        // tx_swr:<ratio> — SWR ratio (e.g. 1.5 for 1.5:1)
        var swrStr = swr.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        Broadcast(TciProtocol.Command("tx_swr", swrStr));
        Broadcast(TciProtocol.Command("swr", swrStr));
        // tx_alc:<percent> — ALC gain reduction as percentage (0-100)
        int alcPct = alcGr > 0 ? Math.Min(100, (int)Math.Round(alcGr * 10)) : 0;
        Broadcast(TciProtocol.Command("tx_alc", alcPct));

        // Spec §5.6 tx_sensors:<channel>,<mic_db>,<fwd_pwr>,<rev_pwr>,<swr>
        // Combined-frame TX telemetry, sent only to clients that opted in via
        // tx_sensors_enable. mic_db isn't carried in TxMetersUpdated; emit 0.
        if (_clients.IsEmpty) return;
        var refStr = refWatts.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        var frame = TciProtocol.Command(
            "tx_sensors",
            0, 0,
            fwdStr,
            refStr,
            swrStr);
        foreach (var session in _clients.Values)
        {
            if (session.WantsTxSensors) session.Send(frame);
        }
    }

    private void OnCwEngineStatus(CwEngineStatus status)
    {
        // Per the ExpertSDR3 TCI 2.0 spec, cw_macros_empty notifies clients
        // that the keyer / macro queue has drained — used by contest loggers
        // to know when a CQ macro finished so they can start a listening
        // window. Engine statuses are emitted one at a time (CwEngine holds
        // its emit lock while notifying), so the busy flag needs no lock.
        if (CwQueueDrained(ref _cwQueueBusy, status))
        {
            Broadcast(TciProtocol.Command("cw_macros_empty"));
        }
    }

    /// <summary>
    /// The cw_macros_empty edge: the keyer had work and now has none. Work is
    /// any non-Idle state or a queued message. A refusal mid-queue is Idle
    /// with messages still waiting, so it keeps the queue busy, and the drain
    /// is reported when the last message finishes, aborts or is refused,
    /// even if the status before it was already Idle.
    /// </summary>
    internal static bool CwQueueDrained(ref bool queueBusy, CwEngineStatus status)
    {
        bool wasBusy = queueBusy;
        queueBusy = status.State != CwEngineState.Idle || status.QueueDepth > 0;
        return wasBusy && !queueBusy;
    }

    /// <summary>
    /// Broadcast a command to all connected clients immediately.
    /// </summary>
    private void Broadcast(string commandLine)
    {
        if (_clients.IsEmpty) return;
        foreach (var session in _clients.Values)
        {
            session.Send(commandLine);
        }
    }

    /// <summary>
    /// Broadcast a rate-limited command (VFO/DDS) to all connected clients.
    /// </summary>
    private void BroadcastRateLimited(string key, string commandLine)
    {
        if (_clients.IsEmpty) return;
        foreach (var session in _clients.Values)
        {
            session.SendRateLimited(key, commandLine);
        }
    }

    // --- TX_CHRONO emitter ---
    //
    // Per spec §3.4, the server sends TX_CHRONO sync frames during TX so
    // the client knows to upload another TX audio block. Without this, a
    // well-behaved client (e.g. ExpertSDR3, hams using JTDX-via-TCI) waits
    // for chrono before sending the next mic buffer.
    //
    // The timer fires only while MOX is on AND there's at least one session
    // with TX source = TCI; otherwise the timer is parked. Frame body is
    // empty; each session's header asks for one block in its negotiated format
    // (TciSession.SendTxChronoIfTxSource). The receiver field carries 0 since
    // Zeus is single-transceiver.

    private void OnMoxChanged(bool moxOn)
    {
        if (moxOn) StartTciTxService();
        else StopTciTxService();
    }

    private void StartTciTxService()
    {
        if (_txChronoTimer is not null) return;
        _txChronoClock.Restart();
        lock (_tciTxStateLock)
        {
            _tciTxSamplesInPipeline = 0;
            // Seed one spacing in the past so the first timer fire sends one
            // chrono. Any larger initial debt would dump the burst-cap on the
            // very first tick, which WSJT-X can't usefully consume before MOX
            // is fully up.
            _tciTxLastChronoSwTicks = _txChronoClock.ElapsedTicks - TciTxChronoSpacingSwTicks;
        }
        // Service the queue at ~half the spacing so a single late OS tick can
        // still be caught up by the next one without burning the burst budget.
        // The actual chrono cadence is enforced by the stopwatch math inside
        // ServiceTciTxProtocol, not by this period.
        const int ServiceIntervalMs = 20;
        _txChronoTimer = new Timer(_ => ServiceTciTxProtocol(), null, ServiceIntervalMs, ServiceIntervalMs);
        _txAudioIngest.SetWdspConsumedCallback(NotifyWdspConsumed);
        _log.LogDebug("tci.tx.chrono started (demand-driven, spacingTicks={Ticks})", TciTxChronoSpacingSwTicks);
    }

    private void StopTciTxService()
    {
        var t = Interlocked.Exchange(ref _txChronoTimer, null);
        if (t is null) return;
        t.Dispose();
        _txAudioIngest.SetWdspConsumedCallback(null);
        lock (_tciTxStateLock)
        {
            _tciTxSamplesInPipeline = 0;
        }
        _log.LogDebug("tci.tx.chrono stopped");
    }

    private void ServiceTciTxProtocol()
    {
        if (!_tx.IsMoxOn || _clients.IsEmpty) return;

        int sent = 0;
        while (sent < TciTxBurstCount)
        {
            long nowTicks = _txChronoClock.ElapsedTicks;
            int transportBacklogSamples = _pipeline.TxTransportBacklogSamples48k();
            lock (_tciTxStateLock)
            {
                if (!TryAdvanceTxChrono(nowTicks, transportBacklogSamples,
                        _tciTxSamplesInPipeline, ref _tciTxLastChronoSwTicks))
                    break;
            }

            foreach (var session in _clients.Values)
            {
                session.SendTxChronoIfTxSource();
            }
            sent++;
        }
    }

    internal static bool TryAdvanceTxChrono(long nowTicks, int transportBacklogSamples,
        int samplesInPipeline, ref long lastChronoTicks)
    {
        // WDSP consumes TCI input synchronously; its counter does not measure
        // IQ still waiting for the radio. Stop requesting at one queued block.
        // The P2 sender pulls ~5 packets into its radio-FIFO model at once,
        // so one in-flight chunk reads ~1700 samples and normal pacing
        // continues; the gate engages only once more than a chunk piles up.
        if (transportBacklogSamples >= TciTxBlockSamples)
        {
            // Owe at most one chrono when the gate reopens: the backlog is
            // still just under one block then, and a full burst on top of it
            // would overrun the P2 timing-exact queue cap and drop audio.
            lastChronoTicks = Math.Max(lastChronoTicks,
                nowTicks - TciTxChronoSpacingSwTicks);
            return false;
        }

        // Keep the stopwatch rate ceiling and the legacy pre-WDSP guard,
        // including the original behaviour when transport backlog is unknown.
        if (nowTicks - lastChronoTicks < TciTxChronoSpacingSwTicks || samplesInPipeline > 4800)
            return false;

        // Fixed increments preserve fractional credit across uneven OS ticks.
        lastChronoTicks += TciTxChronoSpacingSwTicks;
        return true;
    }

    public void Dispose()
    {
        StopTciTxService();
        foreach (var session in _clients.Values)
        {
            session.Dispose();
        }
        _clients.Clear();
    }
}
