// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Douglas J. Cerrato (KB2UKA) and contributors.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Station.AudioRing;
using Zeus.Contracts;

namespace Zeus.Server;

public delegate void ProductPluginTxAudioSink(ReadOnlySpan<float> block48k);
internal delegate void PublicListenerTxAudioSink(ReadOnlySpan<float> block48k, MicBlockValidity validity);
public delegate bool ProductPluginMonitorAudioSink(ReadOnlySpan<float> block48k);

/// <summary>
/// Engine-owned Wave-P2 audio/keying boundary. Every shared-memory resource is
/// lease-scoped and inert until its liveness request is attached. Capture is a
/// nonblocking copy; injection and keying additionally require an in-memory
/// operator arm that is destroyed with the lease.
/// </summary>
public sealed class ProductPluginAudioPort : IDisposable
{
    internal const string PublicListenerIdentity = "public-listener";
    internal static readonly TimeSpan PendingLeaseLifetime = TimeSpan.FromSeconds(5);
    private static readonly long BlockTicks =
        Stopwatch.Frequency * AudioRingProtocol.BlockPeriodMilliseconds / 1000L;
    private static readonly TimeSpan LeasePumpPeriod = TimeSpan.FromMilliseconds(2);
    private static readonly TimeSpan LeaseHeartbeatPeriod = TimeSpan.FromMilliseconds(100);
    private static readonly long PublicListenerKeyLimitTicks = 60 * Stopwatch.Frequency;
    // How many consecutive delivery boundaries a keyed TX session may miss
    // before the port treats the producer as dead and revokes it. One missed
    // block is almost always scheduler jitter on a loaded machine, not a dead
    // producer (the one-block prefetch slack provably burns down a few
    // seconds into every transmission in the field: 2026-07-23 FT8 TX cut at
    // ~8 s, twice, then key-409s forever). While tolerated, the pump emits a
    // silence block per missed boundary so the keyed transmission keeps RF
    // continuity and the sequencer's one stage still airs in full. 12 blocks
    // = 240 ms absorbs real-world stalls yet still revokes a truly dead
    // producer within a quarter second.
    internal const int MaxToleratedUnderflowBlocks = 12;
    /// <summary>Wire name of the clean RX data tap (capture attach field "tap").</summary>
    public const string DataTapName = "data";
    private static readonly float[] UnderflowSilenceBlock =
        new float[AudioRingProtocol.NominalSamplesPerBlock];

    private readonly object _gate = new();
    private readonly ILogger<ProductPluginAudioPort> _log;
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly CaptureSession?[] _rxCapture = new CaptureSession?[WireContract.MaxReceivers];
    private CaptureSession? _txMicCapture;
    private InjectionSession? _localMonitorInjection;
    private InjectionSession? _txInjection;
    private InjectionSession? _keyedSession;
    private ProductPluginTxAudioSink? _txSink;
    private PublicListenerTxAudioSink? _publicListenerTxSink;
    private long _publicListenerAudioGeneration;
    private readonly Func<long, long, bool> _publicListenerAudioIsCurrent;
    private ProductPluginMonitorAudioSink? _monitorSink;
    private Action<bool>? _txActiveSink;
    private Func<long, bool, bool>? _txSpeechBypassSink;
    private TxService? _subscribedTx;
    private long _droppedCaptureBlocks;
    private long _droppedInjectionBlocks;
    private long _invalidInjectionBlocks;
    private bool _disposed;
    private long _keyGeneration;

    internal Action? KeyReservedForTest { get; set; }
    internal Action? KeyActionEnteredForTest { get; set; }
    internal Action? RevokedDrainEnteredForTest { get; set; }

    public ProductPluginAudioPort(ILogger<ProductPluginAudioPort> log)
    {
        _log = log;
        _publicListenerAudioIsCurrent = (generation, _) =>
            generation == Volatile.Read(ref _publicListenerAudioGeneration);
    }

