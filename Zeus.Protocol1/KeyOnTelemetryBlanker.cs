// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace Zeus.Protocol1;

internal struct KeyOnTelemetryBlanker
{
    // Junk was observed up to 5.3 ms after key-on. Allow RX scheduling and
    // socket queueing margin: 50 ms fits within the 100 ms meter publication
    // interval and the SWR trip's 300 ms startup grace.
    internal const int WindowMilliseconds = 50;
    internal static readonly long WindowTicks = Stopwatch.Frequency * WindowMilliseconds / 1000;

    // Match the host CW hang in ExternalPttService without changing keying.
    // Zero firmware hang can drop the PTT echo between individual elements.
    internal static readonly long CwQuietTicks = Stopwatch.Frequency / 4;

    private bool _keyed;
    private long _blankUntil;
    private long _cwQuietUntil;

    internal bool Keyed
    {
        get => Volatile.Read(ref _keyed);
        set => Volatile.Write(ref _keyed, value);
    }

    internal void Arm(long nowTicks) => Volatile.Write(ref _blankUntil, nowTicks + WindowTicks);

    internal void Observe(bool keyed, long nowTicks, bool cw = false, bool wireMox = false)
    {
        bool rising = keyed && !Keyed;
        Keyed = keyed;
        long cwQuietUntil = Volatile.Read(ref _cwQuietUntil);
        if (keyed && (cw || nowTicks < cwQuietUntil))
            Volatile.Write(ref _cwQuietUntil, nowTicks + CwQuietTicks);

        if (rising && (!wireMox || nowTicks >= cwQuietUntil))
            Arm(nowTicks);
    }

    internal bool ShouldDrop(long nowTicks) => nowTicks < Volatile.Read(ref _blankUntil);
}
