// SPDX-License-Identifier: GPL-2.0-or-later
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Zeus.Dsp.Wdsp;

public sealed partial class WdspDspEngine
{
    // WDSP 2.2.0 added status returns to these existing exports. Older engines
    // leave the return register undefined, so use their original void ABI.
    private static bool HasNativeStatus => ResolveEngineVersion().Raw >= 220;

    private static partial class Legacy
    {
        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void OpenChannel(int channel, int in_size, int dsp_size, int input_samplerate,
            int dsp_rate, int output_samplerate, int type, int state, double tdelayup, double tslewup,
            double tdelaydown, double tslewdown, int bfo);

        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void CloseChannel(int channel);

        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void SetAnalyzer(int disp, int n_pixout, int n_fft, int typ, ref int flp,
            int sz, int bf_sz, int win_type, double pi_alpha, int ovrlp, int clp, double fscLin,
            double fscHin, int n_pix, int n_stch, int calset, double fmin, double fmax, int max_w);

        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void RXANBPSetNC(int channel, int nc);

        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void RXABPSNBASetNC(int channel, int nc);

        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void SetRXABandpassNC(int channel, int nc);

        [LibraryImport(NativeMethods.LibraryName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void SetTXABandpassNC(int channel, int nc);
    }

    private static void OpenNativeChannel(int channel, int in_size, int dsp_size, int input_samplerate,
        int dsp_rate, int output_samplerate, int type, int state, double tdelayup, double tslewup,
        double tdelaydown, double tslewdown, int bfo)
    {
        if (!HasNativeStatus)
        {
            Legacy.OpenChannel(channel, in_size, dsp_size, input_samplerate, dsp_rate, output_samplerate,
                type, state, tdelayup, tslewup, tdelaydown, tslewdown, bfo);
            return;
        }

        int rc = NativeMethods.OpenChannel(channel, in_size, dsp_size, input_samplerate, dsp_rate, output_samplerate,
            type, state, tdelayup, tslewup, tdelaydown, tslewdown, bfo);
        if (rc != 0)
            throw new InvalidOperationException(
                $"OpenChannel failed rc={rc} channel={channel} type={type} sizes={in_size}/{dsp_size} rates={input_samplerate}/{dsp_rate}/{output_samplerate}");
    }

    private void CloseNativeChannel(int channel)
    {
        if (!HasNativeStatus)
        {
            Legacy.CloseChannel(channel);
            return;
        }

        // Keep disposing the other channels even if WDSP reports an absent slot.
        int rc = NativeMethods.CloseChannel(channel);
        if (rc != 0)
            _log.LogWarning("wdsp.CloseChannel failed rc={Rc} channel={Channel}", rc, channel);
    }

    private static int SetNativeAnalyzer(int disp, int outputs, int fftSize, int blockSize,
        int window, double pi, int overlap, double clip, int pixels, int maxW)
    {
        int flp = 0;
        if (HasNativeStatus)
            return NativeMethods.SetAnalyzer(disp, outputs, 1, 1, ref flp, fftSize, blockSize, window, pi,
                overlap, 0, clip, clip, pixels, 1, 0, 0.0, 0.0, maxW);

        Legacy.SetAnalyzer(disp, outputs, 1, 1, ref flp, fftSize, blockSize, window, pi,
            overlap, 0, clip, clip, pixels, 1, 0, 0.0, 0.0, maxW);
        return 0;
    }

    private static void SetNativeNc(int channel, int nc, Func<int, int, int> set, Action<int, int> legacy)
    {
        if (!HasNativeStatus)
        {
            legacy(channel, nc);
            return;
        }

        int rc = set(channel, nc);
        if (rc != 0)
            throw new InvalidOperationException($"{set.Method.Name} failed rc={rc} channel={channel} nc={nc}");
    }
}
