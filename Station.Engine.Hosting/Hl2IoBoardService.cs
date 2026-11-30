// SPDX-License-Identifier: GPL-2.0-or-later
using System.Threading.Channels;
using Zeus.Contracts;
using Zeus.Protocol1;

namespace Zeus.Server;

public static class Hl2IoBoardServiceCollectionExtensions
{
    public static IServiceCollection AddHl2IoBoard(this IServiceCollection services)
    {
        services.AddSingleton<Hl2IoBoardSettingsStore>();
        services.AddSingleton<Hl2IoBoardService>();
        services.AddHostedService(sp => sp.GetRequiredService<Hl2IoBoardService>());
        return services;
    }
}

public sealed record Hl2IoBoardView(Hl2IoBoardStatus Status, IReadOnlyList<Hl2IoBoardBand> Bands, string Tuning, string? TunerError = null);

/// <summary>Connection-scoped IO Board polling and explicitly requested operator commands.</summary>
public sealed class Hl2IoBoardService : BackgroundService
{
    private const int RecoveryBackoffMinMs = 250;
    private const int RecoveryBackoffMaxMs = 4000;
    // Retries for a connection that has never detected a board are bounded: an
    // HL2 without one that keeps timing out stops after this many attempts.
    private const int UndetectedRecoveryAttempts = 5;
    private const string UnavailableReason = "HL2 IO Board is unavailable; reconnect before transmitting";

    private sealed record Command(string Action, byte Outputs, Protocol1Client Client, CancellationToken Token)
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly RadioService _radio;
    private readonly TxService _tx;
    private readonly Hl2IoBoardSettingsStore _settings;
    private readonly ILogger<Hl2IoBoardService> _log;
    private readonly Channel<Command> _commands = Channel.CreateBounded<Command>(8);
    private volatile Hl2IoBoardStatus _status = new();
    private volatile Hl2IoBoardTuner? _tuner;
    private long _foreignIntent;
    private long _tuneIntentEpoch;
    private string? _inhibit;
    // Set when a loss inhibited transmit without alerting; any SetInhibit call
    // ends it. Written only by the service loop.
    private volatile bool _alertPending;
    // A key request, or the radio's own key, arrived while the alert was pending.
    // A request is refused by the inhibit and the radio's key cannot be, so either
    // way the operator is owed the alert even if recovery then succeeds (issue #3841).
    private volatile bool _keyRequestedWhilePending;
    private int _deferLogged;
    private int _lastLoggedInputs = -1;
    internal Func<Protocol1Client, IHl2I2cTransport> TransportFactory { get; set; } = client => client.Hl2I2c;
    internal Func<Protocol1Client, bool>? ConnectionCurrentOverrideForTests { get; set; }

    public Hl2IoBoardService(RadioService radio, TxService tx, Hl2IoBoardSettingsStore settings, ILogger<Hl2IoBoardService> log)
    {
        _radio = radio;
        _tx = tx;
        _settings = settings;
        _log = log;
    }

    public Hl2IoBoardView Get()
    {
        var tuner = _tuner;
        return new(_status, _settings.GetAll(), tuner?.State ?? "idle", tuner?.Error);
    }

