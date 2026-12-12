// SPDX-License-Identifier: GPL-2.0-or-later
//
// Zeus — OpenHPSDR Protocol-1 / Protocol-2 client.
// Copyright (C) 2025-2026 Douglas J. Cerrato (KB2UKA),
//                         Christian Suarez (N9WAR), and contributors.
//
// See ATTRIBUTIONS.md at the repository root for the full provenance
// statement and per-component attribution.

using LiteDB;
using Zeus.Contracts;

namespace Zeus.Server;

// Persists the subset of RadioService state that no dedicated store covers:
// active mode/VFO, RX/TX filter bounds, master volume, TX mic gain, TX
// Leveler max gain, display zoom, auto-ATT/AGC toggles, PRE, user-baseline
// attenuator, RX diversity, manual notches, the per-mode-family filter memory
// slots, and the PureSignal panel's "Monitor PA output" display-source preference.
//
// Not persisted here — handled elsewhere or intentionally ephemeral:
//   AgcTopDb, Nr, Cfc       → DspSettingsStore
//   PA/OC settings          → PaSettingsStore
//   PS tunables             → PsSettingsStore
//   Filter presets          → FilterPresetStore
//   Per-band VFO/mode       → BandMemoryStore
//   PsEnabled               → never persisted (PsSettingsStore.ArmIntent owns
//                             the operator's arm decision)
//   TxMonitorEnabled        → ephemeral (operator re-arms each session)
//   AttOffsetDb, AgcOffsetDb → control-loop accumulators, always reset
//   AdcOverloadWarning      → derived / transient
//   PsCorrecting, PsCalState → PS feedback state
//   Status, Endpoint        → connection state
//   SampleRate              → per-board sub-collection in this store
//
// Single-row global snapshot (collection "radio_state") plus a keyed
// sub-collection ("board_sample_rates") for per-board sample-rate memory.
// Both share station-engine.db with the other engine preference stores.
public sealed class RadioStateStore : IDisposable
{
    private readonly Zeus.Data.SharedLiteDatabase.Lease _dbLease;
    private readonly LiteDatabase _db;
    private readonly ILiteCollection<RadioStateEntry> _state;
    private readonly ILiteCollection<BoardSampleRateEntry> _boardRates;
    private readonly ILogger<RadioStateStore> _log;
    private readonly object _sync = new();

    public RadioStateStore(ILogger<RadioStateStore> log, string? dbPathOverride = null)
    {
        _log = log;
        var dbPath = dbPathOverride ?? PrefsDbPath.EngineGet();
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        _dbLease = Zeus.Data.SharedLiteDatabase.Acquire(dbPath);
        _db = _dbLease.Database;
        _state = _db.GetCollection<RadioStateEntry>("radio_state");
        _boardRates = _db.GetCollection<BoardSampleRateEntry>("board_sample_rates");
        _boardRates.EnsureIndex(x => x.BoardKey, unique: true);

        _log.LogInformation("RadioStateStore initialized at {Path}", dbPath);
    }

    // Returns null on first run (no snapshot written yet).
    public RadioStateEntry? Get()
    {
        lock (_sync)
            return _state.FindAll().FirstOrDefault();
    }

    // Upsert the full snapshot. RadioService calls this from the debounce flush timer.
    public void Save(RadioStateEntry entry)
    {
        lock (_sync)
        {
            var existing = _state.FindAll().FirstOrDefault();
            if (existing is null)
            {
                _state.Insert(entry);
            }
            else
            {
                entry.Id = existing.Id;
                _state.Update(entry);
            }
        }
    }

    // Per-board sample-rate memory. Key is "{boardByte}" for non-OrionMkII
    // boards; "{boardByte}-{variantByte}" for the 0x0A alias family so that
    // an operator who switches from a G2 to an ANAN-8000DLE doesn't restore
    // the G2's 192 kHz rate on a board that may prefer 96 kHz (or vice versa).
    public int? GetBoardSampleRate(HpsdrBoardKind board, OrionMkIIVariant variant = OrionMkIIVariant.G2)
    {
        var key = BoardKey(board, variant);
        lock (_sync)
        {
            var e = _boardRates.FindOne(x => x.BoardKey == key);
            return e?.SampleRateHz;
        }
    }

