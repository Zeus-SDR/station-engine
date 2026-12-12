// SPDX-License-Identifier: GPL-2.0-or-later

using System.Net.Sockets;
using Zeus.Contracts;
using Zeus.Protocol2;

namespace Zeus.Server;

internal sealed record DiversityMeasurementContext(
    Protocol2Client? Client, long TuningGeneration, DiversityConfig Config, bool CanMeasure,
    int Adc0Attenuation, int Adc1Attenuation, bool PreampOn, bool FreeDvForcesUsb,
    long OverloadGeneration, int Adc0Baseline, int Adc1Baseline, bool AutoAttEnabled);

internal enum DiversityAttenuationTrialReadiness { Ready, ContextChanged, Overload, TelemetryUnavailable, InsufficientHeadroom }

internal readonly record struct DiversityAttenuationPair(int Adc0, int Adc1);
internal readonly record struct DiversityAttenuationTransition(
    DiversityAttenuationTrialReadiness Readiness, DateTimeOffset? SampleUtc = null,
    DiversityAttenuationPair? Written = null, double? Adc0HeadroomDb = null, double? Adc1HeadroomDb = null);
internal sealed record DiversityAttenuationTrial(DiversityMeasurementContext Original,
    double Adc0HeadroomDb, double Adc1HeadroomDb)
{
    internal DiversityAttenuationPair WirePair { get; set; } = new(Original.Adc0Baseline, Original.Adc1Baseline);
    internal DateTimeOffset LastStepUtc { get; set; }
}

public sealed partial class RadioService
{
    // Changes when a physical receive overload bit asserts. A brief overload
    // can invalidate a capture even if it clears before the request finishes.
    internal const int DiversityTrialHeadroomDb = 12;
    internal const int DiversityTrialUnreducedHeadroomDb = 6;
    internal const int DiversityTrialSettleMs = 150;
    private long _diversityOverloadGeneration;
    private DiversityAttenuationTrial? _diversityAttenuationTrial;

    // A whole temporary RF sweep may start and finish between two meter polls.
    // Remember its end even if it restored exactly the same attenuations.
    private long _diversityTrialSettledAtMs;

    internal (StateDto State, DiversityMeasurementContext Context, long SettledAt, string? Blocked)
        SnapshotCoherenceInput()
    {
        lock (_sync)
        {
            var context = GetDiversityMeasurementContext(_state);
            string? blocked = !context.CanMeasure ? "unavailable"
                : DiversityMeasurementInputOverloadedNoLock() ? "overload"
                : _diversityAttenuationTrial is not null || Environment.TickCount64 < _diversityTrialSettledAtMs
                    ? "busy" : null;
            return (ProjectedStateUnderLock(), context, _diversityTrialSettledAtMs, blocked);
        }
    }

    internal (StateDto State, DiversityMeasurementContext Context) SnapshotDiversityMeasurement()
    {
        lock (_sync) return (ProjectedStateUnderLock(), GetDiversityMeasurementContext(_state));
    }

    internal bool DiversityMeasurementIsCurrent(DiversityMeasurementContext expected)
    {
        lock (_sync) return GetDiversityMeasurementContext(_state) == expected;
    }

    private DiversityMeasurementContext GetDiversityMeasurementContext(StateDto state)
    {
        var config = state.Diversity ?? new DiversityConfig();
        var adcCount = BoardCapabilitiesTable.For(EffectiveBoardKind, EffectiveOrionMkIIVariant).RxAdcCount;
        bool canMeasure = _p2Client is not null && state.Status == ConnectionStatus.Connected
            && !_mox && !_tunActive
            && Protocol2Client.UsesDiversityPair(config.Enabled, state.PsEnabled, txKeyed: false,
                _p2BoardKind, (byte)adcCount);
        return new DiversityMeasurementContext(_p2Client, _signalContextGeneration, config, canMeasure,
            _physicalProtection[0].EffectiveDb(_physicalAttenBaselineDb[0]),
            _physicalProtection[1].EffectiveDb(_physicalAttenBaselineDb[1]), state.PreampOn, state.FreeDvForcesUsb,
            _diversityOverloadGeneration, _physicalAttenBaselineDb[0], _physicalAttenBaselineDb[1], state.AutoAttEnabled);
    }

    internal bool DiversityMeasurementInputOverloaded(DiversityMeasurementContext expected)
    {
        lock (_sync)
            return _diversityOverloadGeneration != expected.OverloadGeneration
                || DiversityMeasurementInputOverloadedNoLock();
    }

    private bool DiversityMeasurementInputOverloadedNoLock() =>
        (_lastAdcOverloadBits & 3) != 0 && _lastAdcTelemetryUtc is { } timestamp
        && DateTimeOffset.UtcNow - timestamp <= TimeSpan.FromMilliseconds(2500);