    public ProductPluginAudioSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new ProductPluginAudioSnapshot(
                    CaptureLeases: _sessions.Values.Count(s => s is CaptureSession && s.IsLeased),
                    InjectionLeases: _sessions.Values.Count(s => s is InjectionSession && s.IsLeased),
                    Armed: _sessions.Values.OfType<InjectionSession>().Any(s => s.Armed),
                    Keyed: _keyedSession is not null,
                    DroppedCaptureBlocks: Interlocked.Read(ref _droppedCaptureBlocks),
                    DroppedInjectionBlocks: Interlocked.Read(ref _droppedInjectionBlocks),
                    InvalidInjectionBlocks: Interlocked.Read(ref _invalidInjectionBlocks));
            }
        }
    }

    public void ConfigureTxSink(ProductPluginTxAudioSink? sink) =>
        Interlocked.Exchange(ref _txSink, sink);

    internal void ConfigurePublicListenerTxSink(PublicListenerTxAudioSink? sink) =>
        Volatile.Write(ref _publicListenerTxSink, sink);

    public void ConfigureLocalMonitorSink(ProductPluginMonitorAudioSink? sink) =>
        Interlocked.Exchange(ref _monitorSink, sink);

    public void ConfigureTxActiveSink(Action<bool>? sink) =>
        Interlocked.Exchange(ref _txActiveSink, sink);

    /// <summary>Configure the engine-owned switch that bypasses speech-only TX
    /// processing for an injection lease that explicitly requests linear audio.
    /// The default attachment never raises this switch.</summary>
    public void ConfigureTxSpeechBypassSink(Func<long, bool, bool>? sink) =>
        Interlocked.Exchange(ref _txSpeechBypassSink, sink);

    public bool TryCreateCaptureAttachment(
        ProductPluginCaptureAttachRequest request,
        out ProductPluginAudioAttachResponse? response,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        response = null;
        if (!ValidateIdentity(request.Name, request.Version, out error)) return false;

        ProductPluginCaptureSource source;
        int receiver;
        ProductPluginRxTap tap;
        if (request.Tap is null)
            tap = ProductPluginRxTap.Processed;
        else if (string.Equals(request.Tap, DataTapName, StringComparison.Ordinal))
            tap = ProductPluginRxTap.Data;
        else
        {
            error = $"tap must be omitted or \"{DataTapName}\"";
            return false;
        }
        if (string.Equals(request.Source, "rx-audio", StringComparison.Ordinal))
        {
            if (request.Receiver is not int requestedReceiver
                || requestedReceiver < 0
                || requestedReceiver >= WireContract.MaxReceivers)
            {
                error = $"rx-audio receiver must be between 0 and {WireContract.MaxReceivers - 1}";
                return false;
            }
            source = ProductPluginCaptureSource.RxAudio;
            receiver = requestedReceiver;
        }
        else if (string.Equals(request.Source, "tx-mic", StringComparison.Ordinal)
                 && request.Receiver is null
                 && tap == ProductPluginRxTap.Processed)
        {
            source = ProductPluginCaptureSource.TxMic;
            receiver = -1;
        }
        else
        {
            error = tap == ProductPluginRxTap.Data
                ? $"the {DataTapName} tap is only valid for rx-audio with a receiver"
                : "capture source must be rx-audio with a receiver or tx-mic without one";
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((source == ProductPluginCaptureSource.RxAudio && _rxCapture[receiver] is not null)
                || (source == ProductPluginCaptureSource.TxMic && _txMicCapture is not null))
            {
                error = "the requested capture source is already attached or negotiating";
                return false;
            }

            var session = new CaptureSession(
                Guid.NewGuid().ToString("N"), request.Name, request.Version,
                AudioRingOwner.Create(), source, receiver, tap);
            AddPendingLocked(session);
            if (source == ProductPluginCaptureSource.RxAudio)
                Volatile.Write(ref _rxCapture[receiver], session);
            else
                Volatile.Write(ref _txMicCapture, session);
            response = new ProductPluginAudioAttachResponse(
                session.LeaseId,
                session.Owner.Endpoint,
                AppliedTap: tap == ProductPluginRxTap.Data ? DataTapName : null);
            error = null;
            return true;
        }
    }

    public bool TryCreateInjectionAttachment(
        ProductPluginInjectionAttachRequest request,
        out ProductPluginAudioAttachResponse? response,
        out string? error) =>
        TryCreateInjectionAttachment(request, publicListener: false, out response, out error);

    internal bool TryCreatePublicListenerInjectionAttachment(
        ProductPluginInjectionAttachRequest request,
        out ProductPluginAudioAttachResponse? response,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Destination != "tx" || request.Name != PublicListenerIdentity)
        {
            response = null;
            error = "public listener injection requires the public-listener identity and tx destination";
            return false;
        }
        return TryCreateInjectionAttachment(request with
        {
            BypassSpeechProcessing = false,
            ReplayLastBlockOnUnderflow = false,
            DriveCapPct = null,
            TxChannelConstraint = null,
        }, publicListener: true, out response, out error);
    }

    private bool TryCreateInjectionAttachment(
        ProductPluginInjectionAttachRequest request,
        bool publicListener,
        out ProductPluginAudioAttachResponse? response,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        response = null;
        if (!ValidateIdentity(request.Name, request.Version, out error)) return false;

        ProductPluginInjectionDestination destination;
        if (string.Equals(request.Destination, "local-monitor", StringComparison.Ordinal))
            destination = ProductPluginInjectionDestination.LocalMonitor;
        else if (string.Equals(request.Destination, "tx", StringComparison.Ordinal))
            destination = ProductPluginInjectionDestination.Tx;
        else
        {
            error = "injection destination must be local-monitor or tx";
            return false;
        }
        if (request.DriveCapPct is < 0 or > 100)
        {
            error = "driveCapPct must be between 0 and 100";
            return false;
        }
        if (request.TxChannelConstraint is { } channel
            && (destination != ProductPluginInjectionDestination.Tx || !channel.IsValid))
        {
            error = "txChannelConstraint requires a tx destination, a native dial frequency and USB, LSB, DIGU or DIGL mode";
            return false;
        }
        if (destination == ProductPluginInjectionDestination.LocalMonitor
            && request.DriveCapPct is not null)
        {
            error = "driveCapPct is only valid for the tx destination";
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((destination == ProductPluginInjectionDestination.LocalMonitor
                    && _localMonitorInjection is not null)
                || (destination == ProductPluginInjectionDestination.Tx && _txInjection is not null))
            {
                error = "the requested injection destination is already attached or negotiating";
                return false;
            }

            var session = new InjectionSession(
                Guid.NewGuid().ToString("N"), request.Name, request.Version,
                AudioRingOwner.Create(), destination,
                request.BypassSpeechProcessing,
                request.ReplayLastBlockOnUnderflow,
                request.DriveCapPct,
                request.TxChannelConstraint, publicListener);
            AddPendingLocked(session);
            if (destination == ProductPluginInjectionDestination.LocalMonitor)
                Volatile.Write(ref _localMonitorInjection, session);
            else
                Volatile.Write(ref _txInjection, session);
            response = new ProductPluginAudioAttachResponse(
                session.LeaseId,
                session.Owner.Endpoint,
                new ProductPluginAppliedInjectionOptions(
                    session.BypassSpeechProcessing,
                    session.ReplayLastBlockOnUnderflow,
                    session.DriveCapPct,
                    session.TxChannelConstraint), PublicListener: publicListener);
            error = null;
            return true;
        }
    }

    internal bool TryActivateInProcessPublicListenerLease(string leaseId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(leaseId, out var candidate)
                || candidate is not InjectionSession { PublicListener: true } session
                || !TryActivateLease(leaseId, out _)) return false;

            _ = PumpInProcessPublicListenerLeaseAsync(session, cancellationToken);
            return true;
        }
    }

    private async Task PumpInProcessPublicListenerLeaseAsync(
        InjectionSession session, CancellationToken cancellationToken)
    {
        try
        {
            while (!session.IsRevoked && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(LeasePumpPeriod, cancellationToken).ConfigureAwait(false);
                if (!session.IsRevoked) PumpInjection(session, force: false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            Detach(session, "public listener lease ended");
        }
    }

    internal bool IsPublicListenerLeaseAlive(string leaseId)
    {
        lock (_gate)
            return TryGetLeasedInjectionLocked(leaseId, out var session)
                && session.PublicListener && !session.IsRevoked;
    }

    internal void CloseInProcessPublicListenerLease(string leaseId)
    {
        Session? session;
        lock (_gate) _sessions.TryGetValue(leaseId, out session);
        if (session is InjectionSession { PublicListener: true })
            Detach(session, "public listener lease closed");
    }

    public async Task HoldLeaseAsync(string leaseId, HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!TryActivateLease(leaseId, out var session))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        _log.LogInformation(
            "product-plugin audio attached kind={Kind} name={ProductName} session={SessionId}",
            session.Kind, session.Name, session.Owner.Endpoint.SessionId);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/x-ndjson";
        context.Response.Headers.CacheControl = "no-store";
        var nextHeartbeat = Stopwatch.GetTimestamp();
        try
        {
            await WithLeaseWriteDeadlineAsync(
                context.RequestAborted,
                token => context.Response.StartAsync(token)).ConfigureAwait(false);
            while (!context.RequestAborted.IsCancellationRequested)
            {
                if (session is InjectionSession injection)
                {
                    // Ending this loop detaches the session, which destroys the
                    // lease. That is right for a source that opted OUT of
                    // underflow replay (a picture transmit: a gap ruins the
                    // frame, so the run is over and the operator restarts it).
                    // It is wrong for a replay-tolerant source: its documented
                    // recovery is to re-arm THIS lease and key again, and
                    // destroying the lease is the "transmits once then stops"
                    // field failure DigitalStationKeyingRecoveryTests pins.
                    // Either way the revoke has already dropped key and arm and
                    // released RF, and PumpInjection stays silent until the
                    // plugin explicitly re-arms.
                    if (injection.IsRevoked
                        && (!injection.ReplayLastBlockOnUnderflow || injection.TxChannelConstraint is not null)) break;
                    PumpInjection(injection, force: false);
                }

                var now = Stopwatch.GetTimestamp();
                if (now >= nextHeartbeat)
                {
                    await WithLeaseWriteDeadlineAsync(
                        context.RequestAborted,
                        async token =>
                        {
                            await context.Response.WriteAsync(
                                "{\"attached\":true}\n", token).ConfigureAwait(false);
                            await context.Response.Body.FlushAsync(token).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                    nextHeartbeat = now + (long)(LeaseHeartbeatPeriod.TotalSeconds * Stopwatch.Frequency);
                }
                await Task.Delay(LeasePumpPeriod, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            Detach(session, "station-protocol lease disconnected");
        }
    }

    private static async Task WithLeaseWriteDeadlineAsync(
        CancellationToken requestAborted,
        Func<CancellationToken, Task> write)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(AudioRingProtocol.BlockPeriodMilliseconds));
        await write(deadline.Token).ConfigureAwait(false);
    }

    public bool TrySetArm(
        ProductPluginArmRequest request,
        TxService tx,
        out ProductPluginAudioState response,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tx);
        KeyRelease? release = null;
        lock (_gate)
        {
            if (!TryGetLeasedInjectionLocked(request.LeaseId, out var session))
            {
                response = CurrentStateLocked();
                error = "injection lease was not found";
                return false;
            }
            if (session.PublicListener && request.PluginId != PublicListenerIdentity)
            {
                response = CurrentStateLocked();
                error = "only the public-listener identity may arm this lease";
                return false;
            }
            if (!ValidatePluginId(request.PluginId, out error))
            {
                response = CurrentStateLocked();
                return false;
            }

            if (request.Armed)
            {
                if (session.IsRevoked && (session.PublicListener || session.TxChannelConstraint is not null))
                {
                    response = CurrentStateLocked();
                    error = "the lease was revoked; attach a new lease before transmitting again";
                    return false;
                }
                if (session.Armed && !string.Equals(session.PluginId, request.PluginId, StringComparison.Ordinal))
                {
                    response = CurrentStateLocked();
                    error = "the injection lease is armed by another plugin";
                    return false;
                }
                session.PluginId = request.PluginId;
                session.Armed = true;
                // An explicit re-arm is the recovery from a revoke: clear the
                // latch so delivery resumes for this lease.
                session.ClearRevoked();
                session.ConsecutiveUnderflows = 0;
                if (session.Destination == ProductPluginInjectionDestination.LocalMonitor)
                    session.NextDeliveryTicks = Stopwatch.GetTimestamp();
            }
            else
            {
                if (session.Armed
                    && !string.Equals(session.PluginId, request.PluginId, StringComparison.Ordinal))
                {
                    response = CurrentStateLocked();
                    error = "only the plugin that armed the lease may disarm it";
                    return false;
                }
                release = ClearKeyAndArmLocked(session);
            }
            response = CurrentStateLocked();
            error = null;
        }
        CompleteRelease(release);
        return true;
    }

    public bool TryRequestKey(
        ProductPluginKeyRequest request,
        TxService tx,
        out ProductPluginAudioState response,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tx);
        InjectionSession session;
        long generation;
        lock (_gate)
        {
            if (!TryGetLeasedInjectionLocked(request.LeaseId, out session)
                || session.Destination != ProductPluginInjectionDestination.Tx)
            {
                response = CurrentStateLocked();
                error = "a live tx injection lease is required";
                return false;
            }
            if (!session.Armed
                || !string.Equals(session.PluginId, request.PluginId, StringComparison.Ordinal))
            {
                response = CurrentStateLocked();
                error = "the requesting plugin is not armed for this session";
                return false;
            }
            if (_keyedSession is not null && !ReferenceEquals(_keyedSession, session))
            {
                response = CurrentStateLocked();
                error = "another product-plugin lease holds the key";
                return false;
            }
            if (tx.IsMoxOn || tx.IsTunOn)
            {
                response = CurrentStateLocked();
                error = "a higher-precedence transmit source already holds the key";
                return false;
            }

            if (session.PublicListener) DrainPublicListenerAudio(session);
            SubscribeToTxLocked(tx);
            _keyedSession = session;
            session.Keyed = true;
            session.KeyAdmissionPending = true;
            generation = ++_keyGeneration;
            session.KeyGeneration = generation;
            session.ExpectedSequence = 0;
            session.HasPendingBlock = false;
            session.NextDeliveryTicks = 0;
            // A tolerated underflow in this key-up must never replay audio
            // from an earlier transmission: until a real block of this key-up
            // is delivered, a miss emits silence.
            session.LastDeliveredBlock = null;
        }
        bool moxGranted = false;
        string? requestError = null;
        bool transitionAdmitted;
        string? transitionError;
        try
        {
            KeyReservedForTest?.Invoke();
            transitionAdmitted = tx.TryRunWithTransmitIdle(
                () =>
                {
                    KeyActionEnteredForTest?.Invoke();
                    if (!OwnsKeyGeneration(session, generation))
                    {
                        requestError = "the product key request was preempted before keying";
                        return;
                    }

                    tx.SetProductPluginDriveCap(generation, session.DriveCapPct);
                    if (session.BypassSpeechProcessing
                        && !TryNotifyTxSpeechBypass(generation, bypass: true))
                    {
                        requestError = "the requested linear TX audio bypass could not be applied";
                        return;
                    }
                    if (!OwnsKeyGeneration(session, generation))
                    {
                        requestError = "the product key request was preempted before keying";
                        return;
                    }

                    moxGranted = session.PublicListener
                        ? tx.TrySetPublicListenerMox(session.LeaseId, generation, out requestError)
                        : tx.TrySetProductPluginMox(generation, out requestError, session.TxChannelConstraint)
                          && tx.MoxOwner == MoxSource.ProductPlugin;
                    if (!moxGranted)
                        requestError ??= "the transmit safety interlock refused the product key";
                },
                out transitionError);
        }
        catch
        {
            KeyRelease? release = null;
            lock (_gate)
            {
                if (ReferenceEquals(_keyedSession, session)
                    && session.KeyGeneration == generation)
                    release = ClearKeyLocked(session, disarm: false);
            }
            CompleteRelease(release);
            throw;
        }

        bool granted;
        lock (_gate)
        {
            granted = transitionAdmitted
                && moxGranted
                && ReferenceEquals(_keyedSession, session)
                && session.Keyed
                && session.KeyGeneration == generation;
            if (granted)
            {
                // Key-up can take longer than an audio block. Start the first
                // producer deadline only after the radio has accepted the key.
                long now = Stopwatch.GetTimestamp();
                session.NextDeliveryTicks = now + BlockTicks;
                if (session.PublicListener)
                {
                    session.PublicListenerKeyDeadline = now + PublicListenerKeyLimitTicks;
                    NotifyTxActive(true);
                    Volatile.Write(ref _publicListenerAudioGeneration, generation);
                }
                session.KeyAdmissionPending = false;
            }
            if (!granted
                && ReferenceEquals(_keyedSession, session)
                && session.KeyGeneration == generation)
                _ = ClearKeyLocked(session, disarm: false);
            response = CurrentStateLocked();
        }

        if (!granted)
        {
            if (moxGranted)
                ReleaseProductKey(tx, generation);
            tx.ClearProductPluginDriveCap(generation);
            TryNotifyTxSpeechBypass(generation, bypass: false);
            error = requestError ?? transitionError ?? "the transmit safety interlock refused the product key";
            return false;
        }

        if (!session.PublicListener) NotifyTxActive(true);
        error = null;
        return true;
    }

    internal bool TryReleasePublicListenerKey(ProductPluginKeyRequest request, TxService tx, out string? error)
    {
        if (request.PluginId != PublicListenerIdentity || !RemoteTxLease.IsValid(request.LeaseId))
        {
            error = "invalid public listener lease";
            return false;
        }

        Session? session;
        lock (_gate) _sessions.TryGetValue(request.LeaseId, out session);
        if (session is InjectionSession { PublicListener: true })
            Detach(session, "public listener released PTT");
        // An interlock or local takeover may already have cleared the ring lease.
        // Confirm against TX ownership under the same engine transition lock as
        // keying, even when the port no longer believes the listener is keyed.
        return tx.ConfirmPublicListenerRelease(request.LeaseId, out error);
    }

    public bool TryReleaseKey(
        ProductPluginKeyRequest request,
        TxService tx,
        out ProductPluginAudioState response,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tx);
        KeyRelease? release;
        lock (_gate)
        {
            if (!TryGetLeasedInjectionLocked(request.LeaseId, out var session)
                || !ReferenceEquals(_keyedSession, session)
                || !string.Equals(session.PluginId, request.PluginId, StringComparison.Ordinal))
            {
                response = CurrentStateLocked();
                error = "only the keyed plugin and lease may release the key";
                return false;
            }
            release = ClearKeyLocked(session, disarm: false);
            response = CurrentStateLocked();
            error = null;
        }
        CompleteRelease(release);
        return true;
    }

    /// <summary>Publish the fully processed local RX audio (the default tap):
    /// the block the operator hears, after local RX plugins, squelch, monitor
    /// injection, the limiter and the post-TX fade. A data-tap lease ignores it.</summary>
    public void PublishRxAudio(int receiver, int sampleRate, ReadOnlySpan<float> samples) =>
        PublishRxTap(receiver, sampleRate, samples, ProductPluginRxTap.Processed);

    /// <summary>Publish the receiver's raw WDSP RX output (the "data" tap),
    /// taken straight from the engine read: before any local RX plugin/VST,
    /// squelch, monitor injection, limiter, post-TX fade or master mute. A
    /// default-tap lease ignores it.</summary>
    public void PublishRxDataAudio(int receiver, int sampleRate, ReadOnlySpan<float> samples) =>
        PublishRxTap(receiver, sampleRate, samples, ProductPluginRxTap.Data);

    /// <summary>True while any receiver has a leased data-tap capture. The DSP
    /// pipeline then ends the post-TX receive quarantine after its first block
    /// so a modem hears the other station's reply.</summary>
    public bool HasLeasedRxDataTap
    {
        get
        {
            for (int receiver = 0; receiver < _rxCapture.Length; receiver++)
            {
                if (Volatile.Read(ref _rxCapture[receiver]) is
                    { Tap: ProductPluginRxTap.Data, IsLeased: true })
                    return true;
            }
            return false;
        }
    }

    private void PublishRxTap(
        int receiver,
        int sampleRate,
        ReadOnlySpan<float> samples,
        ProductPluginRxTap tap)
    {
        if (sampleRate != AudioRingProtocol.SampleRate
            || receiver < 0
            || receiver >= _rxCapture.Length)
            return;
        var session = Volatile.Read(ref _rxCapture[receiver]);
        if (session is null || session.Tap != tap) return;
        PublishCapture(session, samples);
    }

    /// <summary>A live TX capture needs the processed chain even with MOX and
    /// audible monitor off. Pending attachments do not start processing.</summary>
    public bool HasLeasedTxMicCapture =>
        Volatile.Read(ref _txMicCapture) is { IsLeased: true };

    public void PublishTxMic(int sampleRate, ReadOnlySpan<float> samples)
    {
        if (sampleRate != AudioRingProtocol.SampleRate) return;
        PublishCapture(Volatile.Read(ref _txMicCapture), samples);
    }

    internal bool TryActivateLeaseForTest(string leaseId) => TryActivateLease(leaseId, out _);

    internal void PumpInjectionForTest(string leaseId, long? nowTicks = null, bool force = true)
    {
        InjectionSession? session;
        lock (_gate)
            session = _sessions.TryGetValue(leaseId, out var candidate)
                ? candidate as InjectionSession
                : null;
        if (session is not null) PumpInjection(session, force, nowTicks);
    }

    internal void ExpireInjectionForTest(string leaseId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(leaseId, out var candidate)
                && candidate is InjectionSession session)
            {
                session.HasPendingBlock = false;
                session.NextDeliveryTicks = Stopwatch.GetTimestamp() - 1;
            }
        }
    }

    internal void DetachForTest(string leaseId, string reason)
    {
        Session? session;
        lock (_gate) _sessions.TryGetValue(leaseId, out session);
        if (session is not null) Detach(session, reason);
    }

    public void Dispose()
    {
        Session[] sessions;
        KeyRelease? release = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
            if (_keyedSession is not null) release = ClearKeyAndArmLocked(_keyedSession);
            Array.Clear(_rxCapture);
            _txMicCapture = null;
            _localMonitorInjection = null;
            _txInjection = null;
            UnsubscribeFromTxLocked();
        }
        CompleteRelease(release);
        foreach (var session in sessions) session.RequestDispose();
    }

    private void PublishCapture(CaptureSession? session, ReadOnlySpan<float> samples)
    {
        if (session?.IsLeased != true || samples.IsEmpty || !session.TryAddRef()) return;
        if (Interlocked.CompareExchange(ref session.PublishBusy, 1, 0) != 0)
        {
            Interlocked.Increment(ref _droppedCaptureBlocks);
            session.Release();
            return;
        }
        try
        {
            while (!samples.IsEmpty)
            {
                var take = Math.Min(
                    AudioRingProtocol.NominalSamplesPerBlock - session.PendingCount,
                    samples.Length);
                samples[..take].CopyTo(session.Pending.AsSpan(session.PendingCount));
                session.PendingCount += take;
                samples = samples[take..];
                if (session.PendingCount != AudioRingProtocol.NominalSamplesPerBlock) continue;
                if (!session.Owner.TryPublish(
                        session.Pending.AsSpan(0, AudioRingProtocol.NominalSamplesPerBlock)))
                    Interlocked.Increment(ref _droppedCaptureBlocks);
                session.PendingCount = 0;
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _droppedCaptureBlocks);
            session.PendingCount = 0;
        }
        finally
        {
            Volatile.Write(ref session.PublishBusy, 0);
            session.Release();
        }
    }

    private void PumpInjection(InjectionSession session, bool force, long? nowTicks = null)
    {
        if (!session.TryAddRef()) return;
        try
        {
            // A revoked session stays leased so the plugin can recover, but it
            // delivers nothing until it explicitly re-arms. It must still
            // discard what the producer writes meanwhile: a mid-over revoke
            // does not stop the producer streaming the rest of its
            // transmission, and an undrained ring fills, so the next key-up
            // airs the previous over's stale blocks and then revokes on the
            // sequence gap left by the producer's dropped writes. That repeats
            // on every later key-up (issue 2706: WSPR keys cut at ~645 ms,
            // 32 ring slots x 20 ms, until the beacon gave up).
            if (session.IsRevoked)
            {
                DiscardBufferedInjection(session);
                return;
            }

            bool armed;
            bool keyed;
            long keyGeneration;
            long publicListenerKeyDeadline;
            lock (_gate)
            {
                if (!_sessions.TryGetValue(session.LeaseId, out var current)
                    || !ReferenceEquals(current, session)
                    || !session.IsLeased)
                    return;
                armed = session.Armed;
                keyed = ReferenceEquals(_keyedSession, session) && session.Keyed;
                if (keyed && session.KeyAdmissionPending) return;
                keyGeneration = session.KeyGeneration;
                publicListenerKeyDeadline = session.PublicListenerKeyDeadline;
            }
            var now = nowTicks ?? Stopwatch.GetTimestamp();
            if (keyed && session.PublicListener && now >= publicListenerKeyDeadline)
            {
                RevokeSession(session, "public listener hold limit", keyGeneration);
                return;
            }

            // Frames written while the destination is not eligible are
            // discarded, never queued across an arm/key boundary.
            if (session.Destination == ProductPluginInjectionDestination.Tx
                && (!armed || !keyed))
            {
                if (TryReadInjection(session, session.Scratch, out _, out _))
                    Interlocked.Increment(ref _droppedInjectionBlocks);
                session.HasPendingBlock = false;
                return;
            }

            // Prefetch one block ahead of its delivery boundary. The bundle
            // therefore has the whole preceding 20 ms interval to produce the
            // next frame; ordinary scheduler jitter cannot create a false
            // underflow, while a genuinely missing block still dekeys at the
            // next audio boundary with no held-last sample.
            if (!session.HasPendingBlock
                && TryReadInjection(session, session.Scratch, out var sequence, out var count))
            {
                if (count != AudioRingProtocol.NominalSamplesPerBlock
                    || (session.ExpectedSequence != 0 && sequence != session.ExpectedSequence + 1)
                    || !Sanitize(session.Scratch.AsSpan(0, count)))
                {
                    Interlocked.Increment(ref _invalidInjectionBlocks);
                    RevokeSession(session, "malformed or discontinuous injection");
                    return;
                }
                session.ExpectedSequence = sequence;
                session.PendingCount = count;
                session.HasPendingBlock = true;
            }

            var delivery = Volatile.Read(ref session.NextDeliveryTicks);
            if (!force && now < delivery) return;
            if (!session.HasPendingBlock)
            {
                if (!keyed)
                {
                    // An empty local source has no clock debt to recover.
                    Volatile.Write(ref session.NextDeliveryTicks, 0);
                    return;
                }
                if (!session.PublicListener && !session.ReplayLastBlockOnUnderflow)
                {
                    RevokeSession(session, "tx injection underflow (replay disabled)");
                    return;
                }
                var underflows = session.ConsecutiveUnderflows + 1;
                session.ConsecutiveUnderflows = underflows;
                if (underflows > MaxToleratedUnderflowBlocks)
                {
                    RevokeSession(session, "tx injection underflow");
                    return;
                }
                // Tolerated miss: the producer stalled past its one-block
                // slack but is likely alive. Re-emit the last real block on
                // schedule (zeros only before the first real block exists):
                // a keyed GFSK source then holds constant envelope instead of
                // taking an amplitude crash mid-over, and the delivery grid
                // advances so a recovering producer lands back on cadence.
                if (!session.PublicListener && underflows == 1)
                    _log.LogWarning(
                        "product-plugin injection underflow tolerated session={SessionId} " +
                        "(holding the last block; revoking after {Cap} consecutive misses)",
                        session.Owner.Endpoint.SessionId, MaxToleratedUnderflowBlocks);
                if (!DeliverTransmitBlock(session, keyGeneration,
                    session.PublicListener ? UnderflowSilenceBlock : session.LastDeliveredBlock ?? UnderflowSilenceBlock))
                    return;
                var recoveredDelivery = delivery > 0 ? delivery + BlockTicks : now + BlockTicks;
                if (recoveredDelivery <= now) recoveredDelivery = now + BlockTicks;
                Volatile.Write(ref session.NextDeliveryTicks, recoveredDelivery);
                return;
            }
            session.ConsecutiveUnderflows = 0;

            lock (_gate)
            {
                var stillLeased = _sessions.TryGetValue(session.LeaseId, out var current)
                    && ReferenceEquals(current, session)
                    && session.IsLeased;
                var stillEligible = session.Armed
                    && ReferenceEquals(_keyedSession, session)
                    && session.Keyed && session.KeyGeneration == keyGeneration;
                if (session.Destination == ProductPluginInjectionDestination.LocalMonitor)
                    stillEligible = true;
                if (!stillLeased || !stillEligible)
                {
                    session.HasPendingBlock = false;
                    Interlocked.Increment(ref _droppedInjectionBlocks);
                    return;
                }
            }

            var pendingCount = session.PendingCount;
            if (session.Destination == ProductPluginInjectionDestination.LocalMonitor)
            {
                var monitorSink = Volatile.Read(ref _monitorSink);
                // A full monitor ring is backpressure. Keep this block and its
                // deadline for the next poll instead of dropping waveform data.
                if (monitorSink is null || !monitorSink(session.Scratch.AsSpan(0, pendingCount)))
                    return;
            }
            session.HasPendingBlock = false;
            var nextDelivery = delivery > 0 ? delivery + BlockTicks : now + BlockTicks;
            // Local playback must recover queued blocks after a late poll.
            // Re-anchoring every late deadline permanently loses samples per
            // second and eventually exhausts the downstream audio reserve.
            // The bounded producer ring limits catch-up; TX retains its pacing.
            if (session.Destination == ProductPluginInjectionDestination.Tx && nextDelivery <= now)
                nextDelivery = now + BlockTicks;
            Volatile.Write(ref session.NextDeliveryTicks, nextDelivery);

            if (session.Destination == ProductPluginInjectionDestination.Tx)
            {
                if (!DeliverTransmitBlock(session, keyGeneration, session.Scratch.AsSpan(0, pendingCount))
                    || session.PublicListener) return;
                // Keep the last real block for tolerated-miss replay. The
                // buffer is allocated once per session (never per block) so
                // the delivery path stays allocation-free.
                // Read once: a key grant/release on another thread may reset it.
                var lastDelivered = session.LastDeliveredBlock ?? new float[pendingCount];
                session.Scratch.AsSpan(0, pendingCount).CopyTo(lastDelivered);
                session.LastDeliveredBlock = lastDelivered;
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _invalidInjectionBlocks);
            RevokeSession(session, "injection transport failure");
        }
        finally
        {
            session.Release();
        }
    }

    // Runs under _gate because a re-arm clears the latch under the same lock:
    // the drain can therefore never read a block written after the re-arm
    // (the next over's audio). Bounded by the ring depth so a producer
    // writing concurrently can never hold the lock in this loop.
    private void DiscardBufferedInjection(InjectionSession session)
    {
        lock (_gate)
        {
            if (!session.IsRevoked) return;
            RevokedDrainEnteredForTest?.Invoke();
            for (var i = 0;
                 i < AudioRingProtocol.SlotCount
                     && TryReadInjection(session, session.Scratch, out _, out _);
                 i++)
                Interlocked.Increment(ref _droppedInjectionBlocks);
        }
    }

    private static bool TryReadInjection(
        InjectionSession session, Span<float> scratch, out long sequence, out int count)
    {
        if (!session.PublicListener)
            return session.Owner.TryReadOutput(scratch, out sequence, out count);
        lock (session.OutputReadGate)
            return session.Owner.TryReadOutput(scratch, out sequence, out count);
    }

    private void DrainPublicListenerAudio(InjectionSession session)
    {
        Span<float> discard = stackalloc float[AudioRingProtocol.MaxSamplesPerBlock];
        lock (session.OutputReadGate)
        {
            for (int i = 0; i < AudioRingProtocol.SlotCount && session.Owner.TryReadOutput(discard, out _, out _); i++)
                Interlocked.Increment(ref _droppedInjectionBlocks);
        }
    }

    private bool DeliverTransmitBlock(InjectionSession session, long generation, ReadOnlySpan<float> samples)
    {
        if (session.PublicListener)
        {
            var publicSink = Volatile.Read(ref _publicListenerTxSink);
            if (publicSink is not null)
            {
                var validity = new MicBlockValidity(_publicListenerAudioIsCurrent, generation, 0);
                if (validity.IsCurrent) publicSink(samples, validity);
                return true;
            }
        }
        else if (Volatile.Read(ref _txSink) is { } sink)
        {
            sink(samples);
            return true;
        }
        Interlocked.Increment(ref _droppedInjectionBlocks);
        RevokeSession(session, "tx injection sink unavailable", generation);
        return false;
    }

    private void RevokeSession(InjectionSession session, string reason, long? generation = null)
    {
        KeyRelease? release;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.LeaseId, out var current)
                || !ReferenceEquals(current, session)
                || (generation is long expected && session.KeyGeneration != expected)) return;
            release = ClearKeyAndArmLocked(session);
            session.Revoke();
        }
        CompleteRelease(release);
        _log.LogWarning("product-plugin injection revoked session={SessionId} reason={Reason}",
            session.Owner.Endpoint.SessionId, reason);
    }

    private void Detach(Session session, string reason)
    {
        KeyRelease? release = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.LeaseId, out var current)
                || !ReferenceEquals(current, session)) return;
            _sessions.Remove(session.LeaseId);
            RemoveSlotLocked(session);
            if (session is InjectionSession injection)
                release = ClearKeyAndArmLocked(injection);
        }
        CompleteRelease(release);
        session.RequestDispose();
        _log.LogInformation(
            "product-plugin audio detached kind={Kind} name={ProductName} session={SessionId} reason={Reason}",
            session.Kind, session.Name, session.Owner.Endpoint.SessionId, reason);
    }

    private bool TryActivateLease(string leaseId, out Session session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(leaseId, out session!)
                || !CryptographicEquals(session.LeaseId, leaseId)
                || !session.TryLease())
                return false;
            session.PendingTimer?.Dispose();
            session.PendingTimer = null;
            return true;
        }
    }

    private void AddPendingLocked(Session session)
    {
        session.PendingTimer = new Timer(
            static state =>
            {
                var pending = (PendingExpiration)state!;
                pending.Port.ExpirePending(pending.Session);
            },
            new PendingExpiration(this, session),
            PendingLeaseLifetime,
            Timeout.InfiniteTimeSpan);
        _sessions.Add(session.LeaseId, session);
    }

    private void ExpirePending(Session session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.LeaseId, out var current)
                || !ReferenceEquals(current, session)
                || session.IsLeased) return;
            _sessions.Remove(session.LeaseId);
            RemoveSlotLocked(session);
        }
        session.RequestDispose();
        _log.LogInformation("product-plugin negotiation expired session={SessionId}",
            session.Owner.Endpoint.SessionId);
    }

    private void RemoveSlotLocked(Session session)
    {
        if (session is CaptureSession capture)
        {
            if (capture.Source == ProductPluginCaptureSource.RxAudio
                && ReferenceEquals(_rxCapture[capture.Receiver], capture))
                Volatile.Write(ref _rxCapture[capture.Receiver], null);
            else if (capture.Source == ProductPluginCaptureSource.TxMic
                     && ReferenceEquals(_txMicCapture, capture))
                Volatile.Write(ref _txMicCapture, null);
        }
        else if (session is InjectionSession injection)
        {
            if (injection.Destination == ProductPluginInjectionDestination.LocalMonitor
                && ReferenceEquals(_localMonitorInjection, injection))
                Volatile.Write(ref _localMonitorInjection, null);
            else if (injection.Destination == ProductPluginInjectionDestination.Tx
                     && ReferenceEquals(_txInjection, injection))
                Volatile.Write(ref _txInjection, null);
        }
    }

    private bool TryGetLeasedInjectionLocked(string leaseId, out InjectionSession session)
    {
        session = null!;
        return _sessions.TryGetValue(leaseId, out var candidate)
            && candidate is InjectionSession injection
            && injection.IsLeased
            && CryptographicEquals(injection.LeaseId, leaseId)
            && (session = injection) is not null;
    }

    private void SubscribeToTxLocked(TxService tx)
    {
        if (ReferenceEquals(_subscribedTx, tx)) return;
        if (_subscribedTx is not null)
            throw new InvalidOperationException("product-plugin key port cannot span multiple TX services");
        _subscribedTx = tx;
        tx.TransmitRequested += OnHigherPrecedenceTransmitRequested;
        tx.TxActiveChanged += OnTxActiveChanged;
    }

    private void UnsubscribeFromTxLocked()
    {
        if (_subscribedTx is null) return;
        _subscribedTx.TransmitRequested -= OnHigherPrecedenceTransmitRequested;
        _subscribedTx.TxActiveChanged -= OnTxActiveChanged;
        _subscribedTx = null;
    }

    private void OnHigherPrecedenceTransmitRequested(MoxSource source)
    {
        if (source == MoxSource.ProductPlugin) return;
        KeyRelease? release;
        lock (_gate)
        {
            if (_keyedSession is null) return;
            release = ClearInterruptedKeyLocked(_keyedSession);
        }
        NotifyTxActive(false);
        CompleteRelease(release, notifyInactive: false);
    }

    private void OnTxActiveChanged(bool active)
    {
        if (active) return;
        KeyRelease? release;
        lock (_gate)
        {
            if (_keyedSession is null) return;
            release = ClearInterruptedKeyLocked(_keyedSession);
        }
        CompleteRelease(release);
    }

    private KeyRelease? ClearKeyAndArmLocked(InjectionSession session)
    {
        session.Armed = false;
        session.PluginId = null;
        return ClearKeyLocked(session, disarm: true);
    }

    private KeyRelease? ClearInterruptedKeyLocked(InjectionSession session)
    {
        if (!session.PublicListener && session.TxChannelConstraint is null)
            return ClearKeyLocked(session, disarm: false);
        // Fixed-channel packets cannot resume after an interlock or another
        // source interrupts RF. End liveness so the producer detects truncation.
        session.Revoke();
        return ClearKeyAndArmLocked(session);
    }

    private KeyRelease? ClearKeyLocked(InjectionSession session, bool disarm)
    {
        if (disarm)
        {
            session.Armed = false;
            session.PluginId = null;
        }
        session.ExpectedSequence = 0;
        session.PendingCount = 0;
        session.HasPendingBlock = false;
        session.NextDeliveryTicks = 0;
        session.KeyAdmissionPending = false;
        session.LastDeliveredBlock = null;
        if (!ReferenceEquals(_keyedSession, session))
        {
            session.Keyed = false;
            return null;
        }
        _keyedSession = null;
        if (session.PublicListener)
            Volatile.Write(ref _publicListenerAudioGeneration, 0);
        session.Keyed = false;
        return _subscribedTx is null
            ? null
            : new KeyRelease(_subscribedTx, session.KeyGeneration);
    }

    private bool OwnsKeyGeneration(InjectionSession session, long generation)
    {
        lock (_gate)
            return ReferenceEquals(_keyedSession, session)
                && session.Keyed
                && session.KeyGeneration == generation;
    }

    private void CompleteRelease(KeyRelease? release, bool notifyInactive = true)
    {
        if (release is null) return;
        if (notifyInactive) NotifyTxActive(false);
        ReleaseProductKey(release.Tx, release.Generation);
        TryNotifyTxSpeechBypass(release.Generation, bypass: false);
        release.Tx.ClearProductPluginDriveCap(release.Generation);
    }

    private static void ReleaseProductKey(TxService tx, long generation)
    {
        tx.TryReleaseProductPluginMox(generation, out _);
    }

    private void NotifyTxActive(bool active)
    {
        try
        {
            Volatile.Read(ref _txActiveSink)?.Invoke(active);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "product-plugin TX audio-state subscriber failed active={Active}", active);
        }
    }

    private bool TryNotifyTxSpeechBypass(long generation, bool bypass)
    {
        try
        {
            var sink = Volatile.Read(ref _txSpeechBypassSink);
            if (sink is null) return !bypass;
            return sink(generation, bypass);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "product-plugin TX speech-bypass subscriber failed bypass={Bypass}", bypass);
            return !bypass;
        }
    }

    private ProductPluginAudioState CurrentStateLocked() => new(
        Armed: _sessions.Values.OfType<InjectionSession>().Any(s => s.Armed),
        Keyed: _keyedSession is not null);

    private static bool ValidateIdentity(string name, string version, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128
            || string.IsNullOrWhiteSpace(version) || version.Length > 128)
        {
            error = "name and version are required and limited to 128 characters";
            return false;
        }
        error = null;
        return true;
    }

    private static bool ValidatePluginId(string pluginId, out string? error)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || pluginId.Length > 128)
        {
            error = "pluginId is required and limited to 128 characters";
            return false;
        }
        error = null;
        return true;
    }

    private static bool Sanitize(Span<float> samples)
    {
        for (var index = 0; index < samples.Length; index++)
        {
            var sample = samples[index];
            if (!float.IsFinite(sample)) return false;
            samples[index] = Math.Clamp(sample, -1f, 1f);
        }
        return true;
    }

    private static bool CryptographicEquals(string expected, string supplied)
    {
        if (expected.Length != supplied.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));
    }

    private abstract class Session(
        string leaseId,
        string name,
        string version,
        AudioRingOwner owner)
    {
        private int _leased;
        private int _references = 1;
        private int _disposeRequested;
        private int _revoked;

        public string LeaseId { get; } = leaseId;
        public string Name { get; } = name;
        public string Version { get; } = version;
        public AudioRingOwner Owner { get; } = owner;
        public abstract string Kind { get; }
        public Timer? PendingTimer { get; set; }
        public bool IsLeased => Volatile.Read(ref _leased) != 0;
        public bool IsRevoked => Volatile.Read(ref _revoked) != 0;
        public bool TryLease() => Interlocked.CompareExchange(ref _leased, 1, 0) == 0;
        public void Revoke()
        {
            Volatile.Write(ref _revoked, 1);
        }

        /// <summary>Clear the revoke latch when the plugin explicitly re-arms.
        /// A revoke stops delivery but must NOT end the lease: the client's
        /// documented recovery is to re-arm this same lease and key again.</summary>
        public void ClearRevoked()
        {
            Volatile.Write(ref _revoked, 0);
        }

        public bool TryAddRef()
        {
            while (Volatile.Read(ref _disposeRequested) == 0)
            {
                var references = Volatile.Read(ref _references);
                if (references == 0) return false;
                if (Interlocked.CompareExchange(ref _references, references + 1, references) != references)
                    continue;
                if (Volatile.Read(ref _disposeRequested) == 0) return true;
                Release();
                return false;
            }
            return false;
        }

        public void RequestDispose()
        {
            if (Interlocked.Exchange(ref _disposeRequested, 1) != 0) return;
            PendingTimer?.Dispose();
            if (Interlocked.Decrement(ref _references) == 0) Owner.Dispose();
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(static session => session.Owner.Dispose(), this, false);
        }
    }

    private sealed class CaptureSession(
        string leaseId,
        string name,
        string version,
        AudioRingOwner owner,
        ProductPluginCaptureSource source,
        int receiver,
        ProductPluginRxTap tap) : Session(leaseId, name, version, owner)
    {
        public override string Kind => Source == ProductPluginCaptureSource.RxAudio
            ? (Tap == ProductPluginRxTap.Data ? $"rx-audio:{Receiver}:data" : $"rx-audio:{Receiver}")
            : "tx-mic";
        public ProductPluginCaptureSource Source { get; } = source;
        public int Receiver { get; } = receiver;
        public ProductPluginRxTap Tap { get; } = tap;
        public float[] Pending { get; } = new float[AudioRingProtocol.NominalSamplesPerBlock];
        public int PendingCount;
        public int PublishBusy;
    }

    private sealed class InjectionSession(
        string leaseId,
        string name,
        string version,
        AudioRingOwner owner,
        ProductPluginInjectionDestination destination,
        bool bypassSpeechProcessing,
        bool replayLastBlockOnUnderflow,
        int? driveCapPct,
        ProductPluginTxChannelConstraint? txChannelConstraint, bool publicListener) : Session(leaseId, name, version, owner)
    {
        public override string Kind => Destination == ProductPluginInjectionDestination.Tx
            ? "tx" : "local-monitor";
        public ProductPluginInjectionDestination Destination { get; } = destination;
        public bool BypassSpeechProcessing { get; } = bypassSpeechProcessing;
        public bool ReplayLastBlockOnUnderflow { get; } = replayLastBlockOnUnderflow;
        public int? DriveCapPct { get; } = driveCapPct;
        public bool PublicListener { get; } = publicListener;
        public object OutputReadGate { get; } = new();
        public long PublicListenerKeyDeadline;
        public ProductPluginTxChannelConstraint? TxChannelConstraint { get; } = txChannelConstraint;
        public float[] Scratch { get; } = new float[AudioRingProtocol.MaxSamplesPerBlock];
        public string? PluginId;
        public bool Armed;
        public bool Keyed;
        public bool KeyAdmissionPending;
        public long KeyGeneration;
        public long ExpectedSequence;
        public int PendingCount;
        public bool HasPendingBlock;
        public long NextDeliveryTicks;
        public int ConsecutiveUnderflows;
        public float[]? LastDeliveredBlock;
    }

    private sealed record PendingExpiration(ProductPluginAudioPort Port, Session Session);
    private sealed record KeyRelease(TxService Tx, long Generation);
}

