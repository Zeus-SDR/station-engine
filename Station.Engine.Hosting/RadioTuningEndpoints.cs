// SPDX-License-Identifier: GPL-2.0-or-later

using Zeus.Contracts;

namespace Zeus.Server;

/// <summary>Maps core VFO and radio-tuning routes.</summary>
public static class RadioTuningEndpoints
{
    public static IEndpointRouteBuilder MapVfoEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        endpoints.MapPost("/api/vfo", (VfoSetRequest req, RadioService r) =>
        {
            if (!r.IsExternalFrequencyAvailable(req.Hz))
            {
                log.LogInformation(
                    "api.vfo rejected receiver={Receiver} hz={Hz}",
                    req.Receiver,
                    req.Hz);
                return Results.BadRequest(new
                {
                    error = "hz is outside the native radio range and enabled transverter profiles",
                });
            }
            // Debug, not Information: this fires once per wheel/drag tune tick.
            // At Information it floods the log inside the synchronous request
            // path during a scroll, inflating each /api/vfo handler's duration
            // and worsening the ThreadPool pressure that starves frame/audio
            // delivery (see Program.RaiseThreadPoolFloor).
            log.LogDebug("api.vfo receiver={Receiver} hz={Hz}", req.Receiver, req.Hz);
            return Results.Ok(r.SetReceiverVfo(req.Receiver, req.Hz));
        });

        // The native receive range of the active source. Zeus holds a Hermes-class
        // radio to 0-60 MHz; a receive-only source that tunes much further (an
        // RTL-SDR) declares its range here for as long as it is the source, and
        // clears it (maxHz: null) when it stops. Widening only: transmit is
        // untouched and still needs a transverter profile above 60 MHz.
        endpoints.MapGet("/api/radio/native-tuning-range", (RadioService r) =>
            Results.Ok(NativeTuningRangeDto.From(r)));

        endpoints.MapPost("/api/radio/native-tuning-range", (NativeTuningRangeRequest req, RadioService r) =>
        {
            if (!r.TrySetNativeTuningMaximumHz(req.MaxHz, out var error))
            {
                log.LogInformation("api.radio.native-tuning-range rejected maxHz={MaxHz}", req.MaxHz);
                return Results.BadRequest(new { error });
            }
            // Each request replaces the declared transmit ranges: absent or empty clears them.
            var transmit = req.TransmitRanges?.Select(range => (range.LowHz, range.HighHz)).ToArray();
            if (!r.TrySetNativeTransmitRanges(transmit, out error))
            {
                log.LogInformation("api.radio.native-tuning-range rejected transmitRanges");
                return Results.BadRequest(new { error });
            }
            log.LogInformation("api.radio.native-tuning-range maxHz={MaxHz} transmitRanges={Count}",
                req.MaxHz, transmit?.Length ?? 0);
            return Results.Ok(NativeTuningRangeDto.From(r));
        });

        // The radio's own S-meter, for a source behind Zeus Interface: the RX meters follow it while it is fresh.
        endpoints.MapPost("/api/radio/external-rx-level", (ExternalRxLevelRequest req, RadioService r) =>
        {
            if (!r.TrySetExternalRxLevelDbm(req.Dbm, out var error))
                return Results.BadRequest(new { error });
            return Results.Ok(new { accepted = true });
        });

        endpoints.MapPost("/api/vfo/swap", (RadioService r) =>
        {
            log.LogInformation("api.vfo.swap");
            return r.SwapVfos();
        });

        endpoints.MapPost("/api/rx2", (Rx2SetRequest req, RadioService r) =>
        {
            log.LogInformation(
                "api.rx2 enabled={Enabled} vfoBHz={VfoBHz} audioMode={AudioMode} afGainDb={AfGainDb}",
                req.Enabled, req.VfoBHz, req.AudioMode, req.AfGainDb);
            return r.SetRx2(req);
        });

