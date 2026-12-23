// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace Zeus.Dsp.Wdsp;

/// <summary>
/// How the version of the loaded libwdsp resolved. Ordered least-to-most
/// informative; serialised by name (see <see cref="WdspEngineVersion.StatusToken"/>)
/// so downstream consumers key off a stable string rather than an ordinal.
/// </summary>
public enum WdspEngineVersionState : byte
{
    /// <summary>libwdsp could not be loaded at all; there is no engine to report on.</summary>
    NativeUnavailable = 0,

    /// <summary>
    /// libwdsp loaded but does not export <c>GetWDSPVersion</c>. Treated as a
    /// capability gap, not an engine mismatch — the same way a libwdsp without
    /// the SBNR or RNNR symbols is handled.
    /// </summary>
    SymbolMissing = 1,

    /// <summary>The loaded engine reported a version below <see cref="WdspEngineVersion.RequiredRaw"/>.</summary>
    Mismatch = 2,

    /// <summary>The loaded engine reported <see cref="WdspEngineVersion.RequiredRaw"/> or newer.</summary>
    Ok = 3,
}

/// <summary>
/// The version of the libwdsp actually loaded into this process, as reported by
/// <c>GetWDSPVersion</c> (native/wdsp/version.c). A stale library can load
/// silently, so Zeus logs this value at DSP start and publishes it in diagnostics.
/// </summary>
public readonly record struct WdspEngineVersion
{
    private const int FirstThreePartRelease = 220;

    /// <summary>WDSP 2.2.0 reports 220.</summary>
    public const int RequiredRaw = 220;

    /// <summary>Human form used whenever no version could be read.</summary>
    public const string UnknownDisplay = "unknown";

    private WdspEngineVersion(WdspEngineVersionState state, int raw)
    {
        State = state;
        Raw = raw;
    }

    /// <summary>How the probe resolved.</summary>
    public WdspEngineVersionState State { get; }

    /// <summary>
    /// Raw integer straight off <c>GetWDSPVersion</c>, or 0 when the symbol or
    /// the library was unavailable. Logged verbatim so a field report carries
    /// the number the engine actually returned, not just our interpretation.
    /// </summary>
    public int Raw { get; }

    /// <summary>libwdsp is not loadable at all.</summary>
    public static readonly WdspEngineVersion NativeUnavailable =
        new(WdspEngineVersionState.NativeUnavailable, 0);

    /// <summary>libwdsp loaded but predates the <c>GetWDSPVersion</c> export.</summary>
    public static readonly WdspEngineVersion SymbolMissing =
        new(WdspEngineVersionState.SymbolMissing, 0);

    /// <summary>
    /// Classifies a raw <c>GetWDSPVersion</c> return value. Anything at or above
    /// <see cref="RequiredRaw"/> is <see cref="WdspEngineVersionState.Ok"/>;
    /// everything else — including a nonsensical zero or negative — is a
    /// mismatch.
    /// </summary>
    public static WdspEngineVersion FromRaw(int raw) =>
        new(raw >= RequiredRaw ? WdspEngineVersionState.Ok : WdspEngineVersionState.Mismatch, raw);

    /// <summary>Human form of <see cref="Raw"/>: 220 renders as "2.2.0", 211 as "2.11".</summary>
    public string Display => Format(Raw);

    /// <summary>Human form of the version Zeus requires.</summary>
    public static string RequiredDisplay => Format(RequiredRaw);

    /// <summary>
    /// True only for a genuine engine mismatch — a libwdsp that loaded, answered
    /// the version query, and answered with something older than Zeus requires.
    /// A missing symbol or an unloadable library is a capability gap and does
    /// NOT set this flag; those cannot distinguish "old engine" from "no engine".
    /// </summary>
    public bool IsMismatch => State == WdspEngineVersionState.Mismatch;

    /// <summary>Stable lowerCamel token published in diagnostics JSON.</summary>
    public string StatusToken => State switch
    {
        WdspEngineVersionState.Ok => "ok",
        WdspEngineVersionState.Mismatch => "mismatch",
        WdspEngineVersionState.SymbolMissing => "symbolMissing",
        _ => "nativeUnavailable",
    };

    /// <summary>
    /// Match <c>GetWDSPBuildInfo</c> from WDSP 2.2.0 onward. Earlier releases
    /// used two decimal digits, which we retain in reports of stale libraries.
    /// </summary>
    public static string Format(int raw)
    {
        if (raw <= 0) return UnknownDisplay;
        int major = raw / 100;
        int remainder = raw % 100;
        return raw < FirstThreePartRelease
            ? string.Create(CultureInfo.InvariantCulture, $"{major}.{remainder:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{major}.{remainder / 10}.{remainder % 10}");
    }

    /// <summary>
    /// Pure resolution logic behind <c>WdspDspEngine.ResolveEngineVersion()</c>,
    /// with every native touch behind a delegate so it can be exercised without
    /// loading a real library. Order matters: the library has to load before an
    /// export probe means anything, and the export has to exist before the call
    /// is safe to make.
    ///
    /// <paramref name="getVersion"/> is still wrapped defensively — the export
    /// probe and the call are separate operations, and a library swapped
    /// underneath us between them would otherwise throw straight through DSP
    /// start.
    /// </summary>
    internal static WdspEngineVersion Resolve(
        Func<bool> nativeLoadable,
        Func<bool> symbolAvailable,
        Func<int> getVersion)
    {
        ArgumentNullException.ThrowIfNull(nativeLoadable);
        ArgumentNullException.ThrowIfNull(symbolAvailable);
        ArgumentNullException.ThrowIfNull(getVersion);

        if (!nativeLoadable()) return NativeUnavailable;
        if (!symbolAvailable()) return SymbolMissing;

        try
        {
            return FromRaw(getVersion());
        }
        catch (EntryPointNotFoundException)
        {
            return SymbolMissing;
        }
        catch (DllNotFoundException)
        {
            return NativeUnavailable;
        }
    }
}
