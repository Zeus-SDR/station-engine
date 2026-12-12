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

using System.Text;
using Zeus.Contracts;
using Zeus.Server.Diagnostics;

namespace Zeus.Server;

public sealed class TxService : IDisposable
{
    private readonly RadioService _radio;
    private readonly DspPipelineService _pipeline;
    private readonly StreamingHub _hub;
    private readonly IBandPlanService _bandPlan;
    private readonly ILogger<TxService> _log;
    private readonly Func<long> _stopwatchTicks;
    private readonly EngineTransmitSafetyModule _safety = new();
    private readonly object _sync = new();
    // Serializes complete state/DSP/wire transactions against trips. This is
    // deliberately separate from _sync (small host-state reads) and from the
    // policy monitor lock; blocking DSP work never holds either of those.
    private readonly object _transitionSync = new();
    private TransmitIntent? _activeIntent;
    private long _transitionRevision;
    private bool _moxOn;
    private bool _tunOn;
    // The Agent owns this wire key. Keep the fact independently of receiver
    // context so rollback can still issue the exact release if preview detaches.
    private bool _externalTwoToneKeyed;
    // The external arm that key was requested on; its end proves the Agent
    // dropped the key. Guarded by _transitionSync.
    private long _externalTwoToneArmId;
    // The external arm whose confirmed two-tone key the active TwoTone intent
    // is (0 when it is not an external key). Every convergence clears it.
    // Guarded by _transitionSync.
    private long _externalTwoToneIntentArmId;
    // An external two-tone key request awaiting the Agent's answer, which is
    // never awaited under _transitionSync. Guarded by _transitionSync. While it
    // exists no other key-on is admitted, release ownership treats it as
    // TwoTone, and every convergence supersedes it before queuing the release.
    private sealed class ExternalTwoToneKey(long revision, long preKeyDelayTicks,
        Task<ExternalTwoToneOutcome> enable, string? remoteLeaseId)
    {
        internal long Revision { get; } = revision;
        internal long PreKeyDelayTicks { get; } = preKeyDelayTicks;
        internal Task<ExternalTwoToneOutcome> Enable { get; } = enable;
        internal string? RemoteLeaseId { get; } = remoteLeaseId;
    }
    private ExternalTwoToneKey? _externalTwoTone;
    // Mirrors _externalTwoTone for readers that only take _sync. Guarded by _sync.
    private bool _externalTwoTonePending;
    // The queued explicit release still awaiting its answer. Guarded by _transitionSync.
    private Task<ExternalTwoToneOutcome>? _externalTwoToneRelease;
    // Session-only operator intent for Thetis-style MON during ordinary MOX.
    // TUN and two-tone clear it alongside Preview so their generators never
    // become audible through a stale voice-TX monitor choice.
    private int _monitorOnTransmit;
    private DateTime? _moxStartedAt;
    private DateTime? _tunStartedAt;
    // Who currently owns MOX, set on the rising edge and cleared on the
    // falling one. See <see cref="MoxSource"/> for the release rule: only
    // the owning source can drop MOX, except UI (master override) and
    // <see cref="TryTripForAlert"/> (always wins). Null when MOX is off.
    private MoxSource? _moxOwner;
    // Stopwatch ticks of the last committed key-up, for the keyed duration in
    // the release history. Guarded by _sync.
    private long _keyedAtTicks;
    private readonly TransmitHistory _history = new();
    private long _productPluginMoxGeneration;
    // Opaque, process-local identity of the authenticated remote session that
    // owns the current TX intent. Null for every local/hardware/plugin source.
    // Guarded by _sync and only mutated while _transitionSync is held.
    private string? _remoteTxLeaseId;
    // Only live transport generations are admitted. Disconnect removes the
    // generation, so delayed work stays invalid without retaining tombstones.
    private readonly HashSet<string> _activeRemoteTxLeases = new(StringComparer.Ordinal);
    internal const int MaxRemoteTxLeases = 64;
    private MoxSource? _tunOwner;
    private MoxSource? _pendingTunOwner;
    private bool _paCalibrationLeaseActive;
    // TX pre-key (MOX/TUNE/TwoTone) delay window deadline, in Stopwatch ticks (issue #630).
    // 0 = no active window. Armed on operator voice-MOX, TUNE, or TwoTone key-down when
    // RadioService.EffectiveTxMoxPreKeyDelayMs > 0; the IQ producers substitute silence
    // for modulated IQ until the deadline so an external amp's T/R relay settles
    // before RF appears. The window is cleared on every MOX-off, TUN-off,
    // TwoTone-off, and trip so a stale deadline can never bleed into a later
    // transmission. Written under _sync, read lock-free via Interlocked elsewhere.
    private long _preKeyOpenAtTicks;

    /// <summary>Stopwatch-tick deadline until which modulated TX IQ should be
    /// muted (silence substituted) after an operator MOX/TUNE/TwoTone key-down. 0 = no mute.
    /// Read by <see cref="TxAudioIngest"/> and <see cref="TxTuneDriver"/> on
    /// their producer threads.</summary>
    public long PreKeyOpenAtTicks => Interlocked.Read(ref _preKeyOpenAtTicks);

    /// <summary>Apply or clear the engine-owned, lease-scoped product injection
    /// drive cap. This never mutates or persists the operator's DrivePct.</summary>
    internal void SetProductPluginDriveCap(long generation, int? percent) =>
        _radio.SetProductPluginDriveCap(generation, percent);

    internal void ClearProductPluginDriveCap(long generation) =>
        _radio.ClearProductPluginDriveCap(generation);

    private ProductPluginTxChannelConstraint? _productPluginTxChannelConstraint;
    private bool _productPluginChannelTripInProgress;

    internal bool TrySetProductPluginMox(
        long generation,
        out string? error,
        ProductPluginTxChannelConstraint? channelConstraint = null)
    {
        lock (_transitionSync)
        {
            // Install before taking the admission snapshot. A concurrent radio
            // mutation either completes before that snapshot or meets the
            // constraint in the pre-mutation callback, including pre-key DSP work.
            Volatile.Write(ref _productPluginTxChannelConstraint, channelConstraint);
            _radio.SetProductPluginNativeFrequencyHold(channelConstraint?.DialFrequencyHz);
            if (!TrySetMox(true, MoxSource.ProductPlugin, out error))
            {
                ClearProductPluginTxChannelConstraint();
                return false;
            }
            bool ownsKey;
            lock (_sync)
            {
                ownsKey = _moxOn && _moxOwner == MoxSource.ProductPlugin;
                if (ownsKey) _productPluginMoxGeneration = generation;
            }
            if (!ownsKey)
            {
                error = "the product-plugin key was preempted during admission";
                ClearProductPluginTxChannelConstraint();
                return false;
            }
            return true;
        }
    }

    private long _publicListenerMoxGeneration;
    // Both are accessed only under _transitionSync.
    private string? _publicListenerMoxLeaseId;
    private bool _publicListenerReleaseUnconfirmed;

    internal bool IsPublicListenerTransmitReserved => Volatile.Read(ref _publicListenerMoxGeneration) != 0;

    internal bool IsPublicListenerMox => MoxOwnershipSnapshot().PublicListener;

    internal (bool Keyed, MoxSource? Owner, bool PublicListener) MoxOwnershipSnapshot()
    {
        lock (_sync)
            return (_moxOn, _moxOwner,
                _moxOn && _moxOwner == MoxSource.ProductPlugin && IsPublicListenerTransmitReserved);
    }

    internal bool TrySetPublicListenerMox(string leaseId, long generation, out string? error)
    {
        lock (_transitionSync)
        {
            if (_publicListenerReleaseUnconfirmed)
            {
                error = "The prior public listener transmit release could not be confirmed.";
                return false;
            }
            if (!HasPublicListenerVoiceMode(_radio.Snapshot()))
            {
                error = "public listener transmit requires the station's active TX receiver in a voice mode";
                return false;
            }

            _publicListenerMoxLeaseId = leaseId;
            Volatile.Write(ref _publicListenerMoxGeneration, generation);
            bool granted = false;
            try
            {
                granted = TrySetProductPluginMox(generation, out error);
                return granted;
            }
            finally
            {
                if (!granted)
                {
                    _publicListenerMoxLeaseId = null;
                    Volatile.Write(ref _publicListenerMoxGeneration, 0);
                }
            }
        }
    }

    internal bool ConfirmPublicListenerRelease(string leaseId, out string? error)
    {
        lock (_transitionSync)
        {
            if (string.Equals(_publicListenerMoxLeaseId, leaseId, StringComparison.Ordinal))
                ConvergeToSafeIdle(faultLatched: false, reason: "public listener release");

            error = _publicListenerReleaseUnconfirmed
                ? "Public listener transmit release could not be confirmed."
                : null;
            return error is null;
        }
    }

    private bool HasPublicListenerVoiceMode(StateDto state) =>
        IsVoiceTxMode(RadioFrequencyResolver.TxReceiver(state).Mode) && !_pipeline.IsFreeDvActive;

    private void ClearProductPluginTxChannelConstraint()
    {
        Volatile.Write(ref _productPluginTxChannelConstraint, null);
        _radio.SetProductPluginNativeFrequencyHold(null);
    }

    internal bool TryReleaseProductPluginMox(long generation, out string? error)
    {
        lock (_transitionSync)
        {
            lock (_sync)
            {
                if (_moxOwner != MoxSource.ProductPlugin
                    || _productPluginMoxGeneration != generation)
                {
                    error = null;
                    return true;
                }
            }
            return TryReleaseMoxImmediately(MoxSource.ProductPlugin, out error);
        }
    }

    private static bool IsCwMode(RxMode mode) => mode is RxMode.CWU or RxMode.CWL;

    // Key sources that get the TX pre-key delay so an external amp's T/R relay
    // settles before RF: the operator's own keying (UI/MIDI, foot switch or mic
    // PTT, CAT, and the HL2 I/O board tuner). TCI, CWX, analyzer, and plugin
    // keying retain their own timing and stay undelayed.
    private static bool SourceArmsPreKey(MoxSource source) =>
        source is MoxSource.UI or MoxSource.Hardware or MoxSource.Midi
            or MoxSource.Cat or MoxSource.Hl2IoBoard;

    // Only voice-mode MOX uses the pre-key window. CW would clip the first dit,
    // and digital/FreeDV timing is owned by external modem sequencing.
    private static bool IsPreKeyVoiceMode(RxMode mode) => IsVoiceTxMode(mode);

    private static bool IsRogerBeepMode(RxMode mode) => IsVoiceTxMode(mode);

    /// <summary>Voice (phone) modulation modes: the modes whose TX chain carries
    /// operator speech. Shared by the pre-key delay, roger beep and CW ID.</summary>
    internal static bool IsVoiceTxMode(RxMode mode) =>
        mode is RxMode.LSB or RxMode.USB or RxMode.AM or RxMode.SAM or RxMode.DSB or RxMode.FM;

    // FM has a continuous IQ carrier, so the existing amplitude-based tail
    // quiet detector cannot distinguish idle carrier from speech modulation.
    private static bool SupportsZeroHoldVoiceDrain(RxMode mode) =>
        IsVoiceTxMode(mode) && mode != RxMode.FM;

    /// <summary>Lock-free voice-mode check for the per-block mic hot path.</summary>
    internal bool IsVoiceTxModeNow => IsVoiceTxMode(_radio.CurrentMode);

    public TxService(RadioService radio, DspPipelineService pipeline, StreamingHub hub, IBandPlanService bandPlan, ILogger<TxService> log)
        : this(radio, pipeline, hub, bandPlan, log, System.Diagnostics.Stopwatch.GetTimestamp)
    {
    }

    internal TxService(
        RadioService radio,
        DspPipelineService pipeline,
        StreamingHub hub,
        IBandPlanService bandPlan,
        ILogger<TxService> log,
        Func<long> stopwatchTicks)
    {
        _radio = radio;
        _pipeline = pipeline;
        _hub = hub;
        _bandPlan = bandPlan;
        _log = log;
        _stopwatchTicks = stopwatchTicks;
        _radio.Disconnected += OnRadioDisconnected;
        _radio.P2Disconnected += OnRadioDisconnected;
        _hub.LastClientDisconnected += OnLastClientDisconnected;
        _radio.TransmitSafetyStateChanging = OnTransmitSafetyStateChanging;
        _radio.ConfigureHardwareCwArmSafety(EvaluateHardwareCwArm, IsPsStateUnsettled);
        _radio.ConfigureTxDriveSafety(EvaluateDriveRequest);
        _radio.SetTxSafetyAuthority(false);
        _radio.ApplyTxSafetyInhibit();
        _bandPlan.PlanChanged += OnBandPlanChanged;
        _pipeline.ExternalFeedbackArmEnded += OnExternalFeedbackArmEnded;
    }