        return endpoints;
    }

    public static IEndpointRouteBuilder MapRadioTuningEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        endpoints.MapGet("/api/radio/transverter", (
            string? radioKey,
            string? layoutId,
            TransverterSettingsStore store,
            LayoutStore layouts) =>
            Results.Ok(store.GetForLayout(
                layouts,
                radioKey ?? "default",
                layoutId ?? "default")));

        endpoints.MapPut("/api/radio/transverter", (
            TransverterSettingsSetRequest req,
            TransverterSettingsStore store,
            LayoutStore layouts,
            TxService tx) =>
        {
            var settings = new TransverterSettingsDto(
                req.Enabled,
                req.IfFrequencyHz,
                req.RfFrequencyHz,
                req.Bands,
                req.Bands is null && req.Enabled ? 0 : req.ActiveBandId);
            if (!TransverterFrequencyConverter.TryValidate(settings, out var error))
                return Results.BadRequest(new { error });

            // Suppress intermediate notifications so TCI never observes the new
            // workspace flag with the old IF/RF anchors (or vice versa).
            bool workspaceFound = false;
            if (!tx.TryRunWithTransmitIdle(() =>
            {
                workspaceFound = layouts.SetTransverterSelection(
                    req.RadioKey, req.LayoutId, req.Enabled, settings.ActiveBandId,
                    notifyChanged: false);
                if (!workspaceFound) return;
                store.Set(settings, notifyChanged: false);
                store.NotifyChanged();
            }, out var idleError))
                return Results.Conflict(new { error = idleError });
            if (!workspaceFound)
                return Results.BadRequest(new { error = "radio/layout workspace not found" });
            var effective = store.GetForLayout(layouts, req.RadioKey, req.LayoutId);
            log.LogInformation(
                "api.radio.transverter radio={Radio} layout={Layout} enabled={Enabled} activeBand={ActiveBand} bands={BandCount} ifHz={IfHz} rfHz={RfHz}",
                req.RadioKey,
                req.LayoutId,
                settings.Enabled,
                settings.ActiveBandId,
                effective.Bands?.Count ?? 0,
                settings.IfFrequencyHz,
                settings.RfFrequencyHz);
            return Results.Ok(effective);
        });

        // VFO lock (Thetis chkVFOLock): blocks operator dial tuning; CAT/TCI
        // still tune. Pure software guard, no hardware effect.
        endpoints.MapPost("/api/radio/vfo-lock", (VfoLockSetRequest req, RadioService r) =>
        {
            log.LogInformation("api.radio.vfo-lock locked={Locked}", req.Locked);
            return Results.Ok(r.SetVfoLock(req.Locked));
        });

        // RIT (Receiver Incremental Tuning). Both fields optional; Hz clamped to
        // ±99999. RX1 only.
        endpoints.MapPost("/api/rx/rit", (RitSetRequest req, RadioService r) =>
        {
            log.LogInformation("api.rx.rit enabled={Enabled} hz={Hz}", req.Enabled, req.Hz);
            return Results.Ok(r.SetRit(req.Enabled, req.Hz));
        });

        // XIT (Transmit Incremental Tuning). Both fields optional; Hz clamped to
        // ±99999. Moves only the transmitted carrier.
        endpoints.MapPost("/api/tx/xit", (XitSetRequest req, RadioService r) =>
        {
            log.LogInformation("api.tx.xit enabled={Enabled} hz={Hz}", req.Enabled, req.Hz);
            return Results.Ok(r.SetXit(req.Enabled, req.Hz));
        });

        // Diversity combiner (Thetis DiversityForm). Every field optional.
        // P2/ANAN-class only (needs two phase-synchronous ADCs).
        endpoints.MapPost("/api/rx/diversity", (DiversitySetRequest req, RadioService r, DspPipelineService dsp) =>
        {
            dsp.StopDiversityTracking();
            log.LogInformation(
                "api.rx.diversity enabled={Enabled} gain={Gain} phaseDeg={PhaseDeg} sourceRx={SourceRx} referenceRx={ReferenceRx} output={Output}",
                req.Enabled, req.Gain, req.PhaseDeg, req.SourceRx, req.ReferenceRx, req.Output);
            return Results.Ok(r.SetDiversity(req.Enabled, req.Gain, req.PhaseDeg, req.SourceRx, req.ReferenceRx, req.Output));
        });

        endpoints.MapGet("/api/rx/diversity/coherence", async (DspPipelineService dsp, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            bool enabled = await AdaptiveDiversityFeature.IsEnabledAsync(
                context.RequestServices.GetService<ProductAudioRingPort>(), token);
            return Results.Ok(dsp.ReadDiversityCoherence(enabled));
        });
        endpoints.MapGet("/api/rx/diversity/snr", async (long? carrierHz, int? carrierToleranceHz, bool? searchPassband, bool? voice,
            DspPipelineService dsp, CancellationToken token) =>
            Results.Ok(await dsp.MeasureDiversitySnrAsync(DiversitySnrAction.Measure, token,
                carrierHz, carrierToleranceHz, searchPassband: searchPassband == true, voice: voice == true)));
        endpoints.MapPost("/api/rx/diversity/optimize", async (DiversityCarrierRequest? request, bool? allowAntennaFallback,
            int? expectedReferenceRx, DspPipelineService dsp, HttpContext context, CancellationToken token) =>
        {
            bool optimizeAttenuation = request?.OptimizeAttenuation == true;
            Func<CancellationToken, Task<bool>>? adaptive = AdaptiveDiversityFeature.IsTracking(request, allowAntennaFallback)
                ? ct => AdaptiveDiversityFeature.IsEnabledAsync(context.RequestServices.GetService<ProductAudioRingPort>(), ct)
                : null;
            var result = await dsp.MeasureDiversitySnrAsync(DiversitySnrAction.Optimize, token,
                request?.CarrierHz, request?.CarrierToleranceHz, optimizeAttenuation, voice: request?.Voice == true,
                allowAntennaFallback: allowAntennaFallback != false, expectedReferenceRx: expectedReferenceRx,
                reduceNoiseFloor: request?.ReduceNoiseFloor == true, autoSelectAntenna: request?.AutoSelectAntenna == true,
                adaptiveDiversity: adaptive, autoDiversity: request?.AutoDiversity == true);
            if (optimizeAttenuation)
            {
                log.LogInformation("api.rx.diversity.optimize targetHz={TargetHz} carrierHz={CarrierHz} improvementDb={ImprovementDb} passbandNoiseReductionDb={PassbandNoiseReductionDb} voiceNoiseReductionDb={VoiceNoiseReductionDb} adc0BeforeDb={Adc0BeforeDb} adc1BeforeDb={Adc1BeforeDb} adc0Db={Adc0Db} adc1Db={Adc1Db} outcome={Outcome} message={Message}",
                    request?.CarrierHz, result.CarrierHz, result.EstimatedImprovementDb, result.PassbandNoiseReductionDb, result.VoiceNoiseReductionDb,
                    result.PreviousAdc0AttenuationDb, result.PreviousAdc1AttenuationDb,
                    result.Adc0AttenuationDb, result.Adc1AttenuationDb, result.Outcome, result.Message);
            }
            else if (request?.Voice == true && allowAntennaFallback == false)
            {
                log.LogInformation(
                    "api.rx.diversity.track-voice outcome={Outcome} gainBefore={GainBefore} phaseBefore={PhaseBefore} gain={Gain} phase={Phase} antenna1SnrDb={Antenna1SnrDb} antenna2SnrDb={Antenna2SnrDb} combinedSnrDb={CombinedSnrDb} voiceNoiseReductionDb={VoiceNoiseReductionDb}",
                    result.Outcome,
                    result.PreviousGain, result.PreviousPhaseDeg, result.State?.Diversity?.Gain,
                    result.State?.Diversity?.PhaseDeg, result.Antenna1SnrDb, result.Antenna2SnrDb, result.CombinedSnrDb, result.VoiceNoiseReductionDb);
            }
            return Results.Ok(result);
        });
        endpoints.MapPost("/api/rx/diversity/stop-tracking", (DspPipelineService dsp) =>
        {
            dsp.StopDiversityTracking();
            return Results.Ok(new { listeningAntenna = (int?)null });
        });
        endpoints.MapPost("/api/rx/diversity/match-amplitude", async (DiversityCarrierRequest? request, DspPipelineService dsp, CancellationToken token) =>
            Results.Ok(await dsp.MeasureDiversitySnrAsync(DiversitySnrAction.MatchAmplitude, token, request?.CarrierHz, request?.CarrierToleranceHz)));
        endpoints.MapPost("/api/rx/diversity/null", async (DiversityCarrierRequest? request, DspPipelineService dsp, CancellationToken token) =>
        {
            var result = await dsp.MeasureDiversitySnrAsync(DiversitySnrAction.NullCarrier, token,
                request?.CarrierHz, request?.CarrierToleranceHz, request?.OptimizeAttenuation == true);
            log.LogInformation("api.rx.diversity.null targetHz={TargetHz} carrierHz={CarrierHz} suppressionDb={SuppressionDb} adc0Db={Adc0Db} adc1Db={Adc1Db} outcome={Outcome} message={Message}",
                request?.CarrierHz, result.CarrierHz, result.CarrierSuppressionDb,
                result.Adc0AttenuationDb, result.Adc1AttenuationDb, result.Outcome, result.Message);
            return Results.Ok(result);
        });
        endpoints.MapPost("/api/rx/diversity/null-range", async (DiversityNullRangeRequest request,
            DspPipelineService dsp, CancellationToken token) =>
        {
            var result = await dsp.NullDiversityRangeAsync(request.LowHz, request.HighHz, token,
                request.ProtectedVoiceHz, request.WaitForSpeech);
            log.LogInformation(
                "api.rx.diversity.null-range lowHz={LowHz} highHz={HighHz} suppressionDb={SuppressionDb} adc0BeforeDb={Adc0BeforeDb} adc1BeforeDb={Adc1BeforeDb} adc0Db={Adc0Db} adc1Db={Adc1Db} gain={Gain} phaseDeg={PhaseDeg} outcome={Outcome}",
                result.RangeLowHz ?? request.LowHz, result.RangeHighHz ?? request.HighHz,
                result.RangeSuppressionDb, result.PreviousAdc0AttenuationDb, result.PreviousAdc1AttenuationDb,
                result.Adc0AttenuationDb, result.Adc1AttenuationDb, result.State?.Diversity?.Gain,
                result.State?.Diversity?.PhaseDeg, result.Outcome);
            return Results.Ok(result);
        });
        endpoints.MapPost("/api/rx/diversity/compare", (DiversityCompareRequest request, DspPipelineService dsp) =>
            request.Antenna is null or 0 or 1
                ? Results.Ok(dsp.SetDiversityComparison(request.Antenna))
                : Results.BadRequest(new { error = "antenna must be 0, 1, or null" }));

        // ATU tune request (Thetis ATUTune). Holds the Apollo/Alex auto-tune bit
        // (Protocol-1 C0=0x12 C2[4]) for DurationMs then auto-clears.
        // Bench-verification pending — see RadioService.RequestAtuTune.
        endpoints.MapPost("/api/radio/atu/tune", (AtuTuneRequest req, RadioService r) =>
        {
            log.LogInformation("api.radio.atu.tune durationMs={DurationMs}", req.DurationMs);
            return Results.Ok(r.RequestAtuTune(req.DurationMs));
        });

        endpoints.MapPost("/api/tx/vfo", (TxVfoSetRequest req, RadioService r) =>
        {
            if (!Enum.IsDefined(req.TxVfo))
                return Results.BadRequest(new { error = $"unknown txVfo {req.TxVfo}" });
            log.LogInformation("api.tx.vfo txVfo={TxVfo}", req.TxVfo);
            return Results.Ok(r.SetTxVfo(req.TxVfo));
        });

        // Select the transmit target by receiver index (0=RX1, 1=RX2, >=2 extra
        // DDC). Generalises /api/tx/vfo beyond the A/B pair; an out-of-range or
        // not-exposed index clamps to RX1 server-side.
        endpoints.MapPost("/api/tx/receiver", (TxReceiverSetRequest req, RadioService r) =>
        {
            log.LogInformation(
                "api.tx.receiver index={Index} requireIdle={RequireIdle}", req.Index, req.RequireIdle);
            var selected = SelectTxReceiver(req, r);
            if (selected.StatusCode == StatusCodes.Status400BadRequest)
                return Results.BadRequest(new { error = selected.Error });
            if (selected.StatusCode == StatusCodes.Status409Conflict)
                return Results.Conflict(new { error = selected.Error });
            return Results.Ok(selected.State);
        });

        endpoints.MapPost("/api/tx/split", (SplitSetRequest req, RadioService r) =>
        {
            var state = r.Snapshot();
            if (!SplitReceiverAvailable(state, req.Receiver))
                return Results.BadRequest(new { error = "split receiver is not exposed" });
            log.LogInformation("api.tx.split receiver={Receiver} enabled={Enabled}", req.Receiver, req.Enabled);
            return Results.Ok(r.SetSplit(req.Receiver, req.Enabled));
        });

        endpoints.MapPost("/api/tx/split/frequency", (SplitFrequencySetRequest req, RadioService r) =>
        {
            var state = r.Snapshot();
            if (!SplitReceiverAvailable(state, req.Receiver))
                return Results.BadRequest(new { error = "split receiver is not exposed" });
            if (!r.IsExternalFrequencyAvailable(req.Hz))
                return Results.BadRequest(new { error = "hz is outside the native radio range and enabled transverter profiles" });
            log.LogInformation("api.tx.split.frequency receiver={Receiver} hz={Hz}", req.Receiver, req.Hz);
            return Results.Ok(r.SetSplitFrequency(req.Receiver, req.Hz));
        });

        // Set the radio's hardware NCO (LO) frequency directly. Does not
        // move VfoHz — used by the panadapter pure-pan gesture when a drag
        // would carry the viewport outside the IQ capture window.
        // See docs/prd/panfall_behavior.md.
        endpoints.MapPost("/api/radio/lo", (RadioLoSetRequest req, RadioService r) =>
        {
            if (!r.IsExternalFrequencyAvailable(req.Hz, allowZero: true))
            {
                log.LogInformation("api.radio.lo rejected hz={Hz}", req.Hz);
                return Results.BadRequest(new { error = "hz is outside the native radio range and enabled transverter profiles" });
            }
            // Debug, not Information: a ruler/pure-pan drag posts this once per
            // frame — see the api.vfo note above.
            log.LogDebug("api.radio.lo hz={Hz}", req.Hz);
            return Results.Ok(r.SetRadioLo(req.Hz));
        });

        return endpoints;
    }

    /// <summary>
    /// Map one transmitter select. <see cref="TxReceiverSetRequest.RequireIdle"/>
    /// false keeps <see cref="RadioService.SetTxReceiver(int)"/>. True refuses
    /// with 409 before the index changes.
    /// </summary>
    internal static TxReceiverSelection SelectTxReceiver(TxReceiverSetRequest req, RadioService radio)
    {
        if (req.Index < 0 || req.Index >= WireContract.MaxReceivers)
        {
            return new TxReceiverSelection(
                StatusCodes.Status400BadRequest,
                $"tx receiver index out of range (0..{WireContract.MaxReceivers - 1})",
                null);
        }
        if (!req.RequireIdle)
            return new TxReceiverSelection(StatusCodes.Status200OK, null, radio.SetTxReceiver(req.Index));
        if (!radio.TrySetTxReceiver(req.Index, requireIdle: true, out var state, out var error))
            return new TxReceiverSelection(StatusCodes.Status409Conflict, error, state);
        return new TxReceiverSelection(StatusCodes.Status200OK, null, state);
    }

    internal readonly record struct TxReceiverSelection(int StatusCode, string? Error, StateDto? State);

    private static bool SplitReceiverAvailable(StateDto state, int receiver) =>
        receiver == 0 || receiver > 0
            && receiver < WireContract.MaxReceivers
            && state.Receivers?.Any(item => item.Index == receiver && item.Enabled) == true;

    public static IEndpointRouteBuilder MapCtunEndpoint(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        // Toggle CTUN (click-tune / centred tuning). When enabled, panadapter
        // clicks move only the dial and leave the hardware NCO frozen so the
        // operator can tune off-centre; TX retunes to the dial on key-down.
        // See docs/prd/panfall_behavior.md and StateDto.CtunEnabled.
        endpoints.MapPost("/api/radio/ctun", (CtunSetRequest req, RadioService r) =>
        {
            log.LogInformation("api.radio.ctun enabled={Enabled}", req.Enabled);
            return r.SetCtunEnabled(req.Enabled);
        });

        return endpoints;
    }

    public static IEndpointRouteBuilder MapFullDuplexMultiRxEndpoint(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        // Toggle full-duplex RX audio ("DUP"). See
        // StateDto.FullDuplexMultiRxEnabled for what this gates.
        endpoints.MapPost("/api/radio/full-duplex-multi-rx", (FullDuplexMultiRxSetRequest req, RadioService r) =>
        {
            log.LogInformation("api.radio.fullDuplexMultiRx enabled={Enabled}", req.Enabled);
            return r.SetFullDuplexMultiRxEnabled(req.Enabled);
        });

        return endpoints;
    }
}