    internal DiversityAttenuationTrial? BeginDiversityAttenuationTrial(DiversityMeasurementContext expected)
    {
        lock (_sync)
        {
            if (_diversityAttenuationTrial is not null || GetDiversityMeasurementContext(_state) != expected
                || !expected.CanMeasure || !BoardCapabilitiesTable.For(_p2BoardKind, EffectiveOrionMkIIVariant).HasSteppedAttenuationRx2
                || expected.Adc0Attenuation != expected.Adc0Baseline || expected.Adc1Attenuation != expected.Adc1Baseline
                || !TryGetDiversityTrialHeadroomNoLock(out double headroom0, out double headroom1))
                return null;

            return _diversityAttenuationTrial = new(expected, headroom0, headroom1);
        }
    }

    internal bool TrySetDiversityAttenuationTrial(DiversityAttenuationTrial trial, DiversityAttenuationPair pair) =>
        AdvanceDiversityAttenuationTrial(trial, pair, null, allowIntermediate: false).Written == pair;

    internal DiversityAttenuationTransition AdvanceDiversityAttenuationTrial(DiversityAttenuationTrial trial,
        DiversityAttenuationPair target, DateTimeOffset? afterSample, bool allowIntermediate)
    {
        lock (_sync)
        {
            if (_diversityOverloadGeneration != trial.Original.OverloadGeneration || DiversityMeasurementInputOverloadedNoLock())
                return new(DiversityAttenuationTrialReadiness.Overload);
            if (!DiversityTrialIsCurrentNoLock(trial) || target.Adc0 is < 0 or > 31 || target.Adc1 is < 0 or > 31)
                return new(DiversityAttenuationTrialReadiness.ContextChanged);
            if (_lastAdcTelemetryUtc is not { } sample || sample <= afterSample
                || sample < trial.LastStepUtc.AddMilliseconds(DiversityTrialSettleMs)
                || !TryGetDiversityTrialHeadroomNoLock(out double h0, out double h1))
                return new(DiversityAttenuationTrialReadiness.TelemetryUnavailable);

            var current = trial.WirePair;
            int? next0 = SafeStep(h0, current.Adc0, target.Adc0, trial.Original.Adc0Baseline);
            int? next1 = SafeStep(h1, current.Adc1, target.Adc1, trial.Original.Adc1Baseline);
            if (next0 is not { } adc0 || next1 is not { } adc1)
                return new(DiversityAttenuationTrialReadiness.InsufficientHeadroom, sample, null, h0, h1);

            var pair = new DiversityAttenuationPair(adc0, adc1);
            trial.WirePair = pair;
            if (!TryWriteDiversityTrialPairNoLock(trial.Original.Client!, pair))
            {
                CancelDiversityAttenuationTrialNoLock();
                return new(DiversityAttenuationTrialReadiness.ContextChanged);
            }
            trial.LastStepUtc = DateTimeOffset.UtcNow;
            return new(DiversityAttenuationTrialReadiness.Ready, sample, pair, h0, h1);

            int? SafeStep(double headroom, int from, int to, int baseline)
            {
                if (HasHeadroom(headroom, from, to, baseline)) return to;
                // A large decrease can exceed this telemetry sample's margin.
                // Only take a smaller decrease if this sample admits it too.
                if (allowIntermediate)
                    for (int level = to + 1; level < from; level++)
                        if (HasHeadroom(headroom, from, level, baseline)) return level;
                return null;
            }
        }
    }

    internal DiversityAttenuationPair DiversityMeterPair()
    {
        lock (_sync) return _diversityAttenuationTrial?.WirePair ?? new DiversityAttenuationPair(
            _physicalProtection[0].EffectiveDb(_physicalAttenBaselineDb[0]),
            _physicalProtection[1].EffectiveDb(_physicalAttenBaselineDb[1]));
    }

    internal DiversityAttenuationPair? ActiveDiversityTrialPair()
    {
        lock (_sync) return _diversityAttenuationTrial?.WirePair;
    }

    internal bool DiversityAttenuationTrialIsActive(DiversityAttenuationTrial? expected = null)
    {
        lock (_sync) return _diversityAttenuationTrial is { } active
            && (expected is null || ReferenceEquals(expected, active));
    }

    internal bool DiversityAttenuationTrialIsSettled(DiversityAttenuationTrial trial) =>
        GetDiversityAttenuationTrialReadiness(trial) == DiversityAttenuationTrialReadiness.Ready;

    internal DiversityAttenuationTrialReadiness GetDiversityAttenuationTrialReadiness(DiversityAttenuationTrial trial) =>
        GetDiversityAttenuationTrialReadiness(trial, out _, out _);

    internal DiversityAttenuationTrialReadiness GetDiversityAttenuationTrialReadiness(DiversityAttenuationTrial trial,
        out double adc0, out double adc1)
    {
        lock (_sync)
        {
            adc0 = adc1 = double.NaN;
            if (_diversityOverloadGeneration != trial.Original.OverloadGeneration
                || DiversityMeasurementInputOverloadedNoLock())
                return DiversityAttenuationTrialReadiness.Overload;
            if (!DiversityTrialIsCurrentNoLock(trial))
                return DiversityAttenuationTrialReadiness.ContextChanged;
            if (_lastAdcTelemetryUtc < trial.LastStepUtc.AddMilliseconds(DiversityTrialSettleMs)
                || !TryGetDiversityTrialHeadroomNoLock(out adc0, out adc1))
                return DiversityAttenuationTrialReadiness.TelemetryUnavailable;
            return HasHeadroom(adc0, trial.WirePair.Adc0, trial.WirePair.Adc0, trial.Original.Adc0Baseline)
                && HasHeadroom(adc1, trial.WirePair.Adc1, trial.WirePair.Adc1, trial.Original.Adc1Baseline)
                ? DiversityAttenuationTrialReadiness.Ready : DiversityAttenuationTrialReadiness.InsufficientHeadroom;
        }
    }

