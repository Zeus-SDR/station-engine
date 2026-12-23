// SPDX-License-Identifier: GPL-2.0-or-later

namespace Zeus.Dsp.Wdsp;

/// <summary>
/// One measurement of the shared noise floor on a synchronous ADC pair.
/// Creation and disposal plan FFTs and manage the worker off the receive thread.
/// The caller decides whether to apply the candidate to the listening mix.
/// </summary>
public sealed class WdspAutoNull : IDisposable
{
    // MAX_EXT_ANULLS in anull.h. Creating an in-use id destroys its worker.
    // Reserve and release only under WDSP's process-wide FFTW lifecycle lock.
    private static readonly bool[] Slots = new bool[4];
    private readonly object _gate = new();
    private int _id;

    private const int InfoSize = 16; // ANULL_INFO_SIZE

    private readonly bool _passbandAuto;

    private WdspAutoNull(int id, int frameSamples, bool passbandAuto)
    {
        _passbandAuto = passbandAuto;
        _id = id;
        FrameSamples = frameSamples;
    }

    /// <summary>Complex samples per native FFT frame, per input.</summary>
    public int FrameSamples { get; }

    /// <summary>Worker completion count for pacing replay of a finite capture.</summary>
    public unsafe int ProcessedFrames
    {
        get
        {
            double* info = stackalloc double[InfoSize];
            return ReadInfo(info) ? (int)info[7] : 0; // ANULL_INFO_FRAMES
        }
    }

    /// <summary>Passband edges are signed frequencies in the raw complex IQ stream.</summary>
    public static WdspAutoNull? TryCreate(int sampleRate, int referenceRx, double lowHz, double highHz) =>
        TryCreateCore(sampleRate, referenceRx, lowHz, highHz, null);

    /// <summary>
    /// Learn from speech-free bins inside the raw IQ passband. The audio zero
    /// <paramref name="shiftHz"/> is an RF offset from the stream center.
    /// </summary>
    public static WdspAutoNull? TryCreatePassbandAuto(int sampleRate, int referenceRx,
        double lowHz, double highHz, double shiftHz)
    {
        // annr_create decimates to the voice model's 16 kHz input rate.
        if (!double.IsFinite(shiftHz) || sampleRate % 16_000 != 0
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.SetEXTANULLMode))
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.SetEXTANULLNNRModel))
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.SetEXTANULLShift)))
            return null;

        return TryCreateCore(sampleRate, referenceRx, lowHz, highHz, shiftHz);
    }

    private static unsafe WdspAutoNull? TryCreateCore(int sampleRate, int referenceRx,
        double lowHz, double highHz, double? passbandShiftHz)
    {
        if (sampleRate <= 0 || referenceRx is not (0 or 1) || !(lowHz < highHz)
            || lowHz < -sampleRate / 2.0 || highHz > sampleRate / 2.0)
            return null;

        // A side-loaded legacy runtime can still use the managed optimizer.
        if (!WdspNativeLoader.TryProbeExport(nameof(NativeMethods.create_anullEXT))
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.destroy_anullEXT))
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.SetEXTANULLPassband))
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.xanullEXT))
            || !WdspNativeLoader.TryProbeExport(nameof(NativeMethods.GetEXTANULLInfo)))
            return null;

        WdspWisdomInitializer.WaitUntilReady();
        WdspAutoNull? instance = null;
        WdspDspEngine.RunNativeLifecycleCriticalSection(() =>
        {
            int id = Array.IndexOf(Slots, false);
            if (id < 0) return;

            // create_anullEXT defaults to FLOOR with unity reference. Its
            // calc_bins() negates RF offsets to find the raw FFT bins.
            NativeMethods.create_anullEXT(id, 1, 2, referenceRx, sampleRate);
            try
            {
                NativeMethods.SetEXTANULLPassband(id, -highHz, -lowHz);
                if (passbandShiftHz is double shift)
                {
                    // Entering PB_NNR builds its own Standard voice network.
                    // It acquires automatically and leaves RX noise reduction alone.
                    const int passbandAuto = 2; // ANULL_MODE_PB_NNR
                    NativeMethods.SetEXTANULLShift(id, shift);
                    NativeMethods.SetEXTANULLNNRModel(id, 0);
                    NativeMethods.SetEXTANULLMode(id, passbandAuto);
                }
                double* info = stackalloc double[InfoSize];
                NativeMethods.GetEXTANULLInfo(id, info);
                int samples = (int)info[13]; // ANULL_INFO_NFFT
                if (samples <= 0)
                {
                    NativeMethods.destroy_anullEXT(id);
                    return;
                }
                instance = new WdspAutoNull(id, samples, passbandShiftHz.HasValue);
                Slots[id] = true;
            }
            catch
            {
                NativeMethods.destroy_anullEXT(id);
                throw;
            }
        });
        return instance;
    }

    public unsafe void Feed(ReadOnlySpan<double> rx0, ReadOnlySpan<double> rx1)
    {
        if (rx0.IsEmpty || rx0.Length != rx1.Length || (rx0.Length & 1) != 0) return;
        lock (_gate)
        {
            if (_id < 0) return;
            // xanullEXT copies both inputs synchronously into its own buffers.
            fixed (double* a = rx0, b = rx1)
            {
                double** inputs = stackalloc double*[2] { a, b };
                NativeMethods.xanullEXT(_id, rx0.Length / 2, inputs);
            }
        }
    }

    private unsafe bool ReadInfo(double* info)
    {
        lock (_gate)
        {
            if (_id < 0) return false;
            NativeMethods.GetEXTANULLInfo(_id, info);
            return true;
        }
    }

    public unsafe bool TryGetWeight(out double gain, out double phaseDeg, out double coherence, out double depthDb)
    {
        gain = phaseDeg = coherence = depthDb = 0;
        // MAG and PHASE describe the non-reference input in the same atomic
        // snapshot as the state and quality metrics.
        double* info = stackalloc double[InfoSize];
        if (!ReadInfo(info)) return false;
        // When speech covers the noise, PB_NNR retains its last acquired
        // weight. This worker lives for one capture, and the proposal still
        // has to improve speech SNR on independent samples from that capture.
        const int nulling = 2, obscured = 6; // ANULL_STATE_* in anull.h
        if (info[0] != nulling && !(_passbandAuto && info[0] == obscured)) return false;
        if (info[1] is not (> 0 and <= 1)
            || !double.IsFinite(info[2]) || info[2] <= 0
            || info[10] is not (> 0 and <= 5) || !double.IsFinite(info[11]))
            return false;

        gain = info[10];
        phaseDeg = info[11] * (180 / Math.PI);
        coherence = info[1];
        depthDb = info[2];
        return true;
    }

    public void Dispose()
    {
        int id;
        lock (_gate)
        {
            id = _id;
            if (id < 0) return;
            _id = -1;
        }
        // A late receive callback can now return without waiting for teardown.
        WdspDspEngine.RunNativeLifecycleCriticalSection(() =>
        {
            NativeMethods.destroy_anullEXT(id);
            Slots[id] = false;
        });
    }
}
