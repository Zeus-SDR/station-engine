# WDSP 2.2.0 source and Zeus integration

## Pinned sources

Warren Pratt's [WDSP 2.2.0 release](https://github.com/TAPR/OpenHPSDR-wdsp/tree/92e842f90aa903f56f48a5df9a9375cdb1db7c38/wdsp%202.2.0)
is dated 2026-12-15. The source is in `Source/`, beside `README.txt`,
`MD5SUMS.txt` and `WDSP_Guide__Rev_2_2_0.pdf`. The previous baseline is
`wdsp 2.11/Source` (2.1.1). The import preserves the four NNR networks,
which have identical data, and normalizes whitespace in the C sources.
Retain the upstream GPL-2.0-or-later notices.

`GetWDSPVersion` returns 220 and `GetWDSPBuildInfo` identifies the 2.2.0
release. Zeus formats versions from 220 onward as major.minor.patch and
keeps the earlier two-decimal display for previous engines.

## Changes in 2.2.0

- TAPR adds adaptive diversity nulling, 384 kHz broadcast FM, half-band
  resampling improvements and parameter validation. New native capabilities
  do not enable new operator modes automatically.
- The channel, analyzer and filter configuration calls now return status.
  `WdspDspEngine.NativeStatus.cs` keeps the older void ABI for earlier
  libraries. Only configure an RX channel after a successful open and
  activate it after the worker starts.
- The approved PureSignal upgrade brings TAPR's calibration and glitch
  recovery changes. Startup, arming, persistence and calibration defaults
  remain unchanged. Normal tracking uses the adaptive raw-fit test with
  Zeus's low-envelope weighting. Two-tone fast tracking retains the
  consecutive smoothed-fit check. Reset the comparison history when
  switching between the two sample grids.
- TAPR removed the split-float noise blanker exports `xanbEXTF` and
  `xnobEXTF`. Zeus uses the interleaved double interfaces.

NNR model data (raw blob SHA-256, the bytes inside the C array):

- `nnr_model_0.c` (voice Standard): `e1ebfed6f522746b...`, byte-identical to 2.10
- `nnr_model_1.c` (voice Premium): `925fdb6830627d84...`, byte-identical to 2.10
- `nnr_model_2.c` (CW Standard): `bf8bae198ddd3b94c4a1473a4075fa7d28312c839c8f4009a83d7ea9f85090eb`
- `nnr_model_3.c` (CW Premium): `bf6facf2e039eee6b31f2c5eb015eb940ceb8fae3142898928db50ab5a960f67`

## Integration patches to preserve

- `calcc.{c,h}`, `wdsp.h`: `SetPSFastTracking` / `GetPSFastTracking` select
  two-tone-only control-point EMA 0.50 and curve EMA 0.60/0.60. Stock remains
  0.10 and 0.30/0.30 at create/recreate. Preserve selection through LRESET
  and workspace initialization, live alpha updates under `cs_update`, and
  fitter snapshots/EMA synchronization without holding that lock through
  fitting or IQC handoff waits. Pin/anchor EMAs are unchanged. Preserve
  `WDSP_BUILD_PS_FAST_TRACKING_TESTS` and its running-calibrator test.
  The host selects it only while the two-tone generator runs. #3698 briefly
  turned it off because `scheck` rejected about half the fast-tracked fits
  on a G2 into an external amplifier; the envelope-weighted magnitude
  tolerance below removed those rejections.

- `ps_scheck.{c,h}`, `calcc.c` `scheck()`, `tests/ps_scheck_tests.c`: the
  fast-tracking magnitude tolerance is output-referred below x = 0.20
  (`SCHECK_TOL * 0.20 / max(x, 0.04)`, 0.50 at the bottom), because a gain
  change at envelope x moves the output by x times as much and an amplifier
  with memory makes the low-envelope gain two-valued. Stock `SCHECK_TOL`
  rejected fits every ~2 s on a warm amplifier and reset calibration. Phase
  curves and every point at x >= 0.20 keep `SCHECK_TOL`. Preserve the
  standalone helper and its ctest (built with `WDSP_BUILD_OSCTRL_TESTS`).

- `ps_memcorr.{c,h}`, `calcc.{c,h}`, `iqc.{c,h}`, `wdsp.h`,
  `tests/ps_memcorr_tests.c`: opt-in PureSignal memory correction,
  `SetPSMemoryCorrection` / `GetPSMemoryCorrection`, off at create. iqc adds
  `in * beta * d|in|^2/dt` (normalised to a 1 kHz beat) in the RUN state only;
  `pscc` learns the complex `beta` by a joint least-squares fit of the
  memoryless residual on the memory term, the TX/feedback timing skew and a
  gain trim, once per 0.5 s of accepted feedback, at rate 0.08, clamped to
  |beta| <= 0.02. The coefficient is zeroed on LRESET, on any enable change,
  on a feedback-rate change, on a correction restore (`PSRestoreCorr`) and on
  entering LTURNON; MOX drop clears only the window. `mem.hold`, set by a
  restore or LTURNON and cleared only by the next LRESET, keeps the
  estimator off while iqc may run curves calcc did not fit: calcc's worker
  takes the lowest signalled semaphore first, so a fit queued with a restore
  can land after it and must not re-arm the estimator. State lives
  in `CALCC.mem` under `cs_update`; the coefficient reaches iqc through
  `SetTXAiqcMemoryBeta` under the channel's `csDSP` (lock order
  `cs_update` then `csDSP`, never the reverse). With the feature off, `pscc`
  and `xiqc` do no extra work and the corrected output is bit-identical.
  `PSSaveCorr` / `PSRestoreCorr` formats are unchanged (beta is not saved).