    public void Dispose() => _pipeline.ExternalFeedbackArmEnded -= OnExternalFeedbackArmEnded;

    public bool IsMoxOn { get { lock (_sync) return _moxOn; } }
    public bool IsTunOn { get { lock (_sync) return _tunOn; } }
    private readonly object _psCwBlockSync = new();
    private long _psCwBlockGeneration;

    private long BeginPsCwTransition(bool block)
    {
        lock (_psCwBlockSync)
        {
            long generation = ++_psCwBlockGeneration;
            if (block) _radio.SetPsTransitionCwBlocked(true);
            return generation;
        }
    }

    private void ReleasePsCwBlockAfterTransition(long generation)
    {
        Task work = _pipeline.WaitForPsArmTransitionsAsync();
        _ = work.ContinueWith(_ =>
        {
            lock (_psCwBlockSync)
            {
                if (_psCwBlockGeneration == generation && _pipeline.IsPsTransitionReady
                    && (!_radio.Snapshot().PsEnabled || _pipeline.IsPsArmApplied))
                    _radio.SetPsTransitionCwBlocked(false);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal bool TrySetPureSignal(PsControlSetRequest request, out StateDto? state, out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Enabled)
        {
            bool blockCw = !_radio.IsTxActive() && !IsMoxOn && !IsTunOn && !IsTwoToneOn;
            long generation = BeginPsCwTransition(block: blockCw);
            try { state = PureSignalEndpoints.SetPsForStation(_radio, _pipeline, request); }
            finally { ReleasePsCwBlockAfterTransition(generation); }
            error = null;
            return true;
        }
        if (!Monitor.TryEnter(_transitionSync))
        {
            state = null;
            error = RadioService.PsArmDuringTransmitError;
            return false;
        }
        try
        {
            bool alreadyArmed = _radio.Snapshot().PsEnabled;
            lock (_sync)
            {
                if (!alreadyArmed && (_activeIntent is not null || _moxOn || _tunOn || IsTwoToneOn))
                {
                    state = null;
                    error = RadioService.PsArmDuringTransmitError;
                    return false;
                }
            }
            try
            {
                long generation = BeginPsCwTransition(block: !alreadyArmed);
                try { state = PureSignalEndpoints.SetPsForStation(_radio, _pipeline, request); }
                finally { ReleasePsCwBlockAfterTransition(generation); }
                error = null;
                return true;
            }
            catch (InvalidOperationException ex) when (ex.Message == RadioService.PsArmDuringTransmitError)
            {
                state = null;
                error = ex.Message;
                return false;
            }
        }
        finally { Monitor.Exit(_transitionSync); }
    }
    public bool MonitorOnTransmit => Volatile.Read(ref _monitorOnTransmit) != 0;

    private void SetMonitorOnTransmitUnsafe(bool enabled) =>
        Volatile.Write(ref _monitorOnTransmit, enabled ? 1 : 0);

    internal Action? TxMonitorPreviewMutationEnteredForTest { get; set; }

    /// <summary>
    /// Test seam. Invoked on a MOX rise after <see cref="_transitionSync"/> is
    /// held and before the carrier is committed. This is the wait
    /// <c>CwEngine</c> cannot cover with its own abort lock: <c>TrySetMox</c>
    /// blocks here, and the abort lock must not be held across that wait.
    /// Null in production. The callback runs on the caller thread and must
    /// not call <see cref="TrySetMox"/> — that lock is already held.
    /// </summary>
    internal Action? MoxRiseLockHeldForTest { get; set; }
    // Runs after the final key-on admission and before the radio is keyed,
    // with the transition lock held: the window a concurrent state change
    // must not be able to enter.
    internal Action? MoxAdmittedLockHeldForTest { get; set; }

    internal TxMonitorPreviewState ApplyTxMonitorPreview(
        bool enabled,
        bool meterOnly,
        bool? monitorOnTransmit = null)
    {
        lock (_transitionSync)
        {
            TxMonitorPreviewMutationEnteredForTest?.Invoke();

            bool appliedMeterOnly = enabled && meterOnly;
            bool appliedMonitorOnTransmit = monitorOnTransmit ?? MonitorOnTransmit;

            TransmitIntent? active;
            MoxSource source;
            lock (_sync)
            {
                active = _activeIntent;
                source = active == TransmitIntent.Mox
                    ? _moxOwner ?? MoxSource.UI
                    : active == TransmitIntent.Tun
                        ? _tunOwner ?? MoxSource.UI
                        : MoxSource.UI;
            }
            if (active is TransmitIntent.Tun or TransmitIntent.TwoTone)
            {
                enabled = false;
                appliedMeterOnly = false;
                appliedMonitorOnTransmit = false;
            }
            else if (active == TransmitIntent.Mox)
            {
                // While keyed, the audible monitor follows the independent TX
                // arm. The ordinary Preview request is strictly an RX/idle
                // tool and cannot turn monitoring on during transmission.
                enabled = appliedMonitorOnTransmit;
                appliedMeterOnly = false;
            }

            SetMonitorOnTransmitUnsafe(appliedMonitorOnTransmit);
            _pipeline.SetTxMonitorMeterOnly(appliedMeterOnly);
            var state = _radio.SetTxMonitor(new TxMonitorSetRequest(enabled));
            var result = new TxMonitorPreviewState(
                state,
                state.TxMonitorEnabled && appliedMeterOnly,
                appliedMonitorOnTransmit);
            if (active is not null)
            {
                BroadcastMoxState(
                    moxOn: active is TransmitIntent.Mox or TransmitIntent.TwoTone,
                    tunOn: active == TransmitIntent.Tun,
                    source);
            }
            return result;
        }
    }

    /// <summary>
    /// Runs a short safety-critical operation only when every Zeus transmit
    /// intent is idle, while preventing a new MOX, TUN, or TwoTone transition
    /// from beginning until that operation returns. This is intentionally
    /// non-blocking: a concurrent transition wins and the caller must fail
    /// closed instead of waiting to change external station equipment later.
    /// </summary>
    internal bool TryRunWithTransmitIdle(Action operation, out string? error)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!Monitor.TryEnter(_transitionSync))
        {
            error = "A Zeus transmit transition is already in progress.";
            return false;
        }

        try
        {
            TransmitIntent? activeIntent;
            bool moxOn;
            bool tunOn;
            bool twoToneOn;
            lock (_sync)
            {
                activeIntent = _activeIntent;
                moxOn = _moxOn;
                tunOn = _tunOn;
                twoToneOn = IsTwoToneOn || _externalTwoTonePending;
            }

            if (activeIntent is not null || moxOn || tunOn || twoToneOn || _radio.IsMox)
            {
                error = "The Zeus transmitter is not idle.";
                return false;
            }

            operation();
            error = null;
            return true;
        }
        finally
        {
            Monitor.Exit(_transitionSync);
        }
    }
    /// <summary>Source that currently holds MOX, or null when MOX is off.
    /// Subscribers (e.g. <c>CwEngine</c>) read this on the
    /// <see cref="TxActiveChanged"/> falling edge to tell apart "I dropped
    /// MOX myself" from "the operator overrode me from the UI".</summary>
    public MoxSource? MoxOwner { get { lock (_sync) return _moxOwner; } }
    internal MoxSource? TunOwner
    {
        get { lock (_sync) return _tunOwner ?? _pendingTunOwner; }
    }

    internal bool TryBeginPaCalibrationLease(out string? error)
    {
        lock (_transitionSync)
        {
            lock (_sync)
            {
                if (_paCalibrationLeaseActive)
                {
                    error = "PA calibration is already running.";
                    return false;
                }
                if (ActiveOrPendingIntentLocked() is { } held)
                {
                    error = $"TX held by {held}; unkey before PA calibration.";
                    return false;
                }
                _paCalibrationLeaseActive = true;
            }
        }
        error = null;
        return true;
    }

    /// <summary>True while PA calibration owns the transmitter, between its
    /// TUN pulses too.</summary>
    internal bool IsPaCalibrationLeaseActive
    {
        get { lock (_sync) return _paCalibrationLeaseActive; }
    }

    internal void EndPaCalibrationLease()
    {
        lock (_transitionSync)
        {
            lock (_sync) _paCalibrationLeaseActive = false;
        }
    }
    // Caller holds _sync. A two-tone key the Agent has not yet confirmed owns
    // the transmitter for admission and release ownership exactly as TwoTone.
    private TransmitIntent? ActiveOrPendingIntentLocked() =>
        _activeIntent ?? (_externalTwoTonePending ? TransmitIntent.TwoTone : null);

    internal EngineTransmitSafetyModule Safety => _safety;
    internal long TransitionRevision { get { lock (_sync) return _transitionRevision; } }
    internal bool IsMicIqProducerAllowed
    {
        get
        {
            lock (_sync)
                return _activeIntent is null
                    || (_activeIntent == TransmitIntent.Mox && _moxOwner != MoxSource.Cwx);
        }
    }

    /// <summary>
    /// Fires on every change to combined TX-active state
    /// (<c>IsMoxOn || IsTunOn</c>). Argument is the new combined value.
    /// Fired OFF the <c>_sync</c> lock so subscribers can call back into
    /// the service without deadlocking.
    ///
    /// <para>Primary subscriber: <see cref="NativeAudioSink"/> uses this
    /// to drain the RX audio ring on the rising edge so the operator
    /// hears instant silence on TX rather than the accumulated
    /// radio-clock-vs-soundcard-clock backlog. See issue #403 for the
    /// symptom this addresses on Windows.</para>
    /// </summary>
    public event Action<bool>? TxActiveChanged;

    /// <summary>
    /// Raised before a source attempts a rising transmit edge. The leased
    /// product-plugin port uses this pre-admission seam to relinquish its key
    /// before an operator, hardware, TUNE, CAT, or TCI request is evaluated.
    /// </summary>
    internal event Action<MoxSource>? TransmitRequested;

    // Last TX-active value observed by the firing path. Read+written
    // under _sync inside the helpers below. The "fire off the lock"
    // contract above means we capture the new value under the lock,
    // release it, then raise — so two rapid edges from different
    // threads can never reorder a stale notification past a fresh one.
    private bool _lastTxActiveFired;

    /// <summary>
    /// Recompute combined TX-active state under the lock; on change,
    /// capture the new value for off-lock notification. Returns the
    /// captured value or null if unchanged. Caller must invoke
    /// <see cref="RaiseTxActiveChanged"/> with the result outside the
    /// lock.
    /// </summary>
    private bool? CaptureTxActiveChangeUnderLock()
    {
        bool now = _moxOn || _tunOn;
        if (now == _lastTxActiveFired) return null;
        _lastTxActiveFired = now;
        return now;
    }

    private void RaiseTxActiveChanged(bool? captured)
    {
        if (captured is null) return;
        var handlers = TxActiveChanged?.GetInvocationList();
        if (handlers is null) return;
        foreach (var handler in handlers)
        {
            try { ((Action<bool>)handler)(captured.Value); }
            catch (Exception ex)
            {
                // Decision 12: one observer cannot starve later lifecycle
                // consumers (notably CW cancellation) of a falling edge.
                _log.LogWarning(ex, "tx.txActiveChanged subscriber threw");
            }
        }
    }

    /// <summary>
    /// Every UI client is gone. Release a UI-owned MOX so the radio cannot be
    /// left keyed with nobody able to unkey it.
    ///
    /// This closes a genuine dead-carrier hole: on a websocket drop the browser
    /// reverts its own indicator to RX and stops the mic uplink, on the belief
    /// (stated in ws-client.ts) that the hub unkeys server-side. It did not — so
    /// a blip mid-over left the radio transmitting silence into the amp until
    /// the TX timeout eventually caught it.
    ///
    /// Deliberately narrow on two axes:
    /// <list type="bullet">
    /// <item>Only when the LAST client leaves. With another browser still
    /// attached somebody can see the TX state and unkey it, and yanking MOX
    /// because a second tab closed would be its own surprise.</item>
    /// <item>Only when <see cref="MoxSource.UI"/> owns MOX. Hardware PTT, TCI,
    /// CAT, CW and plugin keying do not belong to the browser and must survive
    /// it closing — a footswitch-held transmission must not end because a
    /// webview died.</item>
    /// </list>
    /// TUN is left alone: it is not reachable from a disconnected UI either, but
    /// it is an operator-explicit carrier that the TX timeout already bounds.
    /// </summary>
    internal void OnLastClientDisconnected()
    {
        // Held across the check AND the release: UI is the master override, so a
        // hardware PTT that grabbed MOX in a gap between the two would be
        // unkeyed by this. _transitionSync is reentrant and TrySetMox takes it
        // itself, with the same _transitionSync -> _sync ordering used
        // throughout, so nesting here is safe.
        lock (_transitionSync)
        {
            MoxSource? owner;
            bool moxOn;
            lock (_sync)
            {
                owner = _moxOwner;
                moxOn = _activeIntent == TransmitIntent.Mox;
            }
            if (!moxOn || owner != MoxSource.UI) return;
            _log.LogWarning(
                "tx.ui.gone releasing UI-owned MOX — last websocket client disconnected while keyed");
            if (!TrySetMoxOffUnderTransitionLock(MoxSource.UI, onPostWireIdle: null,
                out var error, drainZeroHoldVoice: false) && error is not null)
                _log.LogWarning("tx.ui.gone MOX release failed: {Error}", error);
        }
    }

    private void OnRadioDisconnected()
    {
        RequestReleaseTailAbort();
        lock (_transitionSync)
        {
            ClearReleaseTailAbort();
            bool wasActive;
            lock (_sync) wasActive = _activeIntent is not null;
            PrepareTxMonitorForTransmitStart(clearTransmitIntent: true);
            _safety.RecordTrip();
            ConvergeToSafeIdle(faultLatched: true);
            if (wasActive)
                _log.LogInformation("tx.disconnect.clear");
            // The session-only TX monitor arm can be set while RX/idle. Always
            // publish its authoritative cleared state so connected clients do
            // not leave the TX button visibly armed after a radio disconnect.
            BroadcastMoxState(moxOn: false, tunOn: false);
        }
    }

    // TwoTone latch — independent of MOX/TUN. Set by RadioService.SetTwoTone
    // on every state mutation. TxTuneDriver polls it so the WDSP TXA pump
    // runs even when no mic uplink is feeding fexchange2 (PostGen mode=1
    // injects the two-tone excitation regardless of mic input).
    public bool IsTwoToneOn { get; private set; }
    internal void SetTwoToneOn(bool on) { IsTwoToneOn = on; }

    public DateTime? MoxStartedAt { get { lock (_sync) return _moxStartedAt; } }
    public DateTime? TunStartedAt { get { lock (_sync) return _tunStartedAt; } }

    // Test seams: drive the keyed-at timestamps directly from a unit test
    // without routing through TrySetMox/TrySetTun (which require an active
    // Protocol1 client). Only the TxMetersService timeout path reads them.
    internal void SetMoxStartedAtForTest(DateTime? t) { lock (_sync) _moxStartedAt = t; }
    internal void SetTunStartedAtForTest(DateTime? t) { lock (_sync) _tunStartedAt = t; }

    internal static bool IsPreKeyMuteOpen(long openAtTicks, long nowTicks) =>
        openAtTicks != 0L && nowTicks < openAtTicks;

    private static long DelayMsToStopwatchTicks(int delayMs) =>
        (long)(delayMs / 1000.0 * System.Diagnostics.Stopwatch.Frequency);

    private void RebasePreKeyDeadlineIfStillActive(bool tune, long delayTicks)
    {
        if (delayTicks <= 0) return;

        lock (_sync)
        {
            if (tune ? !_tunOn : !_moxOn) return;
            Interlocked.Exchange(ref _preKeyOpenAtTicks, _stopwatchTicks() + delayTicks);
        }
    }

    private TransmitSafetySnapshot CaptureSafetySnapshot(
        StateDto state,
        TransmitIntent? activeIntent,
        MoxSource? source = null,
        ExternalReceiverContext? externalContext = null)
    {
        if (externalContext is { } external)
            state = state with
            {
                Status = ConnectionStatus.Connected,
                VfoHz = external.VfoHz,
                Mode = external.Mode,
                TxReceiverIndex = 0,
                SplitEnabled = false,
                SplitTxHz = 0,
                XitEnabled = false,
                XitHz = 0,
            };
        long txHz = RadioFrequencyResolver.TxFrequencyHz(state);
        TransverterBandDto? profile = _radio.TryResolveTransverterBand(txHz, out var resolved)
            ? resolved
            : null;
        // Above 60 MHz a transverter profile is required, unless the active source declared that it transmits on this
        // frequency natively (an FT-991A on 144 / 430 MHz). The regulatory band plan is still checked afterwards.
        bool profileRequired = profile is not null
            || (txHz > TransverterFrequencyConverter.MaximumRadioFrequencyHz
                && !_radio.NativeTransmitRangeContains(txHz));
        return new TransmitSafetySnapshot(
            state,
            externalContext is not null || _radio.IsConnected,
            _radio.ConnectedBoardKind,
            _radio.EffectiveOrionMkIIVariant,
            _bandPlan.CurrentRegion,
            _bandPlan.CurrentPlan,
            _bandPlan.TxGuardIgnore,
            activeIntent,
            source,
            profileRequired,
            profile,
            ExternalRadio: externalContext is not null);
    }

    private bool EvaluateAdmission(
        TransmitIntent intent,
        MoxSource? source,
        out string? error,
        bool paCalibrationLeaseOwner = false)
    {
        if (_radio.ReceiveOnly)
        {
            error = StationReceiveOnlyPolicy.TransmitDenied;
            return false;
        }
        TransmitIntent? active;
        lock (_sync)
        {
            active = _activeIntent;
            if (_paCalibrationLeaseActive && !paCalibrationLeaseOwner)
            {
                error = "PA calibration owns the transmitter.";
                return false;
            }
            // Exclusive ownership holds while the Agent answers an external key.
            if (_externalTwoTonePending)
            {
                error = "A two-tone key is waiting for the external radio to confirm it.";
                return false;
            }
        }
        var state = _radio.Snapshot();
        if (source == MoxSource.ProductPlugin
            && Volatile.Read(ref _publicListenerMoxGeneration) != 0
            && !HasPublicListenerVoiceMode(state))
        {
            error = "public listener transmit requires the station's active TX receiver in a voice mode";
            return false;
        }
        if (!_pipeline.IsPsTransitionReady || (state.PsEnabled && !_pipeline.IsPsArmApplied))
        {
            error = "PureSignal is still preparing or could not arm. Wait for it to finish or disarm PureSignal before transmitting.";
            return false;
        }
        ExternalReceiverContext? external = intent == TransmitIntent.TwoTone &&
            _pipeline.TryGetExternalTransmitContext(out var context) ? context : null;
        var channel = Volatile.Read(ref _productPluginTxChannelConstraint);
        if (source == MoxSource.ProductPlugin
            && channel is not null
            && !channel.Matches(state, _radio.IsTransverterActive))
        {
            error = channel.OperatorText;
            return false;
        }
        var decision = _safety.EvaluateKeyOn(
            intent,
            CaptureSafetySnapshot(state, active, source, external));
        if (decision.Allowed)
        {
            error = null;
            return true;
        }

        error = decision.OperatorText;
        if (decision.ReasonCode is TransmitSafetyReasonCode.UnknownBoard
            or TransmitSafetyReasonCode.UnknownBoardVariant)
        {
            _radio.ApplyTxSafetyInhibit();
        }
        _log.LogWarning(
            "tx.safety.blocked intent={Intent} reason={Reason} detail={Detail}",
            intent,
            decision.ReasonCode,
            decision.OperatorText);
        if (decision.ReasonCode == TransmitSafetyReasonCode.OutOfBand)
            _hub.Broadcast(new AlertFrame(AlertKind.OutOfBand, decision.OperatorText));
        return false;
    }

    internal bool ValidateAnalyzerSweep(long startHz, long endHz, int points, out string? error)
    {
        StateDto state = _radio.Snapshot();
        if (state.TxReceiverIndex != 0 || RadioFrequencyResolver.IsSplitEnabledForTx(state) || state.XitEnabled)
        {
            error = "Select RX1 as the TX receiver and turn SPLIT and XIT off before an antenna sweep.";
            return false;
        }

        TransmitIntent? active;
        lock (_sync) active = _activeIntent;
        for (int i = 0; i < points; i++)
        {
            long hz = startHz + (long)Math.Round((endHz - startHz) * i / (double)(points - 1));
            var candidate = state with { VfoHz = hz };
            TransmitSafetyDecision decision = _safety.EvaluateKeyOn(
                TransmitIntent.Tun,
                CaptureSafetySnapshot(candidate, active, MoxSource.Analyzer));
            if (!decision.Allowed)
            {
                error = $"Analyzer sweep blocked at {hz / 1_000_000.0:F6} MHz: {decision.OperatorText}";
                return false;
            }
        }

        error = null;
        return true;
    }

    private TransmitSafetyDecision EvaluateDriveRequest(int requestedPercent)
    {
        TransmitIntent? active;
        MoxSource? source;
        lock (_sync)
        {
            active = _activeIntent;
            source = active == TransmitIntent.Tun ? _tunOwner : _moxOwner;
        }
        return _safety.ResolveEffectiveDrive(
            requestedPercent,
            CaptureSafetySnapshot(_radio.Snapshot(), active, source));
    }

    private bool EvaluateHardwareCwArm(StateDto state)
    {
        TransmitIntent? active;
        MoxSource? owner;
        lock (_sync)
        {
            active = _activeIntent;
            owner = _moxOwner;
        }
        // Hardware-owned MOX is the FPGA keyer's own transmission, not a
        // competing intent. Mirror TrySetMox's source-aware block exemption so
        // a settings re-push cannot disarm the keyer that currently owns TX.
        bool hardwareActive = active == TransmitIntent.Mox && owner == MoxSource.Hardware;
        if (!hardwareActive && IsPsStateUnsettled(state))
        {
            ReevaluateHardwareCwArmWhenPsSettles();
            return false;
        }
        if (hardwareActive)
            active = null;
        return _safety.EvaluateHardwareCwArm(
            CaptureSafetySnapshot(state, active)).Allowed;
    }

    // PureSignal work is queued or failed, or an arm is published but not yet
    // applied. Also handed to RadioService as the after-state-change recheck,
    // so a PS arm published while the keyer is armed is vetoed and its settle
    // re-evaluation is scheduled behind the work the arm queued. Cheap on every
    // state change: one short pipeline lock, the engine lock only while PS is
    // enabled, and no allocation.
    private bool IsPsStateUnsettled(StateDto state) =>
        !_pipeline.IsPsTransitionReady || (state.PsEnabled && !_pipeline.IsPsArmApplied);

    // The PS arm/disarm work item a hardware CW re-evaluation is already
    // scheduled behind. Taken inside RadioService.PushCwToP2 and under
    // _psCwBlockSync; the only lock taken while it is held is the pipeline's
    // _psArmWorkSync (reading the tail), which never takes another lock.
    private readonly object _hardwareCwPsSettleSync = new();
    private Task? _hardwareCwPsSettleWork;

    // RadioService evaluates the PS veto above once per keyer push, and a PS
    // transition settling is not itself a push. The P2 connect pushes the
    // keyer while its connect-time PS replay is still running, so without a
    // re-evaluation the radio's keyer stays disarmed (a paddle keys like a
    // straight key) until an unrelated mode or CW settings change re-pushes.
    // Schedule one re-push per PS work item. When it settles the veto runs
    // again; if newer work has been queued by then, that evaluation schedules
    // behind the newer work. Work that has settled and still vetoes (a failed
    // transition) gets exactly one re-push and no more, so this cannot spin.
    private void ReevaluateHardwareCwArmWhenPsSettles()
    {
        Task work;
        lock (_hardwareCwPsSettleSync)
        {
            // Read the tail under this lock so two concurrent vetoes cannot
            // record an older tail over a newer one, or register one work item
            // twice. Tails are only ever replaced by newer work.
            work = _pipeline.WaitForPsArmTransitionsAsync();
            if (ReferenceEquals(_hardwareCwPsSettleWork, work)) return;
            _hardwareCwPsSettleWork = work;
        }
        // Not ExecuteSynchronously: this runs inside PushCwToP2 before it
        // writes the config, and already-settled work would otherwise run the
        // re-push re-entrantly inside that push (or on the PS worker thread).
        // PushCwToP2's sequence guard keeps the outer vetoed push from
        // overwriting the re-push when the two race.
        _ = work.ContinueWith(_ =>
        {
            // After a disconnect the re-push is a no-op (no P2 client), and
            // after RadioService teardown it is skipped.
            try { _radio.RefreshHardwareCwArmPermission(); }
            catch (Exception ex) { _log.LogWarning(ex, "tx.cw.arm re-evaluation after PS transition failed"); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void OnTransmitSafetyStateChanging(StateDto current, StateDto proposed)
    {
        // Decision 6: disconnect and every other unkey path bypass admission.
        // The disconnect event that follows this mutation owns convergence;
        // vetoing the state edge would strand the transport in a half-cleared
        // state and prevent that cleanup from running.
        if (current.Status == ConnectionStatus.Connected
            && proposed.Status != ConnectionStatus.Connected)
            return;
        var channel = Volatile.Read(ref _productPluginTxChannelConstraint);
        if (channel is not null && !channel.Matches(proposed, _radio.IsTransverterActive))
        {
            // Teardown can republish generator state while a newly saved
            // transverter setting is invalid. Only the thread already doing
            // that teardown may pass this reentrant cleanup edge.
            if (Monitor.IsEntered(_transitionSync) && _productPluginChannelTripInProgress) return;
            long generation;
            lock (_sync)
                generation = _moxOn && _moxOwner == MoxSource.ProductPlugin
                    ? _productPluginMoxGeneration : 0;
            // Reject before committing the proposed state. Convergence must
            // run after RadioService releases its lock: DSP callbacks hold
            // their engine lock while reading radio snapshots.
            throw new TransmitSafetyRejectedException(channel.OperatorText,
                generation == 0 ? null : () => TripProductChannelIfCurrent(channel, generation));
        }
        if (Volatile.Read(ref _publicListenerMoxGeneration) != 0
            && RadioFrequencyResolver.TxReceiver(current).Mode != RadioFrequencyResolver.TxReceiver(proposed).Mode)
            throw new TransmitSafetyRejectedException("Release public listener transmit before changing the TX mode.");
        if (!SafetyRelevantStateChanged(current, proposed)) return;
        // CAT may restore the receive dial after the radio wire has dropped
        // while post-wire DSP teardown is still serialized by _transitionSync.
        // Once host intent is clear there is no active transmission to
        // revalidate, so that safe RX-only tune must not be rejected merely
        // because teardown still owns the transition lock.
        TransmitIntent? activeIntent;
        // This callback may already hold RadioService._sync. Keep the TxService
        // lock field-only, release it, then make the reentrant radio read.
        lock (_sync) activeIntent = _activeIntent;
        if (activeIntent is null && !_radio.IsMox) return;
        if (!Monitor.TryEnter(_transitionSync))
            throw new TransmitSafetyRejectedException("TX state change blocked while a transmit transition is in progress");
        try
        {
            TransmitIntent? active;
            MoxSource? source;
            lock (_sync)
            {
                active = _activeIntent;
                source = active == TransmitIntent.Tun ? _tunOwner : _moxOwner;
            }
            if (active is null) return;
            if (_radio.IsProtocol2Active && _radio.WouldChangeProtocol2TxLowPassFilter(current, proposed))
                throw new TransmitSafetyRejectedException("Unkey before changing to a frequency that uses a different TX low-pass filter.");
            var decision = _safety.RevalidateActive(
                active.Value,
                CaptureSafetySnapshot(proposed, active, source));
            if (decision.Allowed) return;

            // Decision 2/6: a safety-invalid active edit must use the same
            // unconditional fault path as every other active revalidation.
            TryTripForAlert(AlertKind.OutOfBand, decision.OperatorText);
            throw new TransmitSafetyRejectedException(decision.OperatorText);
        }
        finally
        {
            Monitor.Exit(_transitionSync);
        }
    }

    private void OnBandPlanChanged()
    {
        lock (_transitionSync)
        {
            TransmitIntent? active;
            MoxSource? source;
            lock (_sync)
            {
                active = _activeIntent;
                source = active == TransmitIntent.Tun ? _tunOwner : _moxOwner;
            }
            if (active is null)
            {
                _radio.RefreshHardwareCwArmPermission();
                return;
            }
            var decision = _safety.RevalidateActive(
                active.Value,
                CaptureSafetySnapshot(_radio.Snapshot(), active, source));
            if (!decision.Allowed)
                TryTripForAlert(AlertKind.OutOfBand, decision.OperatorText);
            else
                _radio.RefreshHardwareCwArmPermission();
        }
    }

    private void TripProductChannelIfCurrent(ProductPluginTxChannelConstraint channel, long generation)
    {
        // A radio setter may run inside a DSP callback while another transition
        // waits for DSP. The rejected edit is already blocked; never wait here.
        if (!Monitor.TryEnter(_transitionSync)) return;
        try
        {
            lock (_sync)
            {
                if (!_moxOn || _moxOwner != MoxSource.ProductPlugin
                    || _productPluginMoxGeneration != generation
                    || !ReferenceEquals(_productPluginTxChannelConstraint, channel)) return;
            }
            _productPluginChannelTripInProgress = true;
            try { TryTripForAlert(AlertKind.OutOfBand, channel.OperatorText); }
            finally { _productPluginChannelTripInProgress = false; }
        }
        finally { Monitor.Exit(_transitionSync); }
    }

    private static bool SafetyRelevantStateChanged(StateDto current, StateDto proposed) =>
        current.Status != proposed.Status
        || current.VfoHz != proposed.VfoHz
        || current.Mode != proposed.Mode
        || current.TxFilterLowHz != proposed.TxFilterLowHz
        || current.TxFilterHighHz != proposed.TxFilterHighHz
        || current.XitEnabled != proposed.XitEnabled
        || current.XitHz != proposed.XitHz
        || current.TwoToneFreq1 != proposed.TwoToneFreq1
        || current.TwoToneFreq2 != proposed.TwoToneFreq2
        || current.TxReceiverIndex != proposed.TxReceiverIndex
        || current.TxVfo != proposed.TxVfo
        || RadioFrequencyResolver.TxFrequencyHz(current) != RadioFrequencyResolver.TxFrequencyHz(proposed)
        || !ReceiverTxStateEqual(current, proposed);

    private static bool ReceiverTxStateEqual(StateDto left, StateDto right)
    {
        int index = Math.Max(left.TxReceiverIndex, right.TxReceiverIndex);
        if (index <= 0) return true;
        var l = left.Receivers?.FirstOrDefault(r => r.Index == index);
        var r = right.Receivers?.FirstOrDefault(x => x.Index == index);
        return l?.VfoHz == r?.VfoHz && l?.Mode == r?.Mode;
    }

    private void PrepareTxMonitorForTransmitStart(bool clearTransmitIntent = false)
    {
        if (clearTransmitIntent) SetMonitorOnTransmitUnsafe(false);
        _pipeline.SetTxMonitorMeterOnly(false);
        if (!_radio.Snapshot().TxMonitorEnabled) return;
        _radio.SetTxMonitor(new TxMonitorSetRequest(false));
    }

    private void ActivateTxMonitorForMox()
    {
        _pipeline.SetTxMonitorMeterOnly(false);
        bool enabled = MonitorOnTransmit;
        if (_radio.Snapshot().TxMonitorEnabled == enabled) return;
        _radio.SetTxMonitor(new TxMonitorSetRequest(enabled));
    }

    private void BroadcastMoxState(
        bool moxOn,
        bool tunOn,
        MoxSource source = MoxSource.UI) =>
        _hub.Broadcast(new MoxStateFrame(
            MoxOn: moxOn,
            TunOn: tunOn,
            Source: source,
            TxMonitorEnabled: _radio.Snapshot().TxMonitorEnabled,
            MonitorOnTransmit: MonitorOnTransmit));

    /// <summary>Recent key-ups and releases for the Submit-an-Issue report
    /// (issue #2374). Records only; never gates a transition.</summary>
    internal TransmitHistory History => _history;

    private long NextTransitionRevision()
    {
        lock (_sync) return ++_transitionRevision;
    }

    private void CommitActiveIntent(
        TransmitIntent intent,
        MoxSource? source,
        long revision,
        bool armPreKey)
    {
        bool? changed;
        lock (_sync)
        {
            _activeIntent = intent;
            _transitionRevision = revision;
            // Arm the IQ mute before publishing any latch read by a producer.
            Interlocked.Exchange(ref _preKeyOpenAtTicks, armPreKey ? long.MaxValue : 0);
            _moxOn = intent is TransmitIntent.Mox or TransmitIntent.TwoTone;
            _tunOn = intent == TransmitIntent.Tun;
            _moxStartedAt = _moxOn ? DateTime.UtcNow : null;
            _tunStartedAt = _tunOn ? DateTime.UtcNow : null;
            _moxOwner = _moxOn ? source : null;
            _tunOwner = _tunOn ? source : null;
            IsTwoToneOn = intent == TransmitIntent.TwoTone;
            _keyedAtTicks = _stopwatchTicks();
            changed = CaptureTxActiveChangeUnderLock();
        }
        _history.Record(new TransmitHistoryEntry(
            DateTimeOffset.UtcNow,
            "key",
            intent.ToString(),
            source?.ToString(),
            _radio.Snapshot().Mode.ToString()));
        RaiseTxActiveChanged(changed);
    }

    private void ClearHostIntent(long revision)
    {
        ClearProductPluginTxChannelConstraint();
        bool? changed;
        lock (_sync)
        {
            _activeIntent = null;
            _transitionRevision = revision;
            _moxOn = false;
            _tunOn = false;
            _moxStartedAt = null;
            _tunStartedAt = null;
            _moxOwner = null;
            _productPluginMoxGeneration = 0;
            _publicListenerMoxLeaseId = null;
            Volatile.Write(ref _publicListenerMoxGeneration, 0);
            _remoteTxLeaseId = null;
            _tunOwner = null;
            IsTwoToneOn = false;
            Interlocked.Exchange(ref _preKeyOpenAtTicks, 0);
            changed = CaptureTxActiveChangeUnderLock();
        }
        RaiseTxActiveChanged(changed);
    }

    // Set by an emergency release (trip, disconnect, dead-man) before it waits
    // for _transitionSync, so an operator release that is holding the key for
    // a CW ID tail stops at the next block instead of making the emergency
    // wait out the ID. Cleared by that emergency path once it holds the lock
    // (any tail it interrupted has returned by then).
    private int _releaseTailAbortRequested;

    internal bool IsReleaseTailAbortRequested() => Volatile.Read(ref _releaseTailAbortRequested) != 0;

    private void RequestReleaseTailAbort() => Volatile.Write(ref _releaseTailAbortRequested, 1);

    private void ClearReleaseTailAbort() => Volatile.Write(ref _releaseTailAbortRequested, 0);

    // Operator voice keying: the sources whose over carries speech and so an
    // automatic FM access burst. TCI / CWX / plugins / WAV / analyzer keying
    // drive digital, CW or recorded audio and never get one.
    private static bool IsToneBurstKeySource(MoxSource source) =>
        source is MoxSource.UI or MoxSource.Hardware or MoxSource.Midi or MoxSource.Cat;

    /// <summary>FM access tone burst at the start of an over (Zeus extension,
    /// European repeaters): MOX/PTT/VOX-keyed voice TX whose TX mode is FM with
    /// <see cref="FmConfig.ToneBurstOnKeyUp"/> set. Not TUN, two-tone, CW or
    /// digital. Best-effort — a failure never affects the key-up.</summary>
    private void ArmFmToneBurstOnKeyUp(MoxSource source)
    {
        if (!IsToneBurstKeySource(source)) return;
        try
        {
            var state = _radio.Snapshot();
            if (RadioFrequencyResolver.TxReceiver(state).Mode != RxMode.FM) return;
            var fm = (state.Fm ?? FmConfig.Default).Normalized();
            if (!fm.ToneBurstOnKeyUp) return;
            ArmFmToneBurst(state, fm);
        }
        catch (Exception ex) { _log.LogWarning(ex, "tx.fm.burst.keyUp failed"); }
    }

    /// <summary>POST /api/fm/burst: send the access burst now. Allowed only
    /// while operator MOX is keyed and the TX mode is FM; never keys the
    /// transmitter. <paramref name="error"/> explains a refusal.</summary>
    public bool TryStartFmToneBurst(out string? error)
    {
        lock (_transitionSync)
        {
            TransmitIntent? active;
            MoxSource? owner;
            lock (_sync) { active = _activeIntent; owner = _moxOwner; }
            if (active != TransmitIntent.Mox || owner == MoxSource.Cwx)
            {
                error = "tone burst requires keyed voice transmit (MOX/PTT); the transmitter is not keyed";
                return false;
            }
            var state = _radio.Snapshot();
            if (RadioFrequencyResolver.TxReceiver(state).Mode != RxMode.FM)
            {
                error = "tone burst requires FM transmit mode";
                return false;
            }
            if (!ArmFmToneBurst(state, (state.Fm ?? FmConfig.Default).Normalized()))
            {
                error = "TX audio path is not available";
                return false;
            }
            error = null;
            return true;
        }
    }

    private bool ArmFmToneBurst(StateDto state, FmConfig fm)
    {
        double micGainDb = DspPipelineService.ResolveEffectiveTxAudioProfile(state, RxMode.FM).MicGainDb;
        return _pipeline.ArmFmToneBurst(fm.ToneBurstHz, fm.ToneBurstMs, micGainDb);
    }

    private void DrainMoxTailBestEffort(bool drainZeroHoldVoice = false)
    {
        // An unfinished access burst never runs into the release tail.
        try { _pipeline.CancelFmToneBurst(); }
        catch (Exception ex) { _log.LogWarning(ex, "tx.tail.fmBurst.cancel.failed"); }
        var state = _radio.Snapshot();
        try { _pipeline.DrainFreeDvTxTail(); }
        catch (Exception ex) { _log.LogWarning(ex, "tx.tail.freedv.failed"); }

        // A CW station ID already on the air is finished before the key drops,
        // so it goes out once instead of being cut and resent on every over.
        // Its tail flushes the operator's last partial block and TXA itself, so
        // the voice tail is skipped: its mic settle window would otherwise
        // admit audio from seconds after the operator let go.
        // The operator's UI cleared its MOX button optimistically on release;
        // while the key is held for the ID, re-assert the true keyed state so
        // no client shows receive while the radio is still transmitting. The
        // off-edge after convergence clears it as usual.
        MoxSource holdSource;
        lock (_sync) holdSource = _moxOwner ?? MoxSource.UI;
        bool cwIdHeld = false;
        try
        {
            cwIdHeld = _pipeline.DrainCwIdTail(
                IsReleaseTailAbortRequested,
                () => BroadcastMoxState(moxOn: true, tunOn: false, holdSource));
        }
        catch (Exception ex) { _log.LogWarning(ex, "tx.tail.cwid.failed"); }
        // An emergency release is waiting for the transition lock: drop the
        // wire now instead of running the voice tail or roger beep first.
        if (IsReleaseTailAbortRequested())
        {
            _log.LogWarning("tx.tail skipped: emergency release pending");
            return;
        }

        int tailMs = _radio.TxMoxTailDelayMs;
        var txMode = RadioFrequencyResolver.TxReceiver(state).Mode;
        bool automaticZeroHold = drainZeroHoldVoice && SupportsZeroHoldVoiceDrain(state.Mode)
            && SupportsZeroHoldVoiceDrain(txMode);
        if (!cwIdHeld && (tailMs > 0 || automaticZeroHold)
            && !IsCwMode(state.Mode) && !_pipeline.IsFreeDvActive)
        {
            try
            {
                if (IsVoiceTxMode(state.Mode))
                {
                    if (!_pipeline.DrainVoiceTxTail(tailMs, IsReleaseTailAbortRequested))
                        HoldTailDelayUnlessAborted(tailMs);
                }
                else
                {
                    // Timing-exact digital modes keep their configured wire
                    // hold without clocking synthetic voice audio through TXA.
                    HoldTailDelayUnlessAborted(tailMs);
                }
            }
            catch (Exception ex) { _log.LogWarning(ex, "tx.tail.voice.failed"); }
        }
        if (state.RogerBeepEnabled && IsRogerBeepMode(state.Mode))
        {
            try { _pipeline.DrainRogerBeepTail(); }
            catch (Exception ex) { _log.LogWarning(ex, "tx.tail.roger.failed"); }
        }
    }

    private void HoldTailDelayUnlessAborted(int tailMs)
    {
        if (tailMs <= 0) return;
        long stop = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(tailMs / 1000.0 * System.Diagnostics.Stopwatch.Frequency);
        while (!IsReleaseTailAbortRequested())
        {
            long remaining = stop - System.Diagnostics.Stopwatch.GetTimestamp();
            if (remaining <= 0) break;
            Thread.Sleep(Math.Min(10, Math.Max(1,
                (int)Math.Ceiling(remaining * 1000.0 / System.Diagnostics.Stopwatch.Frequency))));
        }
    }

    private void ConvergeToSafeIdle(
        bool faultLatched,
        Action? onPostWireIdle = null,
        bool stopTxMonitor = true,
        string? reason = null,
        TxReleaseTail tail = default)
    {
        long revision = NextTransitionRevision();
        long releaseStartTs = tail.StartTicks ?? _stopwatchTicks();
        TransmitIntent? releasedIntent;
        MoxSource? releasedSource;
        long keyedAtTs;
        lock (_sync)
        {
            releasedIntent = _activeIntent;
            releasedSource = _moxOwner ?? _tunOwner;
            keyedAtTs = _keyedAtTicks;
        }
        // Per-step timings only for a real release; an idle converge (e.g. a
        // disconnect with nothing keyed) is not transmit history.
        var steps = releasedIntent is null ? null : new StringBuilder(160);
        bool releasingPublicListener = _publicListenerMoxLeaseId is not null;
        bool failed = false;
        bool wireDropped = false;
        bool hostClearedEarly = false;
        void Safe(string step, Action action)
        {
            long stepStartTs = _stopwatchTicks();
            try { action(); }
            catch (Exception ex)
            {
                failed = true;
                _log.LogWarning(ex, "tx.safeConverge.failed step={Step} revision={Revision}", step, revision);
            }
            if (steps is not null)
            {
                if (steps.Length > 0) steps.Append(',');
                steps.Append(step).Append(':').Append(
                    TicksToMs(_stopwatchTicks() - stepStartTs).ToString(
                        "0.#", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        // Decision 11/12 ordering: revoke standing self-key permission and IQ
        // egress first, drop the radio wire next, then stop generators and the
        // potentially-blocking DSP teardown. Every action is independently
        // attempted; stale host booleans never suppress convergence.
        Safe("egress.revoke", _pipeline.RevokeTxEgress);
        Safe("voice.onset.cancel", _pipeline.CancelVoiceOnsetBuffer);
        Safe("hardwareCw.disarm", () => _radio.SetHardwareCwSafetyBlocked(true));
        Safe("wire.mox.off", () =>
        {
            string? externalReleaseError = null;
            // A key request still awaiting the Agent is superseded: its answer can
            // no longer commit, and the explicit release below is queued behind it
            // (the Agent answers in order). Nothing in this step waits for the radio.
            // Any convergence ends a committed external two-tone intent.
            _externalTwoToneIntentArmId = 0;
            if (_externalTwoTone is not null)
            {
                _externalTwoTone = null;
                lock (_sync) _externalTwoTonePending = false;
            }
            if (_externalTwoToneKeyed)
                externalReleaseError = RequestExternalTwoToneReleaseLocked();
            _radio.SetMox(false);
            wireDropped = true;
            if (externalReleaseError is not null)
                throw new InvalidOperationException(externalReleaseError);
        });
        var wireDroppedTs = _stopwatchTicks();
        Safe("authority.revoke", () => _radio.SetTxSafetyAuthority(false));
        Safe("generator.tune.off", () => _pipeline.SetTxTune(false));
        Safe("generator.fmBurst.off", _pipeline.CancelFmToneBurst);
        Safe("generator.twoTone.off", () => _radio.SetTwoToneRuntimeEnabled(false));
        Safe("tune.latch.off", _radio.ClearTunActiveForSafety);
        Safe("drive.inhibit", _radio.ApplyTxSafetyInhibit);

        // A CAT release can unblock its ordered command stream once the wire is
        // down and host state reports RX. The potentially-blocking DSP teardown
        // remains behind _transitionSync, so a new TX transition cannot race it;
        // only RX-safe state changes such as the Fake It FA restore may proceed.
        if (onPostWireIdle is not null && wireDropped)
        {
            ClearHostIntent(revision);
            _safety.ObserveConfirmedIdle();
            onPostWireIdle();
            hostClearedEarly = true;
        }

        Safe("dsp.mox.off", () => _pipeline.SetMox(false));
        if (stopTxMonitor) Safe("txMonitor.off", () =>
        {
            // Keep the monitor request asserted through WDSP's MOX-off edge.
            // That makes SetMox(false) leave TXA warm instead of attempting a
            // damped stop after the wire edge has already stopped mic blocks;
            // the latter can wait forever for a final fexchange and strand RX
            // suppression on. SetTxMonitor(false) intentionally leaves an idle
            // TXA warm, so clearing the request after MOX-off is non-blocking.
            _pipeline.SetTxMonitorMeterOnly(false);
            if (_radio.Snapshot().TxMonitorEnabled)
                _radio.SetTxMonitor(new TxMonitorSetRequest(false));
        });
        if (!hostClearedEarly)
        {
            ClearHostIntent(revision);
            _safety.ObserveConfirmedIdle();
            onPostWireIdle?.Invoke();
        }

        if (failed)
        {
            _safety.RecordTrip();
            faultLatched = true;
        }
        if (!faultLatched)
            Safe("hardwareCw.rearm", () => _radio.SetHardwareCwSafetyBlocked(false));

        if (releasingPublicListener || _publicListenerReleaseUnconfirmed)
            _publicListenerReleaseUnconfirmed = failed || !wireDropped;

        long endTs = _stopwatchTicks();
        var teardownMs = TicksToMs(endTs - wireDroppedTs);
        _log.LogInformation(
            "tx.safeConverge revision={Revision} faultLatched={FaultLatched} afterWireMs={Ms:F1}",
            revision,
            faultLatched,
            teardownMs);

        if (releasedIntent is { } intent)
        {
            RecordReleaseTiming(new TransmitHistoryEntry(
                DateTimeOffset.UtcNow,
                "release",
                intent.ToString(),
                releasedSource?.ToString(),
                _radio.Snapshot().Mode.ToString(),
                // Trips and radio disconnects keep their audited literal call
                // shape, so they report as "fault"; the tx.trip / tx.disconnect
                // line logged right after names the cause.
                Reason: reason ?? (faultLatched ? "fault" : "operator"),
                TailConfiguredMs: tail.ConfiguredMs,
                TailMs: tail.EndTicks is { } tailEndTs
                    ? TicksToMs(tailEndTs - releaseStartTs)
                    : null,
                WireDropMs: TicksToMs(wireDroppedTs - releaseStartTs),
                AfterWireMs: teardownMs,
                TotalMs: TicksToMs(endTs - releaseStartTs),
                KeyedMs: keyedAtTs > 0 ? TicksToMs(releaseStartTs - keyedAtTs) : null,
                FaultLatched: faultLatched,
                Failed: failed,
                Steps: steps?.ToString()));
        }
    }

    private void RecordReleaseTiming(TransmitHistoryEntry entry)
    {
        _history.Record(entry);
        _log.LogInformation(
            "tx.release.timing intent={Intent} source={Source} reason={Reason} mode={Mode} "
            + "tailCfgMs={TailCfgMs} tailMs={TailMs} wireDropMs={WireDropMs} afterWireMs={AfterWireMs} "
            + "totalMs={TotalMs} keyedMs={KeyedMs} faultLatched={FaultLatched} failed={Failed} steps={Steps}",
            entry.Intent,
            entry.Source ?? "none",
            entry.Reason,
            entry.Mode,
            entry.TailConfiguredMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none",
            FormatMs(entry.TailMs),
            FormatMs(entry.WireDropMs),
            FormatMs(entry.AfterWireMs),
            FormatMs(entry.TotalMs),
            FormatMs(entry.KeyedMs),
            entry.FaultLatched,
            entry.Failed,
            entry.Steps);
    }

    private static string FormatMs(double? ms) =>
        ms?.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) ?? "none";

    private static double TicksToMs(long ticks) =>
        ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Back-compat shim: callers that don't tag a source get
    /// <see cref="MoxSource.UI"/>, the master override. New callers should
    /// pass an explicit source so the release path can reject foreign drops.</summary>
    public bool TrySetMox(bool on, out string? error)
        => TrySetMox(on, MoxSource.UI, out error);

    private int _instantCwIdRequestActive;

    internal bool TrySendInstantCwId(CwIdService cwId, string? rawCallsign, string? remoteLeaseId, out string? error)
    {
        if (Interlocked.CompareExchange(ref _instantCwIdRequestActive, 1, 0) != 0)
        {
            error = "A CW ID is already being sent.";
            return false;
        }
        try { return SendInstantCwIdCore(cwId, rawCallsign, remoteLeaseId, out error); }
        finally { Volatile.Write(ref _instantCwIdRequestActive, 0); }
    }

    private bool SendInstantCwIdCore(CwIdService cwId, string? rawCallsign, string? remoteLeaseId, out string? error)
    {
        if (!CwIdService.TryNormalizeCallsign(rawCallsign, out var callsign))
        {
            error = "A valid callsign is required (letters, digits and /).";
            return false;
        }
        lock (_transitionSync)
        {
            if (remoteLeaseId is not null && !ValidateRemoteLease(remoteLeaseId, out error)) return false;
            lock (_sync)
            {
                if (ActiveOrPendingIntentLocked() is not null)
                {
                    error = "Stop the current transmission before sending an instant CW ID.";
                    return false;
                }
            }
            if (!IsVoiceTxMode(RadioFrequencyResolver.TxReceiver(_radio.Snapshot()).Mode) || _pipeline.IsFreeDvActive)
            {
                error = "Instant CW ID requires a voice mode with FreeDV off.";
                return false;
            }
            if (cwId.IsSending)
            {
                error = "A CW ID is already being sent.";
                return false;
            }
            if (!_pipeline.ReserveInstantCwId())
            {
                error = "The transmit audio path is unavailable.";
                return false;
            }
            try
            {
                bool keyed = remoteLeaseId is null
                    ? TrySetMox(true, MoxSource.UI, out error)
                    : TrySetRemoteMox(true, remoteLeaseId, MoxSource.UI, out error);
                if (!keyed) return false;
                if (!IsMoxOn || MoxOwner != MoxSource.UI || IsReleaseTailAbortRequested())
                {
                    error = "The instant CW ID transmission was interrupted.";
                    return false;
                }
                if (!IsVoiceTxMode(RadioFrequencyResolver.TxReceiver(_radio.Snapshot()).Mode) || _pipeline.IsFreeDvActive)
                {
                    error = "Instant CW ID requires a voice mode with FreeDV off.";
                    return false;
                }
                if (!cwId.BeginInstant(callsign, _radio.EffectiveTxMoxPreKeyDelayMs, out error)) return false;
                bool drained = _pipeline.DrainCwIdTail(IsReleaseTailAbortRequested);
                bool interrupted = IsReleaseTailAbortRequested();
                if (IsMoxOn)
                {
                    ConvergeToSafeIdle(faultLatched: false, stopTxMonitor: true);
                    BroadcastMoxState(moxOn: false, tunOn: false);
                }
                if (!drained || interrupted || !cwId.InstantCompleted)
                {
                    error = "The CW ID could not be completed.";
                    return false;
                }
                error = null;
                return true;
            }
            finally
            {
                if (IsMoxOn) TryReleaseMoxImmediately(MoxSource.UI, out _);
                _pipeline.ReleaseInstantCwId();
            }
        }
    }

    /// <summary>
    /// Source-aware MOX setter. The <paramref name="source"/> tag determines
    /// whether the call is allowed when MOX is already held by another
    /// source — see <see cref="MoxSource"/> for the rule. UI always wins;
    /// any other source can only drop MOX it itself raised.
    /// </summary>
    public bool TrySetMox(bool on, MoxSource source, out string? error)
    {
        if (on) TransmitRequested?.Invoke(source);
        lock (_transitionSync)
        {
            if (!on)
                return TrySetMoxOffUnderTransitionLock(source, onPostWireIdle: null, out error);

            // Also handle a listener key that won the race after the initial
            // event above but before this local request acquired the TX lock.
            if (source != MoxSource.ProductPlugin && IsPublicListenerMox)
                TransmitRequested?.Invoke(source);
            if (!EvaluateAdmission(TransmitIntent.Mox, source, out error)) return false;
            lock (_sync)
            {
                if (_activeIntent == TransmitIntent.Mox) { error = null; return true; }
            }
            bool publicListener = source == MoxSource.ProductPlugin
                && Volatile.Read(ref _publicListenerMoxGeneration) != 0;
            int preKeyMs = SourceArmsPreKey(source) || publicListener ? _radio.EffectiveTxMoxPreKeyDelayMs : 0;
            var txState = _radio.Snapshot();
            var txMode = RadioFrequencyResolver.TxReceiver(txState).Mode;
            bool armPreKey = preKeyMs > 0 && IsPreKeyVoiceMode(publicListener ? txMode : txState.Mode);
            long preKeyDelayTicks = armPreKey ? DelayMsToStopwatchTicks(preKeyMs) : 0;
            long revision = NextTransitionRevision();
            _safety.AdmitExplicitRequest();
            // A hardware-owned MOX rise is the FPGA keyer's own transmission;
            // disarming it here makes PTT fall, then re-arm, and oscillate.
            // This is the same invariant documented by
            // RadioService.SetHostCwKeying. Host-driven sources must still
            // block the competing hardware keyer.
            if (source != MoxSource.Hardware)
                _radio.SetHardwareCwSafetyBlocked(true);
            try
            {
                if (source == MoxSource.UI && IsPreKeyVoiceMode(txState.Mode)
                    && (_radio.TxMoxTailDelayMs > 0 || (preKeyMs > 0
                        && SupportsZeroHoldVoiceDrain(txState.Mode) && SupportsZeroHoldVoiceDrain(txMode))))
                    _pipeline.BeginVoiceOnsetBuffer(preKeyMs);
                PrepareTxMonitorForTransmitStart();
                _pipeline.RevokeTxEgress();
                _radio.SetTxSafetyAuthority(true);
                _pipeline.SetTxTune(false);
                _radio.SetTwoToneRuntimeEnabled(false);
                _radio.NotifyTunActive(false);
                _pipeline.SetMox(true);
                _pipeline.PrimeTxDspForKeyDown();
                if (!_pipeline.SanitizeProtocol2TxBeforeKeyDown())
                    throw new InvalidOperationException("Protocol 2 pre-key TX-IQ sanitization failed");
                if (!EvaluateAdmission(TransmitIntent.Mox, source, out error))
                    throw new TransmitSafetyRejectedException(error ?? "TX safety revalidation failed");
                MoxAdmittedLockHeldForTest?.Invoke();
                _log.LogInformation("tx.mox.on.recv ts={Ts}",
                    _stopwatchTicks());
                _radio.SetMox(true);
                ActivateTxMonitorForMox();
                _pipeline.CommitTxEgress(revision);
                _pipeline.SetPsMox(true);
                CommitActiveIntent(TransmitIntent.Mox, source, revision, armPreKey);
                RebasePreKeyDeadlineIfStillActive(tune: false, preKeyDelayTicks);
                ArmFmToneBurstOnKeyUp(source);
                _log.LogInformation("tx.mox on=true revision={Revision}", revision);
                BroadcastMoxState(moxOn: true, tunOn: false, source);
                // Still holding the transition lock, after MOX is on. CwEngine
                // re-checks the abort seq once this returns and drops the
                // carrier if HALT landed during the wait. The callback must
                // not call TrySetMox; this lock is already held.
                MoxRiseLockHeldForTest?.Invoke();
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "tx.mox.keyOn.rollback revision={Revision}", revision);
                _safety.RecordTrip();
                ConvergeToSafeIdle(faultLatched: true);
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// CAT transition path. Release preserves the configured pre-wire TX tail,
    /// then unblocks the session as soon as hardware wire and host MOX truth are
    /// RX. Post-wire DSP teardown continues on the thread pool while holding
    /// the normal transition lock. Key-up deliberately remains synchronous and
    /// waits for that lock: CAT responsiveness never takes priority over
    /// completing teardown before a new transmission.
    /// </summary>
    internal async ValueTask<(bool Success, string? Error)> TrySetMoxFromCatAsync(
        bool on,
        CancellationToken cancellationToken)
    {
        if (on)
        {
            bool success = TrySetMox(true, MoxSource.Cat, out string? keyError);
            return (success, keyError);
        }

        var ready = new TaskCompletionSource<(bool Success, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        bool queued = ThreadPool.QueueUserWorkItem(_ =>
        {
            bool success = false;
            string? releaseError = null;
            try
            {
                lock (_transitionSync)
                {
                    success = TrySetMoxOffUnderTransitionLock(
                        MoxSource.Cat,
                        () => ready.TrySetResult((true, null)),
                        out releaseError);
                }
            }
            catch (Exception ex)
            {
                releaseError = ex.Message;
                _log.LogWarning(ex, "tx.mox.cat.release.failed");
            }
            finally
            {
                ready.TrySetResult((success, releaseError));
            }
        });

        if (!queued)
        {
            bool success = TrySetMox(false, MoxSource.Cat, out string? releaseError);
            return (success, releaseError);
        }

        return await ready.Task.WaitAsync(cancellationToken);
    }

    private bool TrySetMoxOffUnderTransitionLock(
        MoxSource source,
        Action? onPostWireIdle,
        out string? error,
        bool drainZeroHoldVoice = true)
    {
        TransmitIntent? active;
        MoxSource? owner;
        lock (_sync) { active = ActiveOrPendingIntentLocked(); owner = _moxOwner; }
        if (active == TransmitIntent.Mox
            && source != MoxSource.UI
            && owner is not null
            && owner != source)
        {
            error = $"MOX held by {owner}; only UI can override";
            return false;
        }
        if (active is not null && active != TransmitIntent.Mox && source != MoxSource.UI)
        {
            error = $"TX held by {active}; only UI can force the master unkey";
            return false;
        }

        var tail = default(TxReleaseTail);
        if (active == TransmitIntent.Mox)
        {
            // The same value DrainMoxTailBestEffort reads, reported next to
            // the measured hold.
            int tailConfiguredMs = _radio.TxMoxTailDelayMs;
            long tailStartTs = _stopwatchTicks();
            DrainMoxTailBestEffort(drainZeroHoldVoice && source == MoxSource.UI && owner == MoxSource.UI);
            tail = new TxReleaseTail(tailStartTs, _stopwatchTicks(), tailConfiguredMs);
        }
        ConvergeToSafeIdle(
            faultLatched: false,
            onPostWireIdle: onPostWireIdle,
            stopTxMonitor: active is not null,
            tail: tail);
        _log.LogInformation("tx.mox on=false");
        BroadcastMoxState(moxOn: false, tunOn: false);
        error = null;
        return true;
    }

    /// <summary>
    /// Dead-man release for the out-of-process product-plugin lease. Unlike a
    /// normal operator release this deliberately skips voice/modem/roger-beep
    /// tails: liveness loss must drop the wire before one 20 ms audio block.
    /// Source ownership is still enforced, and an already-idle transmitter is
    /// a successful no-op.
    /// </summary>
    internal bool TryReleaseMoxImmediately(MoxSource source, out string? error)
    {
        RequestReleaseTailAbort();
        lock (_transitionSync)
        {
            ClearReleaseTailAbort();
            TransmitIntent? active;
            MoxSource? owner;
            lock (_sync) { active = ActiveOrPendingIntentLocked(); owner = _moxOwner; }
            if (active is null)
            {
                error = null;
                return true;
            }
            if (active != TransmitIntent.Mox)
            {
                error = $"TX held by {active}; product lease cannot release it";
                return false;
            }
            if (owner != source)
            {
                error = $"MOX held by {owner}; product lease cannot release it";
                return false;
            }

            ConvergeToSafeIdle(faultLatched: false, reason: "dead-man");
            _log.LogInformation("tx.mox dead-man release source={Source}", source);
            BroadcastMoxState(moxOn: false, tunOn: false);
            error = null;
            return true;
        }
    }

    /// <summary>
    /// Emergency convergence for an authenticated remote session whose
    /// essential transport disappeared while it held transmit authority.
    /// Unlike an operator key-up this bypasses voice, modem, and roger-beep
    /// tails and clears every host-driven transmit intent (MOX, TUN, and
    /// two-tone) regardless of the UI ownership tag used by the remote API.
    /// The normal transition lock makes this atomic with key-down, so a request
    /// already in flight either completes before this convergence or observes
    /// the caller's revoked session authority before it can enter afterward.
    /// </summary>
    internal bool ForceRemoteDisconnectSafeIdle(string leaseId)
    {
        if (string.IsNullOrWhiteSpace(leaseId)) return false;
        RequestReleaseTailAbort();
        lock (_transitionSync)
        {
            ClearReleaseTailAbort();
            bool wasActive;
            lock (_sync)
            {
                _activeRemoteTxLeases.Remove(leaseId);
            }
            // Purge/cancel lease-tagged producers before another source can
            // take ownership after this serialized transition returns.
            NotifyRemoteTxLeaseRevoked(leaseId);
            lock (_sync)
            {
                if (!string.Equals(_remoteTxLeaseId, leaseId, StringComparison.Ordinal))
                    return false;
                wasActive = _activeIntent is not null || _moxOn || _tunOn || IsTwoToneOn || _externalTwoTonePending;
            }

            PrepareTxMonitorForTransmitStart(clearTransmitIntent: true);
            ConvergeToSafeIdle(faultLatched: false, reason: "remote-disconnect");
            if (wasActive)
                _log.LogWarning("tx.remote.disconnect forced safe idle");
            BroadcastMoxState(moxOn: false, tunOn: false);
            return true;
        }
    }

    internal event Action<string>? RemoteTxLeaseRevoked;

    private void NotifyRemoteTxLeaseRevoked(string leaseId)
    {
        var subscribers = RemoteTxLeaseRevoked;
        if (subscribers is null) return;
        foreach (Action<string> subscriber in subscribers.GetInvocationList())
        {
            try { subscriber(leaseId); }
            catch (Exception ex)
            {
                // Producer cleanup is defense-in-depth. One faulty subscriber
                // must never prevent the wire/DSP emergency convergence below.
                _log.LogError(ex, "tx.remote.disconnect producer revoke hook failed");
            }
        }
    }

    internal bool RegisterRemoteTxLease(string leaseId)
    {
        if (!RemoteTxLease.IsValid(leaseId)) return false;
        lock (_transitionSync)
        lock (_sync)
        {
            if (_activeRemoteTxLeases.Contains(leaseId)) return true;
            if (_activeRemoteTxLeases.Count >= MaxRemoteTxLeases) return false;
            return _activeRemoteTxLeases.Add(leaseId);
        }
    }

    internal int RegisteredRemoteTxLeaseCount
    {
        get { lock (_sync) return _activeRemoteTxLeases.Count; }
    }

    internal bool TryRunRemoteLeaseOperation(
        string leaseId,
        Action operation,
        out string? error)
    {
        lock (_transitionSync)
        {
            if (!ValidateRemoteLease(leaseId, out error)) return false;
            operation();
            return true;
        }
    }

    internal bool TrySetRemoteMox(
        bool on,
        string leaseId,
        MoxSource source,
        out string? error)
    {
        lock (_transitionSync)
        {
            // Validation must share the transition lock with the mutation.
            // Otherwise disconnect can revoke the lease between validation
            // and key-down, allowing delayed work to re-key the station.
            if (!ValidateRemoteLease(leaseId, out error)) return false;
            if (!CanRemoteLeaseMutateCurrentIntent(leaseId, on, out error)) return false;
            var success = TrySetMox(on, source, out error);
            if (success && on)
                lock (_sync) _remoteTxLeaseId = leaseId;
            return success;
        }
    }

    internal bool TrySetRemoteTun(bool on, string leaseId, out string? error)
    {
        lock (_transitionSync)
        {
            if (!ValidateRemoteLease(leaseId, out error)) return false;
            if (!CanRemoteLeaseMutateCurrentIntent(leaseId, on, out error)) return false;
            var success = TrySetTun(on, MoxSource.UI, out error);
            if (success && on)
                lock (_sync) _remoteTxLeaseId = leaseId;
            return success;
        }
    }

    // Not wrapped in the transition lock here: an external two-tone key releases
    // it while the external radio answers. The lease is validated under the same
    // lock as the mutation, and again before an external key commits.
    internal bool TrySetRemoteTwoTone(TwoToneSetRequest request, string leaseId, out string? error)
        => TrySetTwoToneCore(request, leaseId, out error);

    internal bool IsRemoteLeaseOwner(string leaseId, MoxSource? source = null)
    {
        lock (_sync)
            return string.Equals(_remoteTxLeaseId, leaseId, StringComparison.Ordinal)
                && (source is null || _moxOwner == source);
    }

    private bool CanRemoteLeaseMutateCurrentIntent(
        string leaseId,
        bool keyDown,
        out string? error)
    {
        lock (_sync)
        {
            if (ActiveOrPendingIntentLocked() is null)
            {
                error = null;
                return true;
            }
            if (string.Equals(_remoteTxLeaseId, leaseId, StringComparison.Ordinal))
            {
                error = null;
                return true;
            }
            error = keyDown
                ? "TX is owned by another local or remote source"
                : "this remote session does not own the active transmission";
            return false;
        }
    }

    private bool ValidateRemoteLease(string leaseId, out string? error)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(leaseId)
                && _activeRemoteTxLeases.Contains(leaseId))
            {
                error = null;
                return true;
            }
        }
        error = string.IsNullOrWhiteSpace(leaseId)
            ? "remote TX lease is required"
            : "remote TX lease is not active";
        return false;
    }

    /// <summary>
    /// Arm or disarm the TwoTone test generator AND key MOX. Mirrors the Thetis
    /// chkTestIMD_CheckedChanged path (setup.cs:11162-11165, 11189-11216):
    /// TwoTone owns the MOX state while armed and unconditionally drops it on
    /// disarm. This matches the operator expectation "press 2-Tone → radio is
    /// transmitting two tones" without a separate MOX press.
    ///
    /// Order on arm: configure PostGen via RadioService.SetTwoTone (which arms
    /// xgen mode=1 with the sideband-correct signed freqs from Group A), THEN
    /// flip MOX on so TXA is alive when the generator starts running. On disarm
    /// the order is reversed — MOX off first so the radio stops emitting RF
    /// before the engine drops the generator run flag.
    /// </summary>
    public bool TrySetTwoTone(TwoToneSetRequest req, out string? error)
        => TrySetTwoToneCore(req, remoteLeaseId: null, out error);

    /// <summary>
    /// The two-tone transaction. On a product-operated radio the far side
    /// owns the wire key, and its answer is a radio round trip: the request is
    /// queued under the transition lock after admission and the pre-key steps,
    /// the answer is awaited with the lock released (no other key-on is admitted
    /// meanwhile), and the key commits under the lock only on a confirmed accept
    /// that is still current and admissible. Anything else rolls back, and every
    /// rollback, unkey, trip or disconnect queues the explicit release.
    /// </summary>
    private bool TrySetTwoToneCore(TwoToneSetRequest req, string? remoteLeaseId, out string? error)
    {
        ArgumentNullException.ThrowIfNull(req);
        // A caller already inside a transition would keep the lock held across
        // the radio round trip; such a caller is refused an external key below.
        bool callerHoldsTransition = Monitor.IsEntered(_transitionSync);
        if (req.Enabled) TransmitRequested?.Invoke(MoxSource.UI);
        ExternalTwoToneKey? pending = null;
        lock (_transitionSync)
        {
            if (remoteLeaseId is not null &&
                (!ValidateRemoteLease(remoteLeaseId, out error) ||
                    !CanRemoteLeaseMutateCurrentIntent(remoteLeaseId, req.Enabled, out error)))
                return false;
            TransmitIntent? active;
            lock (_sync) active = ActiveOrPendingIntentLocked();
            if (!req.Enabled)
            {
                if (active is not null && active != TransmitIntent.TwoTone)
                {
                    error = $"TX held by {active}; unkey it before changing two-tone";
                    return false;
                }
                ConvergeToSafeIdle(
                    faultLatched: false,
                    stopTxMonitor: active is not null);
                _log.LogInformation("tx.twoTone on=false");
                BroadcastMoxState(moxOn: false, tunOn: false);
                error = null;
                return true;
            }

            if (!EvaluateAdmission(TransmitIntent.TwoTone, MoxSource.UI, out error)) return false;
            if (active == TransmitIntent.TwoTone)
            {
                // Live tone edits are revalidated by RadioService's pre-commit
                // safety hook; the intent and egress revision remain unchanged.
                try
                {
                    _radio.SetTwoTone(req);
                    if (remoteLeaseId is not null) lock (_sync) _remoteTxLeaseId = remoteLeaseId;
                    error = null;
                    return true;
                }
                catch (TransmitSafetyRejectedException ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            bool external = _pipeline.TryGetExternalTransmitContext(out _);
            if (external && callerHoldsTransition)
            {
                error = "An external two-tone key cannot start inside another transmit transition.";
                return false;
            }
            // An earlier release the Agent has not confirmed may still hold its key.
            if (_externalTwoToneKeyed)
            {
                if (_externalTwoToneRelease is null) _ = RequestExternalTwoToneReleaseLocked();
                error = "The previous external two-tone release has not been confirmed yet.";
                return false;
            }

            int preKeyMs = _radio.EffectiveTxMoxPreKeyDelayMs;
            long preKeyDelayTicks = preKeyMs > 0 ? DelayMsToStopwatchTicks(preKeyMs) : 0;
            long revision = NextTransitionRevision();
            _safety.AdmitExplicitRequest();
            _radio.SetHardwareCwSafetyBlocked(true);
            try
            {
                PrepareTxMonitorForTransmitStart(clearTransmitIntent: true);
                _pipeline.RevokeTxEgress();
                _radio.SetTxSafetyAuthority(true);
                _pipeline.SetTxTune(false);
                // Decision 11: generator and normal drive/OC revision are both
                // applied before the rising wire edge.
                _radio.SetTwoTone(req);
                _radio.NotifyTunActive(false);
                _pipeline.SetMox(true);
                if (!_pipeline.SanitizeProtocol2TxBeforeKeyDown())
                    throw new InvalidOperationException("Protocol 2 pre-key TX-IQ sanitization failed");
                if (!EvaluateAdmission(TransmitIntent.TwoTone, MoxSource.UI, out error))
                    throw new TransmitSafetyRejectedException(error ?? "TX safety revalidation failed");
                if (external)
                {
                    pending = BeginExternalTwoToneKeyLocked(revision, preKeyDelayTicks, remoteLeaseId);
                }
                else
                {
                    _radio.SetMox(true);
                    _pipeline.CommitTxEgress(revision);
                    _pipeline.SetPsMox(true);
                    CommitActiveIntent(TransmitIntent.TwoTone, MoxSource.UI, revision, preKeyDelayTicks > 0);
                    RebasePreKeyDeadlineIfStillActive(tune: false, preKeyDelayTicks);
                    if (remoteLeaseId is not null) lock (_sync) _remoteTxLeaseId = remoteLeaseId;
                    _log.LogInformation(
                        "tx.twoTone on=true f1={F1} f2={F2} mag={Mag} revision={Revision}",
                        req.Freq1, req.Freq2, req.Mag, revision);
                    BroadcastMoxState(moxOn: true, tunOn: false);
                    error = null;
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "tx.twoTone.keyOn.rollback revision={Revision}", revision);
                _safety.RecordTrip();
                ConvergeToSafeIdle(faultLatched: true);
                error = ex.Message;
                return false;
            }
        }

        if (pending is null)
        {
            error = "The two-tone key request was not started.";
            return false;
        }
        // The Agent's answer is awaited with the transition lock released, so an
        // unkey, trip or disconnect is never held behind a radio round trip.
        var outcome = AwaitExternalTwoToneAnswer(pending.Enable);
        return CompleteExternalTwoToneKey(pending, outcome, out error);
    }

    // Caller holds _transitionSync, after admission, the generator, DSP MOX,
    // sanitization and the second admission. Ownership is marked before the
    // request: a lost or late answer may mean the Agent keyed, so every later
    // rollback, unkey, trip or disconnect queues the explicit release.
    private ExternalTwoToneKey BeginExternalTwoToneKeyLocked(long revision, long preKeyDelayTicks,
        string? remoteLeaseId)
    {
        _externalTwoToneKeyed = true;
        var enable = _pipeline.BeginExternalFeedbackTwoTone(true, out var externalError, out long armId);
        _externalTwoToneArmId = armId;
        if (enable is null)
            throw new InvalidOperationException(externalError ?? "The external radio could not be asked to key two-tone.");
        var pending = new ExternalTwoToneKey(revision, preKeyDelayTicks, enable, remoteLeaseId);
        _externalTwoTone = pending;
        lock (_sync)
        {
            _externalTwoTonePending = true;
            // Lets the session's own disconnect converge this pending key.
            if (remoteLeaseId is not null) _remoteTxLeaseId = remoteLeaseId;
        }
        _log.LogInformation("tx.twoTone.external.requested revision={Revision}", revision);
        return pending;
    }

    private ExternalTwoToneOutcome AwaitExternalTwoToneAnswer(Task<ExternalTwoToneOutcome> answer)
    {
        try { return answer.GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "tx.twoTone.external.answer.failed");
            return ExternalTwoToneOutcome.TimedOut;
        }
    }

    // Commits only a confirmed accept that is still the current request and
    // still admissible; never on a timeout or an unknown answer.
    private bool CompleteExternalTwoToneKey(ExternalTwoToneKey pending, ExternalTwoToneOutcome outcome,
        out string? error)
    {
        lock (_transitionSync)
        {
            if (!ReferenceEquals(_externalTwoTone, pending))
            {
                // An unkey, trip or disconnect converged while the Agent answered;
                // it already queued the explicit release behind this request.
                _log.LogInformation("tx.twoTone.external.superseded revision={Revision} outcome={Outcome}",
                    pending.Revision, outcome);
                error = "Two-tone was released before the external radio confirmed the key.";
                return false;
            }
            _externalTwoTone = null;
            lock (_sync) _externalTwoTonePending = false;
            error = outcome switch
            {
                ExternalTwoToneOutcome.Accepted => null,
                ExternalTwoToneOutcome.Refused => "The external radio refused two-tone transmit.",
                ExternalTwoToneOutcome.Ended => "External PureSignal ended before two-tone was confirmed.",
                _ => "The external radio did not confirm two-tone transmit in time.",
            };
            if (error is null && pending.RemoteLeaseId is { } lease)
                ValidateRemoteLease(lease, out error);
            if (error is null && !EvaluateAdmission(TransmitIntent.TwoTone, MoxSource.UI, out error))
                error ??= "TX safety revalidation failed";
            if (error is not null)
            {
                // A refusal is rolled back the same way: a lost answer is
                // indistinguishable from one that keyed, so the release is queued.
                _log.LogWarning("tx.twoTone.keyOn.rollback revision={Revision} outcome={Outcome}",
                    pending.Revision, outcome);
                _safety.RecordTrip();
                ConvergeToSafeIdle(faultLatched: true);
                return false;
            }
            _pipeline.CommitTxEgress(pending.Revision);
            _externalTwoToneIntentArmId = _externalTwoToneArmId;
            _pipeline.SetPsMox(true);
            CommitActiveIntent(TransmitIntent.TwoTone, MoxSource.UI, pending.Revision, pending.PreKeyDelayTicks > 0);
            RebasePreKeyDeadlineIfStillActive(tune: false, pending.PreKeyDelayTicks);
            _log.LogInformation("tx.twoTone on=true external=true revision={Revision}", pending.Revision);
            BroadcastMoxState(moxOn: true, tunOn: false);
            return true;
        }
    }

    // Caller holds _transitionSync. Queues the explicit release behind any key
    // request already sent and confirms it when the Agent answers; it never
    // waits for the radio. Returns an error only when it could not be queued:
    // the port then ended the arm instead, so the Agent drops its guarded key
    // and that arm's end clears the ownership. Unconfirmed delivery is a trip.
    private string? RequestExternalTwoToneReleaseLocked()
    {
        var release = _pipeline.BeginExternalFeedbackTwoTone(false, out var error, out _);
        if (release is null)
        {
            _safety.RecordTrip();
            _log.LogError("tx.twoTone.external.release.undeliverable arm={Arm} error={Error}",
                _externalTwoToneArmId, error);
            return error ?? "The external two-tone release could not be sent.";
        }
        _externalTwoToneRelease = release;
        _ = release.ContinueWith(OnExternalTwoToneReleaseAnswered, CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
        return null;
    }

    private void OnExternalTwoToneReleaseAnswered(Task<ExternalTwoToneOutcome> release)
    {
        var outcome = release.IsCompletedSuccessfully ? release.Result : ExternalTwoToneOutcome.TimedOut;
        lock (_transitionSync)
        {
            if (!ReferenceEquals(_externalTwoToneRelease, release)) return;
            _externalTwoToneRelease = null;
            // Confirmed off, or the arm ended and the Agent dropped its own key.
            if (outcome is ExternalTwoToneOutcome.Accepted or ExternalTwoToneOutcome.Ended)
            {
                _externalTwoToneKeyed = false;
                return;
            }
            // Unconfirmed: the Agent may still hold the key. It stays owned until
            // the next two-tone press retries the release or the arm ends, and
            // the trip is recorded.
            _safety.RecordTrip();
        }
        _log.LogError("tx.twoTone.external.release.unconfirmed outcome={Outcome}", outcome);
    }

    // The external arm a two-tone key was requested on has ended, for any
    // reason (operator disarm, fail-close, engine replacement, a lost or
    // undeliverable control channel). The Agent drops its guarded key with the
    // feedback source, so the key is no longer owned, and a two-tone intent
    // still held for that arm (keyed or awaiting its answer) converges to safe
    // idle. That holds even when a release answered Ended has already cleared
    // the key flag first: the arm ID, not the flag, decides ownership. Another
    // arm's end, MOX, TUNE and a non-external two-tone are never touched, and a
    // second notification for the same arm does nothing. The operator's own
    // disarm is not a protection trip; any other end of the arm is. Raised on a
    // pool thread outside the port's locks; nothing here waits for the radio,
    // and it never keys anything.
    internal void OnExternalFeedbackArmEnded(long armId, string reason)
    {
        lock (_transitionSync)
        {
            if (_externalTwoToneArmId != armId) return;
            bool owned = _externalTwoToneKeyed || _externalTwoTone is not null ||
                _externalTwoToneIntentArmId == armId;
            if (!owned) return;
            _externalTwoToneKeyed = false;
            _externalTwoToneRelease = null;
            TransmitIntent? active;
            lock (_sync) active = ActiveOrPendingIntentLocked();
            bool intentional = reason == ExternalFeedbackPort.OperatorDisarmReason;
            _log.LogWarning("tx.twoTone.external.armEnded arm={Arm} reason={Reason} active={Active}",
                armId, reason, active);
            if (active != TransmitIntent.TwoTone)
            {
                _externalTwoToneIntentArmId = 0;
                return;
            }
            if (!intentional) _safety.RecordTrip();
            ConvergeToSafeIdle(faultLatched: !intentional,
                reason: intentional ? "external-operator-disarm" : "external-arm-ended");
            BroadcastMoxState(moxOn: false, tunOn: false);
        }
    }

    public bool TrySetTun(bool on, out string? error)
        => TrySetTun(on, MoxSource.UI, out error);

    public bool TrySetTun(bool on, MoxSource source, out string? error)
        => TrySetTunCore(on, source, paCalibrationLeaseOwner: false, out error);

    internal bool TrySetPaCalibrationTun(bool on, out string? error)
        => TrySetTunCore(on, MoxSource.Analyzer, paCalibrationLeaseOwner: true, out error);

    private bool TrySetTunCore(
        bool on,
        MoxSource source,
        bool paCalibrationLeaseOwner,
        out string? error)
    {
        if (on) TransmitRequested?.Invoke(source);
        lock (_transitionSync)
        {
            TransmitIntent? active;
            MoxSource? owner;
            lock (_sync) { active = ActiveOrPendingIntentLocked(); owner = _tunOwner; }
            if (!on)
            {
                if (active is not null && active != TransmitIntent.Tun)
                {
                    error = $"TX held by {active}; unkey it before changing TUN";
                    return false;
                }
                if (active == TransmitIntent.Tun
                    && source != MoxSource.UI
                    && owner is not null
                    && owner != source)
                {
                    error = $"TUN held by {owner}; only UI can override";
                    return false;
                }
                ConvergeToSafeIdle(
                    faultLatched: false,
                    stopTxMonitor: active is not null);
                _log.LogInformation("tx.tun on=false");
                BroadcastMoxState(moxOn: false, tunOn: false);
                error = null;
                return true;
            }

            if (!EvaluateAdmission(
                    TransmitIntent.Tun,
                    source,
                    out error,
                    paCalibrationLeaseOwner)) return false;
            if (active == TransmitIntent.Tun) { error = null; return true; }

            int preKeyMs = SourceArmsPreKey(source) ? _radio.EffectiveTxMoxPreKeyDelayMs : 0;
            long preKeyDelayTicks = preKeyMs > 0 ? DelayMsToStopwatchTicks(preKeyMs) : 0;
            long revision = NextTransitionRevision();
            _safety.AdmitExplicitRequest();
            _radio.SetHardwareCwSafetyBlocked(true);
            lock (_sync) _pendingTunOwner = source;
            try
            {
                PrepareTxMonitorForTransmitStart(clearTransmitIntent: true);
                _pipeline.RevokeTxEgress();
                _radio.SetTxSafetyAuthority(true);
                _radio.SetTwoToneRuntimeEnabled(false);
                _pipeline.SetTxTune(true);
                // Decision 11: apply generator and drive/PA/OC before DSP and
                // the rising wire edge so no voice-IQ or normal-drive window exists.
                // P2 SetTune itself emits a keyed high-priority packet, so align
                // the NCO before publishing the TUN latch. RadioService.SetMox
                // repeats this as an idempotent guard at the universal edge.
                _radio.BeginTxFrequencyTransition();
                _radio.AlignLoForTx();
                if (!_pipeline.SanitizeProtocol2TxBeforeKeyDown())
                    throw new InvalidOperationException("Protocol 2 pre-key TX-IQ sanitization failed");
                _radio.NotifyTunActive(true);
                _pipeline.SetMox(true);
                if (!EvaluateAdmission(
                        TransmitIntent.Tun,
                        source,
                        out error,
                        paCalibrationLeaseOwner))
                    throw new TransmitSafetyRejectedException(error ?? "TX safety revalidation failed");
                _radio.SetMox(true);
                _pipeline.CommitTxEgress(revision);
                CommitActiveIntent(TransmitIntent.Tun, source, revision, preKeyDelayTicks > 0);
                RebasePreKeyDeadlineIfStillActive(tune: true, preKeyDelayTicks);
                _log.LogInformation("tx.tun on=true revision={Revision}", revision);
                BroadcastMoxState(moxOn: false, tunOn: true);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "tx.tun.keyOn.rollback revision={Revision}", revision);
                _safety.RecordTrip();
                ConvergeToSafeIdle(faultLatched: true);
                error = ex.Message;
                return false;
            }
            finally
            {
                lock (_sync) _pendingTunOwner = null;
            }
        }
    }

    /// <summary>
    /// Trip both MOX and TUN for a protection alert (SWR, timeout, etc.).
    /// Emits an <see cref="AlertFrame"/> over WS so the UI can inform the operator.
    /// Operator must manually re-key. PRD FR-6.
    /// </summary>
    public void TryTripForAlert(AlertKind kind, string reason)
    {
        RequestReleaseTailAbort();
        lock (_transitionSync)
        {
            ClearReleaseTailAbort();
            long epoch = _safety.RecordTrip();
            ConvergeToSafeIdle(faultLatched: true);
            _log.LogWarning(
                "tx.trip kind={Kind} reason={Reason} faultEpoch={FaultEpoch}",
                kind,
                reason,
                epoch);
            // Decision 7: trip output is level-triggered and operator-visible
            // even when stale latches claimed TX was already idle.
            _hub.Broadcast(new AlertFrame(kind, reason));
            BroadcastMoxState(moxOn: false, tunOn: false);
        }
    }
}

/// <summary>Voice-tail hold that preceded a release: when it started and
/// ended, and the configured tail. Default means no tail ran.</summary>
internal readonly record struct TxReleaseTail(
    long? StartTicks,
    long? EndTicks,
    int? ConfiguredMs);

internal readonly record struct TxMonitorPreviewState(
    StateDto RadioState,
    bool MeterOnly,
    bool MonitorOnTransmit)
{
    public bool Enabled => RadioState.TxMonitorEnabled;
}