    public void SetBoardSampleRate(HpsdrBoardKind board, int hz, OrionMkIIVariant variant = OrionMkIIVariant.G2)
    {
        var key = BoardKey(board, variant);
        lock (_sync)
        {
            var existing = _boardRates.FindOne(x => x.BoardKey == key);
            if (existing is null)
            {
                _boardRates.Insert(new BoardSampleRateEntry
                {
                    BoardKey = key,
                    SampleRateHz = hz,
                    UpdatedUtc = DateTime.UtcNow,
                });
            }
            else
            {
                existing.SampleRateHz = hz;
                existing.UpdatedUtc = DateTime.UtcNow;
                _boardRates.Update(existing);
            }
        }
    }

    public void Dispose() => _dbLease.Dispose();

    private static string BoardKey(HpsdrBoardKind board, OrionMkIIVariant variant) =>
        board == HpsdrBoardKind.OrionMkII
            ? $"{(byte)board}-{(byte)variant}"
            : $"{(byte)board}";
}

// LiteDB persistence model for the global RadioService snapshot.
// Field defaults match the RadioService hardcoded defaults so that a row
// written by an older build (missing new fields) deserialises with
// sensible values.
public sealed class RadioStateEntry
{
    public int Id { get; set; }
    // Active radio state
    public long VfoHz { get; set; } = 14_200_000;
    public RxMode Mode { get; set; } = RxMode.USB;
    public int FilterLowHz { get; set; } = 100;
    public int FilterHighHz { get; set; } = 2850;
    public int TxFilterLowHz { get; set; } = 150;
    public int TxFilterHighHz { get; set; } = 2850;
    public string? FilterPresetName { get; set; } = "VAR1";
    public bool AutoAttEnabled { get; set; } = true;
    public int AdcProtectionAttackMs { get; set; } = 100;
    public int AdcProtectionReleaseMs { get; set; } = 100;
    public int AdcProtectionAttackStepDb { get; set; } = 1;
    public int AdcProtectionReleaseStepDb { get; set; } = 1;
    public int AdcProtectionMaxOffsetDb { get; set; } = 31;
    public int AdcProtectionWarningThreshold { get; set; } = 3;
    public int AdcProtectionMagnitudeSoftLimit { get; set; }
    public int AdcProtectionReleaseHoldMs { get; set; } = 2000;
    public int AttenDb { get; set; }
    public int? Adc0AttenBaselineDb { get; set; }
    public int? Adc1AttenBaselineDb { get; set; }
    public bool AutoAgcEnabled { get; set; }
    // Null Enabled marks snapshots created before diversity settings were saved.
    public bool? DiversityEnabled { get; set; }
    public double? DiversityGain { get; set; }
    public double? DiversityPhaseDeg { get; set; }
    public int? DiversitySourceRx { get; set; }
    public int? DiversityReferenceRx { get; set; }
    public DiversityOutput? DiversityOutput { get; set; }
    public bool RxLevelerEnabled { get; set; }
    public RxLevelerMode RxLevelerMode { get; set; } = RxLevelerMode.Auto;
    public double RxLevelerTargetRmsDb { get; set; } = RxLevelerConfig.DefaultTargetRmsDb;
    public double RxLevelerMaxBoostDb { get; set; } = RxLevelerConfig.DefaultMaxBoostDb;
    public int RxLevelerAttackMs { get; set; } = RxLevelerConfig.DefaultAttackMs;
    public int RxLevelerReleaseMs { get; set; } = RxLevelerConfig.DefaultReleaseMs;
    public int RxLevelerHangMs { get; set; } = RxLevelerConfig.DefaultHangMs;
    // RX preamp toggle (PRE). Not part of older rows; default false matches
    // RadioService's historical startup state.
    public bool PreampOn { get; set; }
    public double RxAfGainDb { get; set; }
    // Nullable on purpose: null means the row was written before the
    // master/RX1 AF split existed, which is also the only way to know whether
    // the operator's last session composed the master into RX2's level. A
    // split-era row always carries a value, even 0.
    public double? Rx1AfGainDb { get; set; }
    // True once the pre-split single AF slider has been folded out of the
    // station-wide master and into RX1's own trim. Rows written before the
    // master/RX1 split -- and rows written by the builds that shipped the split
    // with no UI control bound to the master -- default to false and are folded
    // once on hydration.
    public bool AfMasterSplitMigrated { get; set; }
    // TX mic gain in dB, range [-40, +10]. Default 0 ≡ unity panel-gain (mirrors
    // WdspDspEngine TXA fresh-open). The endpoint accepted this value but didn't
    // save it; lived only in frontend localStorage and reverted on every restart
    // when the desktop webview's storage was wiped.
    public int MicGainDb { get; set; }
    // TX Leveler max-gain ceiling in dB, range [0, 20]. Default 8.0 matches
    // WdspDspEngine.DefaultLevelerMaxGainDb so legacy rows missing the field
    // hydrate with the same ceiling the engine has always opened with. Like
    // MicGainDb, this used to live only in localStorage and reverted on
    // restart.
    public double LevelerMaxGainDb { get; set; } = 8.0;
    public int ZoomLevel { get; set; } = 1;
    // Workspace UI zoom (whole-percent cell-pitch scale; see
    // StateDto.WorkspaceZoomPct). Default 100 = authored size; legacy rows
    // missing the field hydrate to that. Persisted so the operator's panel
    // scale survives a restart, same as the other UI-facing snapshot fields.
    public int WorkspaceZoomPct { get; set; } = 100;
    // Drive slider % (0..100). Default 0 mirrors RadioService._drivePct seed.
    public int DrivePct { get; set; }
    // Station-wide DRV/TUN ceiling. Missing on legacy rows -> unrestricted 100.
    public int DriveMaxPct { get; set; } = 100;
    // TUN drive slider % (0..100). Default 10 mirrors RadioService._tunePct seed —
    // a 0 default would make pressing TUN appear to do nothing.
    public int TunePct { get; set; } = 10;
    // TX pre-key (MOX) delay ms (0..500). Default 0 = no delay. Issue #630.
    public int TxMoxPreKeyDelayMs { get; set; }
    // TX tail (MOX hang) delay ms (0..5000). Default 0 = no delay. Issue #1294.
    public int TxMoxTailDelayMs { get; set; }
    // Post-TX RX resume mute delay ms (0..5000). Default preserves the legacy
    // fixed post-TX mute window that hid receiver splash on key-up.
    public int TxPostTxRxMuteDelayMs { get; set; } = 200;
    // Old-school end-of-over roger beep. Default false preserves existing
    // transmit behaviour for legacy rows.
    public bool RogerBeepEnabled { get; set; }
    // TX timeout seconds. 0 = disabled (no guard); otherwise 30..600. Default
    // 120 = the historical FR-6 limit, so legacy rows missing this field
    // hydrate with the same guard that has always been in force. Issue #1270.
    public int TxTimeoutSec { get; set; } = 120;
    public bool SwrTripBypass { get; set; }
    // Hardware NCO at last flush. Persisted so a restart retunes the radio
    // to the same physical centre the operator was last looking at. Zero on
    // legacy rows (pre-CTUN, or rows written by the old CTUN-off branch);
    // RadioService snaps it to VfoHz on hydration in that case. The
    // <c>CtunEnabled</c> field below was reintroduced when the click-tune
    // toggle returned (operator request, 2026-06-13). Older rows missing it
    // hydrate to false (classic "radio follows the dial").
    public long RadioLoHz { get; set; }
    // Existing snapshots default to ADC0 for both receiver assignments.
    public byte Rx1AdcSource { get; set; }
    public byte Rx2AdcSource { get; set; }
    public bool Rx2Enabled { get; set; }
    public long VfoBHz { get; set; } = 14_200_000;
    public RxMode ModeB { get; set; } = RxMode.USB;
    public int FilterLowHzB { get; set; } = 100;
    public int FilterHighHzB { get; set; } = 2850;
    public string? FilterPresetNameB { get; set; } = "VAR1";
    public Zeus.Contracts.Rx2AudioMode Rx2AudioMode { get; set; } = Zeus.Contracts.Rx2AudioMode.Both;
    public double Rx2AfGainDb { get; set; }
    // RX2's own NR mode (per-receiver NR). Null on rows written before
    // per-receiver NR — hydration then seeds RX2 from the shared NR mode.
    public Zeus.Contracts.NrMode? Rx2NrMode { get; set; }
    public TxVfo TxVfo { get; set; } = TxVfo.A;
    // CTUN (click-tune / centred-tuning) toggle. See StateDto.CtunEnabled.
    // Persisted so the operator's preference survives a restart.
    public bool CtunEnabled { get; set; }
    // Full-duplex RX audio ("DUP"). See StateDto.FullDuplexMultiRxEnabled.
    // Default false matches legacy rows and the pre-toggle MOX behaviour.
    public bool FullDuplexMultiRxEnabled { get; set; }
    // RIT / XIT arm state and offsets (Thetis chkRIT/udRIT, chkXIT/udXIT, which
    // Thetis also restores across restarts). Legacy rows hydrate to off / 0 Hz.
    public bool RitEnabled { get; set; }
    public long RitHz { get; set; }
    public bool XitEnabled { get; set; }
    public long XitHz { get; set; }
    // PureSignal "Monitor PA output" display toggle (issue #3060). A display
    // source preference only: it picks which analyzer fills the TX panadapter
    // while PS is armed and correcting, and never arms PS or reaches the wire.
    // Kept here, not in PsSettingsStore, so no PureSignal arm, calibration or
    // persistence path is touched. Legacy rows hydrate to false (the old
    // per-session default).
    public bool PsMonitorEnabled { get; set; }
    // Per-mode-family RX filter memory (abs values, always positive)
    public int SsbFilterLoAbs { get; set; } = 150;
    public int SsbFilterHiAbs { get; set; } = 2850;
    public int DigFilterLoAbs { get; set; }
    public int DigFilterHiAbs { get; set; } = 800;
    public int AmFilterLoAbs { get; set; }
    public int AmFilterHiAbs { get; set; } = 4000;
    public int FmFilterLoAbs { get; set; }
    public int FmFilterHiAbs { get; set; } = 5500;
    public int CwFilterLoAbs { get; set; } = 475;
    public int CwFilterHiAbs { get; set; } = 725;
    // Per-mode-family TX filter memory (abs values)
    public int SsbTxFilterLoAbs { get; set; } = 150;
    public int SsbTxFilterHiAbs { get; set; } = 2850;
    public int AmTxFilterLoAbs { get; set; }
    public int AmTxFilterHiAbs { get; set; } = 4000;
    public int FmTxFilterLoAbs { get; set; }
    public int FmTxFilterHiAbs { get; set; } = 3000;
    public int CwTxFilterLoAbs { get; set; } = 475;
    public int CwTxFilterHiAbs { get; set; } = 725;
    // Manual notch filters. Stored as absolute-RF center/width pairs so they
    // stay glued to birdies across retunes and survive backend restarts.
    public List<RadioStateNotchEntry> Notches { get; set; } = new();
    public DateTime UpdatedUtc { get; set; }
}

public sealed class RadioStateNotchEntry
{
    public double CenterHz { get; set; }
    public double WidthHz { get; set; }
    public bool Active { get; set; } = true;
    public string? Source { get; set; }
}

// Per-board sample-rate memory. Keyed by board byte (plus variant byte for
// the 0x0A / OrionMkII alias family) so switching between a HermesLite2
// and an ANAN-G2 doesn't bleed one radio's preferred rate onto the other.
public sealed class BoardSampleRateEntry
{
    public int Id { get; set; }
    public string BoardKey { get; set; } = string.Empty;
    public int SampleRateHz { get; set; } = 192_000;
    public DateTime UpdatedUtc { get; set; }
}