internal enum ProductPluginCaptureSource
{
    RxAudio,
    TxMic,
}

/// <summary>Which RX audio an rx-audio capture lease receives.</summary>
internal enum ProductPluginRxTap
{
    /// <summary>Default (attach field "tap" absent): the fully processed local
    /// audio, exactly as before the data tap existed.</summary>
    Processed,

    /// <summary>"data": raw WDSP RX output for modems (see PublishRxDataAudio).</summary>
    Data,
}

internal enum ProductPluginInjectionDestination
{
    LocalMonitor,
    Tx,
}

/// <summary>Capture attach request. <paramref name="Tap"/> is optional: absent
/// (null) keeps the default processed-audio tap; "data" requests the raw WDSP
/// RX output of an rx-audio receiver (ProductPluginAudioPort.PublishRxDataAudio).</summary>
public sealed record ProductPluginCaptureAttachRequest(
    string Name,
    string Version,
    string Source,
    int? Receiver,
    string? Tap = null);

public sealed record ProductPluginInjectionAttachRequest(
    string Name,
    string Version,
    string Destination,
    bool BypassSpeechProcessing = false,
    bool ReplayLastBlockOnUnderflow = true,
    int? DriveCapPct = null,
    ProductPluginTxChannelConstraint? TxChannelConstraint = null);

public sealed record ProductPluginAppliedInjectionOptions(
    bool BypassSpeechProcessing,
    bool ReplayLastBlockOnUnderflow,
    int? DriveCapPct,
    ProductPluginTxChannelConstraint? TxChannelConstraint = null);

/// <summary>Attach response. <paramref name="AppliedTap"/> echoes "data" when a
/// capture lease was granted the data tap so the client can verify it; it is
/// null for the default tap and for injection leases.</summary>
public sealed record ProductPluginAudioAttachResponse(
    string LeaseId,
    AudioRingEndpoint Ring,
    ProductPluginAppliedInjectionOptions? AppliedInjectionOptions = null,
    string? AppliedTap = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool PublicListener = false);

public sealed record ProductPluginArmRequest(string LeaseId, string PluginId, bool Armed);

public sealed record ProductPluginKeyRequest(string LeaseId, string PluginId);

public readonly record struct ProductPluginAudioState(bool Armed, bool Keyed);

public readonly record struct ProductPluginAudioSnapshot(
    int CaptureLeases,
    int InjectionLeases,
    bool Armed,
    bool Keyed,
    long DroppedCaptureBlocks,
    long DroppedInjectionBlocks,
    long InvalidInjectionBlocks);