- `calcc.c` corr-change worker and `destroy_calcc`: curve ownership and
  teardown. The worker clears calcc's spline pointers (`util.*_spline_restore`
  for a restore, `m/c/s_spline` for a fit) before handing them to
  `SetTXAiqcStart`/`Swap`, because iqc owns them from the store and the call
  then waits for the TX DSP thread. `destroy_calcc` keeps clearing iqc.busy
  until the worker has exited (it used to clear it once and wait 500 ms) and
  frees the restore/save buffers only after that. Upstream freed a restored
  curve twice (and could free workspace a running fit still used) when the TX
  channel closed while a restore or fit was waiting on iqc: reproduced under
  AddressSanitizer with develop's library. Preserve both orderings and
  `ClosingTheTxChannel_MidRestoreOrMidFit_IsSafe`.

- `cfcomp.c`, `wdsp.h`: selectable CFC FFT sizes via `SetTXACFCOMPFftSize`.
  TAPR creates a disabled 4096-point workspace. Zeus applies the selected
  profile (default 16384) before enabling CFC. Preserve profiles through
  workspace rebuilds and copy all display data under the DSP lock. See
  [CFC FFT latency](../../docs/lessons/cfc-fft-latency.md).

- `CMakeLists.txt`, `wdsp_platform.h`, `wdsp_platform_posix.c`: use the
  configured FFTW installation and TAPR's platform and planning wrappers.
  Keep Windows SSE operations guarded for ARM64 and the macOS DSP and
  analyzer thread QoS promotion from #3241.
- `ammod.{c,h}` retains the Zeus broadcast AM processor and adds TAPR's
  accessors. `analyzer.c` retains the max-bin decay floor (#2681).
- `RXA.{c,h}`, `rnnr.c`, `sbnr.c`: existing NR3/NR4 create, process, configure and
  destroy hooks coexist with upstream NNR. Zeus includes both engines in
  `RXAbp1Set` and the training-band bypass path.
  NNR is created disabled. TAPR initializes its output with Q = I and
  sets SNB k2 to 40 (previously 20). The host still applies its AGC hang
  setting on open. Managed code picks the NNR slot from the operator's
  Standard/Premium choice and the mode (CW networks in CWU/CWL only;
  `WdspDspEngine.NnrSlotFor`).
- `TXA.{c,h}`, `bandpass.{c,h}`, `fir.c`, `firmin.{c,h}`,
  `impulse_cache.{c,h}`: preserve Zeus's filter profile, minimum-phase and
  ultra-resolution changes from PRs #1350 and #1366. Keep `WDSP_MAX_NC` at
  262144 and version the cached impulses when the algorithm changes. Call
  `ApplyTXABandpassProfile` at the end of `TXASetupBPFilters`.
- `osctrl.{c,h}`, `tests/osctrl_tests.c`: preserve CESSB bandwidth control and
  deterministic tests from PR #1754, including `SetTXAosctrlBandwidth`.
- `calcc.c`: preserve the existing `psccF` float-IQ wrapper and per-calibrator
  staging buffers inside the now-private struct, allocate and release with the
  calibrator, and retain the realized `SetPSTXDelay` value. Do not import the
  mirror's separate global compatibility-buffer implementation.
- `fm_tone.{c,h}`, `fmmod.{c,h}`, `fmd.{c,h}`, `emph.{c,h}`, `tests/fm_tests.c`:
  Zeus FM extension. TX: `SetTXACTCSSLevel`, DCS encode (`SetTXADCSRun`,
  `SetTXADCSCode`; Golay (23,12) codewords pinned against published vectors),
  `GetTXAFMDeviationPeak`, and `SetTXAFMEmphRun` (a `zeus_bypass` flag in
  `emphp`, independent of the run flag `SetTXAMode` drives). RX: a CTCSS / DCS
  decoder on the raw discriminator with a ramped tone squelch
  (`SetRXAFMToneSquelch`, `GetRXAFMToneStatus`) and `SetRXAFMDeemphRun`. The
  detector state lives outside `calc_fmd`/`decalc_fmd`. Managed callers probe
  these exports for older side-loaded libraries. Packaged runtimes must
  provide every extension in `WdspRuntimeCompatibilityTests`.
- `sip_cursor.{c,h}`, `siphon.{c,h}`, `tests/sip_cursor_tests.c`: Zeus
  contiguous siphon reader. `xsiphon` mode 0 counts written samples,
  `flush_siphon` resets the cursor under the siphon's update lock, and
  `TXAGetaSipBlocksF1` returns each block written since the previous call
  exactly once. The managed TX spectrum feed uses it because `TXAGetaSipF1`
  ("the newest N samples"), called from the fexchange thread, repeated or
  skipped blocks and drew a false floor outside the TX filter.
- `wdsp.h` uses TAPR's public header with the Zeus extensions appended.
  Preserve the success convention of `SetTXACFCOMPFftSize` (one on success)
  when it calls TAPR's `SetTXACFCOMPFFTSize` (zero on success).

## Validation and future upgrades

Build from source for every packaged RID and refresh **all** committed WDSP
libraries together. Source exports alone do not prove the packaged binary.
`WdspRuntimeCompatibilityTests` loads the packaged runtime, verifies every
managed `LibraryImport` entry point (including aliases), requires version 220,
checks both existing NR engines and the NNR exports, and selects each of the
four NNR slots to prove the packaged library carries every network. Run the existing
DSP fixtures, the opt-in NR combination walk and CESSB CTest harness as well as
all repository gates. Check exported-symbol sets against the prior native build.

Hardware validation remains separate: automation uses synthetic audio/IQ and
never keys a transmitter. G2 RX/TX/PureSignal listening and calibration require
an operator; other boards and Raspberry Pi performance require their own bench.