/// <summary>
/// Body of <c>POST /api/radio/native-tuning-range</c>; a null <c>MaxHz</c> clears the widening. <c>TransmitRanges</c>
/// are the frequencies above 60 MHz the source can transmit on without a transverter; absent or empty clears them.
/// </summary>
public sealed record NativeTuningRangeRequest(long? MaxHz, IReadOnlyList<NativeTransmitRangeDto>? TransmitRanges = null);

/// <summary>Body of <c>POST /api/radio/external-rx-level</c>: the source's own RX level in dBm; null clears it.</summary>
public sealed record ExternalRxLevelRequest(double? Dbm);

/// <summary>An inclusive frequency range, in Hz, that a source transmits on natively.</summary>
public sealed record NativeTransmitRangeDto(long LowHz, long HighHz);

/// <summary>The receive range the dial may currently use without a transverter profile, and the native transmit ranges.</summary>
public sealed record NativeTuningRangeDto(
    long MinHz, long MaxHz, long DefaultMaxHz, bool Widened,
    IReadOnlyList<NativeTransmitRangeDto>? TransmitRanges = null)
{
    internal static NativeTuningRangeDto From(RadioService radio) => new(
        0,
        radio.NativeTuningMaximumHz,
        TransverterFrequencyConverter.MaximumRadioFrequencyHz,
        radio.NativeTuningRangeWidened,
        radio.NativeTransmitRanges.Select(range => new NativeTransmitRangeDto(range.LowHz, range.HighHz)).ToArray());
}
