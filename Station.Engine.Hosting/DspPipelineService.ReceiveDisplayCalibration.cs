// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using Zeus.Contracts;

namespace Zeus.Server;

public partial class DspPipelineService
{
    // Refer the displayed signal to equal, phase-aligned voltages at the
    // antenna sockets. Scale the voltage sum, never the IQ or AGC input.
    internal static double DiversitySignalOffsetDb(int adc0, int adc1, int reference, double gain, DiversityOutput output)
    {
        int a = reference == 1 ? adc1 : adc0;
        int b = reference == 1 ? adc0 : adc1;
        if (output == DiversityOutput.Reference || gain == 0 && output == DiversityOutput.Combined) return a;
        if (output == DiversityOutput.Source) return b;
        return -20 * Math.Log10(Math.Pow(10, -a / 20d) + gain * Math.Pow(10, -b / 20d));
    }

    private volatile bool _divMeterPaired;
    private double? _lastDiversityMeterCorrection;

    private double DiversityMeterCorrectionDb()
    {
        if (!_divEnabled || !_divMeterPaired || _p2Client is null || _keyed) return 0;
        var pair = _radio.DiversityMeterPair();
        var output = EffectiveDiversityOutput();
        double gain = Math.Sqrt(_divWeightI * _divWeightI + _divWeightQ * _divWeightQ);
        double correction = DiversitySignalOffsetDb(pair.Adc0, pair.Adc1, _divReferenceRx, gain, output)
            - PhysicalReceiveMeterAttenuationDb(ActualPrimaryReceiveAdcSource());
        if (_lastDiversityMeterCorrection != correction)
        {
            _lastDiversityMeterCorrection = correction;
            _log.LogInformation("dsp.diversity.meter output={Output} adc0={Adc0} adc1={Adc1} gain={Gain:F3} reference={Reference} correctionDb={Correction:F2}",
                output, pair.Adc0, pair.Adc1, gain, _divReferenceRx, correction);
        }
        return correction;
    }

    // The display adds board calibration and receive attenuation only.
    // Meters also add transverter correction and operator trim. Null selects the P1 sum.
    internal static double ReceiveDisplayBaseOffsetDb(
        HpsdrBoardKind board, OrionMkIIVariant variant, StateDto state,
        double? physicalAttenuationDb = null) =>
        RadioCalibrations.RxMeterOffsetDb(board, variant)
        + (physicalAttenuationDb ?? RxAttenuatorMeterOffsetDb(state));

    private double ReceiveDisplayBaseOffsetDb(StateDto state, int receiver, bool widebandDetail = false)
    {
        // The hidden display DDC uses RX1's selected ADC, not its audio route.
        byte adc = receiver == 0 && !widebandDetail
            ? ActualPrimaryReceiveAdcSource(state) : ReceiverAdcSource(state, receiver);
        return ReceiveDisplayBaseOffsetDb(_radio.EffectiveBoardKind,
            _radio.EffectiveOrionMkIIVariant, state,
            _p2Client is not null || receiver != 0 ? PhysicalReceiveMeterAttenuationDb(adc) : null);
    }

    // Display-only gate: meters still need the base offset while keyed.
    // _keyed is volatile; the overview worker observes it just like Tick does.
    // Native spectra and overview frames can publish during either post-TX drain.
    private double ReceiveDisplayOffsetDb(double baseOffsetDb, StateDto state, int receiver)
    {
        if (_radio.IsProtocol3Active) return 0.0;
        // A product-operated radio has no HPSDR board, so its receive display
        // takes no board calibration or attenuator offset.
        if (ExternalReceiverOwnsReceiverZeroTaps || IsExternalFeedbackRadioSession) return 0.0;
        // Mirror receiverStaysInReceiveWhileKeyed for hardware receivers. P1
        // RX1 can fall back to pixels labelled "rx" while its pane uses the TX
        // window with PureSignal applied; those must also remain unshifted.
        bool staysInReceive = state.FullDuplexMultiRxEnabled && receiver != state.TxReceiverIndex
            && !(receiver == 0 && _appliedPsEnabled
                && (!_radio.IsProtocol2Active || _radio.ConnectedBoardKind == HpsdrBoardKind.HermesC10));
        return !staysInReceive && (_keyed
            || Volatile.Read(ref _rxPostTxDisplayFramesRemaining) > 0
            || Volatile.Read(ref _rxPostTxMuteBlocksRemaining) > 0) ? 0.0 : baseOffsetDb;
    }

    internal static DisplayFrame CalibrateReceiveDisplayFrame(in DisplayFrame frame,
        string panSource, string wfSource, double offsetDb, ref float[] panOutput, ref float[] wfOutput) =>
        frame with
        {
            PanDb = (frame.BodyFlags & DisplayBodyFlags.PanValid) != 0
                ? CalibrateReceiveDisplayBins(frame.PanDb, panSource, offsetDb, ref panOutput) : frame.PanDb,
            WfDb = (frame.BodyFlags & DisplayBodyFlags.WfValid) != 0
                ? CalibrateReceiveDisplayBins(frame.WfDb, wfSource, offsetDb, ref wfOutput) : frame.WfDb,
        };

    private static ReadOnlyMemory<float> CalibrateReceiveDisplayBins(
        ReadOnlyMemory<float> raw, string source, double offsetDb, ref float[] output)
    {
        if (offsetDb == 0.0 || (source != "rx" && source != "wideband-detail" && source != "wideband")) return raw;
        // FrameBins aliases the analyzer buffer at decimation 1. Always copy
        // into separate, reusable broadcast storage: a stale FFT leaves the raw
        // buffer intact, and raw snapshots must never inherit a previous shift.
        // Width can change at a source handoff or after a display resize.
        // Grow once rather than indexing past the buffer on the DSP thread.
        if (output.Length < raw.Length) output = new float[raw.Length];
        var bins = raw.Span;
        for (int i = 0; i < bins.Length; i++)
            output[i] = CalibrateReceiveDisplayBin(bins[i], offsetDb);
        return output.AsMemory(0, bins.Length);
    }

    internal static float CalibrateReceiveDisplayBin(float value, double offsetDb) =>
        float.IsFinite(value) ? ApplyRxMeterCalibration(value, (float)offsetDb) : DisplayInvalidBinDb;

    internal static WidebandSignalMarker CalibrateWidebandSignalMarker(WidebandSignalMarker marker, double offsetDb) =>
        marker with
        {
            PeakDb = ApplyRxMeterCalibration(marker.PeakDb, offsetDb),
            NoiseFloorDb = ApplyRxMeterCalibration(marker.NoiseFloorDb, offsetDb),
        };
}