    private bool DiversityTrialIsCurrentNoLock(DiversityAttenuationTrial trial) =>
        ReferenceEquals(_diversityAttenuationTrial, trial) && GetDiversityMeasurementContext(_state) == trial.Original;

    private static bool HasHeadroom(double measured, int current, int next, int baseline)
    {
        // Reducing a bank below its configured baseline requires the full
        // margin. The other bank can stay at its own safe current setting.
        int required = next < baseline ? DiversityTrialHeadroomDb : DiversityTrialUnreducedHeadroomDb;
        return measured + next - current >= required;
    }

    private bool TryGetDiversityTrialHeadroomNoLock(out double adc0, out double adc1)
    {
        adc0 = adc1 = 0;
        if (_lastAdcTelemetryUtc is not { } timestamp || DateTimeOffset.UtcNow - timestamp > TimeSpan.FromSeconds(1)
            || (_lastAdcOverloadBits & 3) != 0 || _lastAdc0MaxMagnitude is not > 0 || _lastAdc1MaxMagnitude is not > 0)
            return false;

        adc0 = -20 * Math.Log10(_lastAdc0MaxMagnitude.Value / 32767.0);
        adc1 = -20 * Math.Log10(_lastAdc1MaxMagnitude.Value / 32767.0);
        return true;
    }

    internal bool EndDiversityAttenuationTrial(DiversityAttenuationTrial trial)
    {
        lock (_sync)
            return ReferenceEquals(_diversityAttenuationTrial, trial) && CancelDiversityAttenuationTrialNoLock();
    }

    private bool CancelDiversityAttenuationTrialNoLock()
    {
        if (_diversityAttenuationTrial is not { } trial) return false;
        _diversityAttenuationTrial = null;
        _diversityTrialSettledAtMs = Environment.TickCount64 + DiversityTrialSettleMs;
        if (_p2Client is not { } client || !ReferenceEquals(client, trial.Original.Client)) return false;

        var canonical = new DiversityAttenuationPair(
            _physicalProtection[0].EffectiveDb(_physicalAttenBaselineDb[0]),
            _physicalProtection[1].EffectiveDb(_physicalAttenBaselineDb[1]));
        return TryWriteDiversityTrialPairNoLock(client, canonical);
    }

    private bool TryWriteDiversityTrialPairNoLock(Protocol2Client client, DiversityAttenuationPair pair)
    {
        try
        {
            client.SetAttenuator(pair.Adc0);
            client.SetRx1Attenuator(pair.Adc1);
            return true;
        }
        catch (SocketException ex) { _log.LogDebug(ex, "Diversity attenuation trial raced socket teardown"); }
        catch (ObjectDisposedException ex) { _log.LogDebug(ex, "Diversity attenuation trial raced disposal"); }
        return false;
    }

    internal bool TryApplyDiversityOptimization(DiversityMeasurementContext expected, double gain, double phaseDeg,
        DiversityAttenuationTrial? trial = null, int? referenceRx = null)
    {
        Mutate(state =>
        {
            if (GetDiversityMeasurementContext(state) != expected || !expected.CanMeasure
                || DiversityMeasurementInputOverloadedNoLock()) return null;

            var updated = state with
            {
                Diversity = expected.Config with
                {
                    Gain = gain, PhaseDeg = phaseDeg, ReferenceRx = referenceRx ?? expected.Config.ReferenceRx,
                },
            };
            if (trial is null) return updated;
            if (!DiversityAttenuationTrialIsSettled(trial)) return null;

            // Diversity receives on the synchronized pair with ADC0 primary.
            return updated with { AttenDb = trial.WirePair.Adc0, AttOffsetDb = 0 };
        }, out bool applied, trial is null ? null : accepted =>
        {
            // Only publish a tentative pair to the persisted baseline after
            // the mutation's safety checks have accepted its matching weight.
            _physicalAttenBaselineDb[0] = trial.WirePair.Adc0;
            _physicalAttenBaselineDb[1] = trial.WirePair.Adc1;
            _diversityAttenuationTrial = null;
            _diversityTrialSettledAtMs = Environment.TickCount64 + DiversityTrialSettleMs;
            ProjectPhysicalPrimaryNoLock(accepted);
        }, diversityTrialCommit: trial);
        // A verified pair is a new hardware baseline, not a disposable
        // trial. Persist it now that the state commit released its lock.
        if (applied && trial is not null) FlushState();
        return applied;
    }
}