    public async Task ExecuteCommandAsync(string action, byte outputs, CancellationToken ct)
    {
        if (action is not ("tune" or "cancel" or "bypass" or "outputs"))
            throw new ArgumentException("Unknown IO Board command.", nameof(action));
        if (_radio.ActiveClient is not Protocol1Client client || client.BoardKind != HpsdrBoardKind.HermesLite2)
            throw new InvalidOperationException("Connect a Hermes Lite 2 first.");
        if (!_status.Present)
            throw new InvalidOperationException("HL2 IO Board is not available.");
        var command = new Command(action, outputs, client, ct);
        if (!_commands.Writer.TryWrite(command)) throw new InvalidOperationException("IO Board is busy.");
        await command.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Protocol1Client? previous = null;
        Protocol1Client? keyWatched = null;
        IHl2I2cTransport? transport = null;
        Hl2IoBoardSession? session = null;
        bool recoveryPending = false;
        bool boardDetected = false;
        int recoveryFailures = 0;
        long nextRecoveryMs = 0;
        int polls = 0;
        _tx.TransmitRequested += OnTransmitRequested;
        _settings.Changed += OnSettingsChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = _radio.ActiveClient as Protocol1Client;
                if (client?.BoardKind != HpsdrBoardKind.HermesLite2 || _radio.Snapshot().Status != ConnectionStatus.Connected) client = null;
                if (!ReferenceEquals(keyWatched, client))
                {
                    if (keyWatched is not null) keyWatched.HardwarePttChanged -= OnHardwarePttChanged;
                    if (client is not null) client.HardwarePttChanged += OnHardwarePttChanged;
                    keyWatched = client;
                }
                bool clientChanged = !ReferenceEquals(previous, client);
                if (clientChanged)
                {
                    _tuner?.Disconnect();
                    _tuner?.Dispose();
                    _tuner = null;
                    SetInhibit(null);
                    _tx.Safety.ClearHl2IoBoard();
                    previous = client;
                    session = null;
                    transport = client is null ? null : TransportFactory(client);
                    recoveryPending = false;
                    boardDetected = false;
                    recoveryFailures = 0;
                    nextRecoveryMs = 0;
                    polls = 0;
                    _status = new(Supported: client is not null);
                }

                // The inhibit cannot stop the radio's own key, and a refused key request
                // must not fail silently, so either one raises a pending alert.
                if (_alertPending && client is not null && (_keyRequestedWhilePending || client.HardwarePtt) && IsCurrent(client))
                    SetInhibit(UnavailableReason);

                bool recoveringNow = recoveryPending && session is null && client is not null
                    && Environment.TickCount64 >= nextRecoveryMs;
                if (client is not null && transport is not null && (clientChanged || recoveringNow))
                {
                    var candidate = new Hl2IoBoardSession(transport);
                    try
                    {
                        if (recoveringNow)
                            await transport.RecoverAsync(stoppingToken).ConfigureAwait(false);
                        if (await candidate.DetectAsync(stoppingToken).ConfigureAwait(false))
                        {
                            if (!IsCurrent(client)) { previous = null; continue; }
                            session = candidate;
                            recoveryPending = false;
                            boardDetected = true;
                            recoveryFailures = 0;
                            polls = 0;
                            _tx.Safety.InvalidateHl2IoBoard();
                            _tuner = new Hl2IoBoardTuner(new TunerRadio(_tx, () => Interlocked.Read(ref _foreignIntent) == Interlocked.Read(ref _tuneIntentEpoch)), candidate.TunerCommandAsync);
                            _status = candidate.Status;
                            _log.LogInformation(recoveringNow
                                    ? "hl2.io.recovered hardware={Hardware} firmware={Major}.{Minor}"
                                    : "hl2.io.detect hardware={Hardware} firmware={Major}.{Minor}",
                                _status.HardwareVersion, _status.FirmwareMajor, _status.FirmwareMinor);
                        }
                        else
                        {
                            _status = _status with { Present = false, Error = "IO Board not detected" };
                            // A clean answer with no board is final for a client that never had one;
                            // only a board this connection already detected is worth waiting for.
                            if (recoveringNow && boardDetected)
                            {
                                recoveryFailures++;
                                nextRecoveryMs = Environment.TickCount64 + RecoveryBackoffMs(recoveryFailures);
                            }
                            else recoveryPending = false;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException)
                    {
                        if (!IsCurrent(client)) continue;
                        if (recoveringNow) recoveryFailures++;
                        else recoveryFailures = 0;
                        recoveryPending = boardDetected || recoveryFailures < UndetectedRecoveryAttempts;
                        _status = _status with
                        {
                            Present = false,
                            Error = recoveryPending ? ex.Message : "IO Board not detected; reconnect to retry",
                        };
                        nextRecoveryMs = Environment.TickCount64 + RecoveryBackoffMs(recoveryFailures);
                        _log.LogDebug(ex, recoveringNow ? "hl2.io.recovery unavailable" : "hl2.io.detect unavailable");
                    }
                    // A loss seen in receive alerts the operator only once the first
                    // recovery attempt has failed too (issue #3841).
                    if (_alertPending && recoveringNow && session is null && IsCurrent(client))
                        SetInhibit(UnavailableReason);
                }

                if (session is not null && client is not null)
                {
                    try
                    {
                        await session.PollAsync(stoppingToken).ConfigureAwait(false);
                        if (!IsCurrent(client)) continue;
                        NoteInputs(session.Status.Inputs, client.HardwarePtt);
                        if (session.Status.Fault != 0)
                        {
                            SetInhibit($"HL2 IO Board fault {session.Status.Fault}; transmit is inhibited");
                            if (_tuner is not null) await _tuner.CancelAsync(stoppingToken).ConfigureAwait(false);
                        }
                        else
                        {
                            if (!Transmitting)
                            {
                                var state = _radio.Snapshot();
                                long frequency = RadioFrequencyResolver.TxFrequencyHz(state);
                                var txBand = _settings.GetBand(BandUtils.FreqToBand(frequency) ?? "GEN");
                                var rxBand = _settings.GetBand(BandUtils.FreqToBand(state.VfoHz) ?? "GEN");
                                if (_tx.Safety.Hl2IoBoardNeedsSync(state)
                                    || session.NeedsSynchronization(frequency, RadioFrequencyResolver.TxMode(state), rxBand.RxAntenna, txBand.TxAntenna))
                                    await MutateAccessoryAsync(client, session,
                                        () =>
                                        {
                                            // Capture settings after the mutation revision is established;
                                            // a later save invalidates that revision before admission.
                                            var current = _radio.Snapshot();
                                            long txFrequency = RadioFrequencyResolver.TxFrequencyHz(current);
                                            var transmit = _settings.GetBand(BandUtils.FreqToBand(txFrequency) ?? "GEN");
                                            var receive = _settings.GetBand(BandUtils.FreqToBand(current.VfoHz) ?? "GEN");
                                            return session.SynchronizeAsync(txFrequency, RadioFrequencyResolver.TxMode(current), receive.RxAntenna, transmit.TxAntenna, stoppingToken);
                                        }).ConfigureAwait(false);
                            }
                            if (!IsCurrent(client)) continue;
                            if (!_tx.Safety.Hl2IoBoardNeedsSync(_radio.Snapshot()))
                                SetInhibit(_alertPending && _keyRequestedWhilePending ? UnavailableReason : null);
                            if (_tuner is not null)
                            {
                                if (Interlocked.Read(ref _foreignIntent) != Interlocked.Read(ref _tuneIntentEpoch))
                                    await _tuner.CancelAsync(stoppingToken).ConfigureAwait(false);
                                await _tuner.AdvanceAsync(session.Status.Tuner, stoppingToken).ConfigureAwait(false);
                            }
                        }
                        if (++polls % 10 == 0) await session.ReadOutputsAsync(stoppingToken).ConfigureAwait(false);
                        if (!IsCurrent(client)) continue;
                        _status = session.Status;
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or ArgumentException)
                    {
                        if (!IsCurrent(client)) continue;
                        recoveryPending = ex is IOException or TimeoutException;
                        // Transmit is refused at once either way. A single lost I2C answer
                        // is routine on a busy link and recovers on its own (issue #3841),
                        // so in receive the alert waits for the first recovery attempt.
                        // It is raised now on air, during a tuner cycle, when no recovery
                        // will run, or when the previous loss has not been cleared yet.
                        if (recoveryPending && !_alertPending && _tuner?.IsActive != true && TryDeferUnavailableAlert(client))
                        {
                            _keyRequestedWhilePending = false;
                            _alertPending = true;
                        }
                        else
                            SetInhibit(UnavailableReason);
                        _tuner?.Disconnect();
                        _tuner?.Dispose();
                        _tuner = null;
                        _status = session.Status with { Present = false, Error = ex.Message };
                        session = null;
                        recoveryFailures = 0;
                        nextRecoveryMs = Environment.TickCount64 + RecoveryBackoffMs(recoveryFailures);
                        _log.LogWarning(ex, "hl2.io.connection lost");
                    }
                }

                while (_commands.Reader.TryRead(out var command))
                {
                    try
                    {
                        command.Token.ThrowIfCancellationRequested();
                        if (session is null || !ReferenceEquals(client, command.Client) || !ReferenceEquals(_radio.ActiveClient, client))
                            throw new InvalidOperationException("IO Board connection changed.");
                        if (command.Action == "cancel")
                        {
                            if (_tuner is not null) await _tuner.CancelAsync(stoppingToken).ConfigureAwait(false);
                        }
                        else
                        {
                            if (Transmitting || session.Status.Fault != 0 || _tuner?.IsActive == true)
                                throw new InvalidOperationException("Unkey and clear any IO Board fault or tuner cycle first.");
                            if (command.Action == "outputs")
                            {
                                if (!await MutateAccessoryAsync(client!, session, () => session.SetOutputsAsync(command.Outputs, stoppingToken)).ConfigureAwait(false))
                                    throw new InvalidOperationException("Unkey before changing IO Board outputs.");
                            }
                            else
                            {
                                if (command.Action == "tune" && _tuner is not null)
                                {
                                    Interlocked.Exchange(ref _tuneIntentEpoch, Interlocked.Read(ref _foreignIntent));
                                    await _tuner.StartAsync(stoppingToken).ConfigureAwait(false);
                                }
                                else if (!await MutateAccessoryAsync(client!, session,
                                    () => session.TunerCommandAsync(2, stoppingToken)).ConfigureAwait(false))
                                    throw new InvalidOperationException("Unkey before bypassing the IO Board tuner.");
                            }
                        }
                        _status = session.Status;
                        command.Completion.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        command.Completion.TrySetException(ex);
                    }
                }
                await Task.Delay(100, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            _tx.TransmitRequested -= OnTransmitRequested;
            _settings.Changed -= OnSettingsChanged;
            if (keyWatched is not null) keyWatched.HardwarePttChanged -= OnHardwarePttChanged;
            _tuner?.Disconnect();
            _tuner?.Dispose();
            _commands.Writer.TryComplete();
            while (_commands.Reader.TryRead(out var command))
                command.Completion.TrySetException(new IOException("IO Board service stopped."));
        }
    }

    private bool Transmitting => _tx.IsMoxOn || _tx.IsTunOn || _tx.IsTwoToneOn;

    private static int RecoveryBackoffMs(int failures)
    {
        int shift = Math.Min(Math.Max(failures, 0), 4);
        return Math.Min(RecoveryBackoffMinMs << shift, RecoveryBackoffMaxMs);
    }

    private void SetInhibit(string? reason)
    {
        _tx.Safety.SetHl2IoBoardInhibit(reason);
        if (reason is not null && reason != _inhibit)
            _tx.TryTripForAlert(AlertKind.ExternalHardwareFault, reason);
        _inhibit = reason;
        _alertPending = false;
        _keyRequestedWhilePending = false;
    }

    // Inhibits transmit without alerting, only while every Zeus transmit intent
    // is idle and the radio reports no PTT of its own. The check and the inhibit
    // share the transition lock, so a key-on already past admission is refused
    // here and still gets the alert's trip to safe idle.
    private bool TryDeferUnavailableAlert(Protocol1Client client)
    {
        bool deferred = false;
        _tx.TryRunWithTransmitIdle(() =>
        {
            if (client.HardwarePtt) return;
            _tx.Safety.SetHl2IoBoardInhibit(UnavailableReason);
            deferred = true;
        }, out _);
        return deferred;
    }

    private bool IsCurrent(Protocol1Client client) => ConnectionCurrentOverrideForTests?.Invoke(client)
        ?? (ReferenceEquals(_radio.ActiveClient, client) && _radio.Snapshot().Status == ConnectionStatus.Connected
            && client.BoardKind == HpsdrBoardKind.HermesLite2);

    private void OnSettingsChanged()
    {
        if (_status.Present && _radio.ConnectedBoardKind == HpsdrBoardKind.HermesLite2)
        {
            _tx.Safety.InvalidateHl2IoBoard();
        }
    }

    // Accessory writes reach relays: SynchronizeAsync programs the antenna
    // ports (register 31) and the RF frequency (registers 0-4) that drive the
    // amplifier's band outputs, and SetOutputsAsync drives the output pins.
    // None of them may be issued while RF is on the line, so they are deferred
    // whenever the radio reports it is keyed.
    //
    // That "is it keyed?" question is answered from the WIRE, not from the IO
    // Board's own EXTTR sense. The board senses a line the radio itself drives
    // (HL2 gateware: `assign pa_exttr = int_tx_on`), and that line is open
    // collector: the vendor specifies an external pull-up, so with no amplifier
    // attached it can read low while the radio sits in receive. Trusting the
    // sensed bit alone made a floating input indistinguishable from a live
    // transmit, and because the required-sync latch can only be cleared by a
    // successful synchronization, it stayed set forever and denied every key
    // request (issue #2256). C0[0] of every received packet reports the same
    // fact, fresher and without a pull-up to lose, so it is the authority here.
    // Deliberately not an AND with the sensed bit: a bit stuck HIGH would then
    // defeat the guard during a real transmit.
    private async Task<bool> MutateAccessoryAsync(Protocol1Client client, Hl2IoBoardSession session, Func<Task> mutation)
    {
        long? revision = null;
        bool keyed = false;
        if (!_tx.TryRunWithTransmitIdle(() =>
        {
            if (!IsCurrent(client)) return;
            if (client.HardwarePtt) { keyed = true; return; }
            revision = _tx.Safety.InvalidateHl2IoBoard();
        }, out _) || revision is null)
        {
            NoteAccessoryDeferred(keyed, session.Status.Inputs);
            return false;
        }
        Volatile.Write(ref _deferLogged, 0);
        await mutation().ConfigureAwait(false);
        if (!IsCurrent(client)) return false;
        if (session.Status.FrequencyHz is { } frequency && session.SynchronizedMode is { } mode)
            _tx.Safety.SynchronizeHl2IoBoard(revision.Value, frequency, mode);
        return true;
    }

    /// <summary>
    /// Report the board's input byte whenever it changes, alongside the radio's
    /// own keyed state from the wire. Diagnosing issue #2256 was guesswork
    /// precisely because no operator log ever carried this byte; a change-gated
    /// line keeps it cheap while a band change rewrites the Pico constantly.
    /// </summary>
    private void NoteInputs(byte inputs, bool keyed)
    {
        if (Interlocked.Exchange(ref _lastLoggedInputs, inputs) == inputs) return;
        _log.LogInformation("hl2.io.inputs 0x{Inputs:X2} extTrSense={Sense} radioKeyed={Keyed}",
            inputs, (inputs & 1) != 0 ? "high" : "low", keyed);
    }

    /// <summary>
    /// Record a refused accessory write once per keyed episode. A silent refusal
    /// is what let the required-sync latch look like a mystery instead of a
    /// keyed radio, so a stuck rear KEY/PTT input has to be nameable from a log.
    /// </summary>
    private void NoteAccessoryDeferred(bool keyed, byte inputs)
    {
        if (!keyed || Interlocked.Exchange(ref _deferLogged, 1) == 1) return;
        _log.LogWarning(
            "hl2.io.accessory deferred: radio reports PTT asserted (inputs=0x{Inputs:X2}); "
            + "if transmit stays blocked, check the rear KEY/PTT input", inputs);
    }

    // Edge, not level: a key-down shorter than one loop pass or one recovery
    // attempt would never be seen by the loop's own check.
    private void OnHardwarePttChanged(bool keyed)
    {
        if (keyed && _alertPending) _keyRequestedWhilePending = true;
    }

    private void OnTransmitRequested(MoxSource source)
    {
        if (source == MoxSource.Hl2IoBoard) return;
        Interlocked.Increment(ref _foreignIntent);
        if (_alertPending) _keyRequestedWhilePending = true;
    }

    private sealed class TunerRadio(TxService tx, Func<bool> intentUnchanged) : IHl2IoBoardTunerRadio
    {
        public bool IsTransmitting => tx.IsMoxOn || tx.IsTunOn || tx.IsTwoToneOn;
        public bool IsOwner => tx.TunOwner == MoxSource.Hl2IoBoard;
        public bool TryStart(out string? error)
        {
            bool started = false;
            string? refusal = "Transmit intent changed during IO Board tuning.";
            bool admitted = tx.TryRunWithTransmitIdle(() =>
            {
                if (!intentUnchanged()) return;
                started = tx.TrySetTun(true, MoxSource.Hl2IoBoard, out refusal) && IsOwner;
                if (started && !intentUnchanged())
                {
                    StopOwned();
                    started = false;
                    refusal = "Transmit intent changed during IO Board tuning.";
                }
            }, out error);
            error ??= refusal;
            return admitted && started;
        }
        public void StopOwned()
        {
            if (IsOwner) tx.TrySetTun(false, MoxSource.Hl2IoBoard, out _);
        }
    }
}
