# Xeno Capture Rust engine preview

This side-by-side build keeps Xeno's window, settings schema, controls, capture providers and optional GPU components. The same application process loads a Rust library for the media engine. The Windows host is still built with C# and WPF. See [migration status](PARITY.md) for what runs where.

## Run locally

Keep the entire folder together and run XenoCapture.exe. Windows x64 only. The executable verifies the packaged xeno_core.dll before startup. A missing or mismatched engine stops startup. Restore both files from the same package if this occurs.

The preview reads an existing Xeno configuration on first use. It saves changes to %LOCALAPPDATA%/XenoCaptureRust/settings.json. The regular Xeno Capture build continues using its original preferences. Preview recordings still use the chosen recording folder. Optional installed GPU runtimes and the existing Android debugging authorization belong to the same Windows account. The preview does not install a runtime or change phone authorization at startup.

Frame Warp remains an experimental video prediction feature. Choose an interpolation mode to enable its checkbox, or select standalone Frame Warp. Original frames only pauses generation. A displayed FPS counter measures submissions and cannot establish physical input latency. Use the original build if a particular capture device or provider behaves differently.

## Build and test

Start with the Windows build prerequisites in the [project README](../README.md), including Visual C++ and the Windows SDK. The default profile needs no vendor SDK. See [optional GPU setup](../README.md#optional-gpu-setup). Install the stable x64 MSVC Rust toolchain, rustfmt and Clippy. The Cargo workspace uses the standard library only. Run these commands from the repository root in PowerShell.

```powershell
cargo fmt --manifest-path rust/Cargo.toml --all -- --check
cargo clippy --manifest-path rust/Cargo.toml --locked --offline --all-targets -- -D warnings
cargo test --manifest-path rust/Cargo.toml --locked --offline
./build.ps1 -Rust -Standalone
./build.ps1 -Standalone
```

Add the same verified scrcpy archive through -AndroidUsbArchive to both commands for phone support. Build into clean folders. The Rust output goes to artifacts/rust-open-standalone. The reference goes to artifacts/open-standalone. Changes to the Rust library require republishing the Windows executable to refresh the embedded digest.

### Packaging for Windows Application Control

See the [code signing policy](../SIGNING.md) for SignPath preparation and release checks.

Ordinary local builds are unsigned. The SHA-256 checks in the executable bind it to its native libraries. They do not give Windows a trusted publisher identity. Keep Windows security policies in place. Follow [Microsoft's guidance on signing for Smart App Control](https://learn.microsoft.com/en-us/windows/apps/develop/smart-app-control/code-signing-for-smart-app-control) and use your organization's trusted signer.

**Windows certificate store workflow**

Use the [Windows SDK signing script](../tools/New-SignedXenoBuild.ps1) from a clean, trusted checkout. The preflight checks Microsoft SignTool and counts eligible signing certificates without displaying account details. It performs no signing.

```powershell
./tools/New-SignedXenoBuild.ps1 -CheckOnly
```

An individual publisher in the EU or UK can look at [Certum Standard Code Signing](https://www.certum.eu/en/code-signing-certificates/). Choose a provider that supports Windows SignTool and makes the signing certificate available in the current user's Personal store. Complete identity verification directly with the issuer. Keep the key in the provider's protected environment. Consult the issuer about eligibility before choosing an open-source offer for a package containing proprietary GPU components.

After issuance, verify the SHA-256 fingerprint of the public certificate with the issuer. Use its 64 hexadecimal digits as `$publisher`. Set `$tsa` to an approved HTTPS RFC 3161 timestamp URL without credentials. The signing operation contacts the timestamp authority and may require approval through the provider's app or token. It sends a digest for timestamping. The script does not export a private key.

```powershell
./tools/New-SignedXenoBuild.ps1 -PublisherSha256 $publisher -TimestampUrl $tsa
```

Include `-AndroidUsbArchive` with the verified archive to package Android support. Only distribute `artifacts/rust-signed-standalone` after the final verification succeeds. The staging folder contains an executable built before its DLLs were signed. The script refuses to reuse either output folder. Test the final package with the intended Windows policy enabled.

**External signing service workflow**

1. Make a clean Rust standalone build. Copy only `xeno_core.dll` and `gpu/XenoFlowBridge.dll` to a new staging folder with the same relative paths. Sign and timestamp each with the same trusted signing certificate. Leave vendor files unchanged.
2. Set `$signed` to that folder and `$publisher` to the independently verified SHA-256 fingerprint of the public signing certificate (64 hexadecimal digits). Run `./build.ps1 -Rust -Standalone -SignedNativeDirectory $signed -PublisherSha256 $publisher`. Include `-AndroidUsbArchive` if needed. The script checks embedded signatures and the certificate, publishes into a fresh `artifacts/rust-signed-standalone` folder, and compares the published DLL hashes against the staged files.
3. Sign and timestamp the resulting `XenoCapture.exe` last. Run `./tools/Test-XenoSignatures.ps1 -Directory artifacts/rust-signed-standalone -PublisherSha256 $publisher`. Verify the complete package, including third-party components, on a machine with the intended policy enforced. An accepted first-party signature alone cannot establish that the policy permits every dependency.

The external workflow uses `build.ps1` and `Test-XenoSignatures.ps1` for packaging and verification only. Changing any signed library requires republishing and signing the executable again.

### Diagnostic comparison

Use separate, new diagnostic folders with each executable. Run the tests sequentially. The comparison script reads output only. Substitute a fresh prefix on each run.

```powershell
foreach ($variant in 'open-standalone','rust-open-standalone') {
    $app = (Resolve-Path "artifacts/$variant/XenoCapture.exe").Path
    $prefix = Join-Path $PWD "artifacts/$variant-check"
    foreach ($test in 'engine','gpu','pixels') {
        $folder = "$prefix-$test"
        if (Test-Path -LiteralPath $folder) { throw 'Use a fresh prefix.' }
        $arguments = if ($test -eq 'engine') { @('--engine-tests') } else { @('--framegen-tests') }
        $arguments += '"' + $folder + '"'
        if ($test -eq 'gpu') { $arguments += '--gpu-only' }
        if ($test -eq 'pixels') { $arguments += '--warp-pixels' }
        $p = Start-Process -FilePath $app -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
        if ($p.ExitCode -ne 0) { throw "$variant $test failed." }
    }
}
./rust/Compare-Playback.ps1 -Reference artifacts/open-standalone-check -Candidate artifacts/rust-open-standalone-check
```

The same machine and GPU are important for exact pixel comparisons. The comparison checks the five engine fixtures, hardware flow selection, HUD, motion, scene cuts, surface allocation, GPU images and Warp phases. A timing comparison requires separate runs.

Run `--input-tests` in a fresh directory to compare the device list in memory with the original Media Foundation scan. This check enumerates metadata without activating an input. Its report contains counts only. Avoid connecting and removing devices between scans. The recording checks compare the format list for each synthetic MP4 with the managed reader.

Run `--self-test`, `--recording-tests`, `--android-usb-tests`, `--theme-tests`, `--window-capture-tests <directory> --share-fullscreen` and provider-specific tests separately. Keep the hardware checklist open until a physical HDMI and phone session has been tested. Packaging and public redistribution require the existing project checks and third-party notices.

## Checking presentation timing

The optional `--ripsaw-formats <fresh-dir>` check opens a single Ripsaw video input. Disconnect the preview first and keep HDMI active. It counts 120 frames each for MJPG and YUY2 when advertised. It reports the default selection, output layouts, delivery rates and any failures in `results.json`. Check the `passed` field. It does not open audio, display the input or save frames.

For an additional capture test use the generated MP4 from the reader diagnostic. The Rust integration test opens it as an IMFMediaSource, exercises the capture callback, checks RGB and PCM negotiation and cancels outstanding requests. It uses no camera or microphone. The normal Cargo suite skips this test because it needs the generated recording and Windows Media Foundation.

```powershell
$folder = Join-Path $PWD ('artifacts/reader-' + [guid]::NewGuid().ToString('N'))
$app = (Resolve-Path 'artifacts/rust-open-standalone/XenoCapture.exe').Path
$p = Start-Process -FilePath $app -ArgumentList '--self-test', ('"' + $folder + '"'), '--reader-only' -WindowStyle Hidden -PassThru -Wait
if ($p.ExitCode -ne 0) { throw 'Reader fixture failed.' }
$recording = @(Get-ChildItem -LiteralPath $folder -File -Filter 'encoder-test-*.mp4')
if ($recording.Count -ne 1) { throw 'Expected one generated recording.' }
$env:XENO_READER_FIXTURE = $recording[0].FullName
cargo test --manifest-path rust/Cargo.toml --locked --offline --test reader -- --ignored
```

Run `--self-test <fresh-dir> --reader-only` for the synthetic MP4 decode and 16 asynchronous open, read, cancel and close cycles. The Rust build uses the same Media Foundation callback and sample lock as capture. Run `--shutdown-tests <fresh-dir>` for close races, lost inputs, stale callbacks and buffer lifetime.

## Media and desktop checks

Use the two builds from the same source revision. Run each command separately in a new diagnostic directory. Replace the prefix in the example with the path before the indicated suffix. These checks use generated video. Phone tests need the packaged helper. A physical phone is unnecessary.

| Suffix | Arguments | Build |
| --- | --- | --- |
| `-record` | `--recording-tests <dir>` | Both |
| `-shutdown` | `--shutdown-tests <dir>` | Candidate |
| `-sched` | `--scheduling-benchmark <dir>` | Candidate |
| `-android` | `--android-usb-tests <dir>` | Candidate |
| `-share` | `--window-capture-tests <dir> --share-fullscreen` | Candidate |
| `-theme` | `--theme-tests <dir>` | Candidate |
| `-native` | `--presentation-tests <dir> --native-pacing-only` | Candidate |

```powershell
./rust/Compare-Media.ps1 -Reference artifacts/managed -Candidate artifacts/preview
```

For high-refresh tests run `--framegen-tests <dir> --high-rate-only` on the fastest monitor. Add `--1440p-output` in a separate run for QHD. Inspect failed runs as well as passes.

```powershell
./rust/Read-HighRate.ps1 -Directory @('artifacts/fastest','artifacts/qhd') | Format-Table
```

The report distinguishes a lower active multiplier from reaching the requested rate. The stricter 1% review flag examines both total and generated FPS. A final multiplier is a snapshot. It cannot establish how long each multiplier was active inside the measurement.

## Provider and pacing checks

The Rust build binds the verified Video Effects modules directly for VFG and super resolution. The reference build uses the C++ bridge. Both need the existing per-user runtime. Use `--framegen-tests <fresh-dir> --vfg-only`, `--upscaling-tests <fresh-dir> --effects-only` and `--upscaling-tests <fresh-dir> --double-sr` with separate folders. Check each phase's image error as well as model and layout reuse.

Use the same display and provider settings for each group. Run `--presentation-tests <fresh-dir> --benchmark-pan` for standard playback. Add `--vfg-3x --frame-warp` to check VFG with prediction. Use `--secondary-display` to target the other screen. Alternate the two builds and keep failed reports and fallback runs. Monitor GPU utilization before each launch.

To reproduce GPU contention, run `--presentation-tests <load-dir> --gpu-load` in a separate process. It submits 4K enhancement batches of 12 draws for 21 seconds and waits for each batch to finish. Start the pan as soon as the load report directory contains `stage.txt`. Use the same load executable for both builds. Check the completed draw counts and any unrelated GPU activity before comparing. The load test never opens a physical input. For irregular delivery add `--clock-pan` to the pan command.

Pan diagnostics write `shutdown.json` independently of the frame report. A missing shutdown report on a new run, an eight-second timeout, an active connection, a live renderer or a retained packet invalidates the run. Older reports without these counters show a blank shutdown time.

```powershell
./rust/Read-Pan.ps1 -Report @('artifacts/a/results.json','artifacts/b/results.json') -Vfg 3 -CombinedWarp
```

The reader checks the actual provider, multiplier, Warp use and presentation counts in each 1080p60 synthetic pan. A run with less than 11.9 seconds between its first and last submissions is incomplete, even when its average looks normal. It flags a cadence check if the average is more than 0.1 FPS below target, the generated count differs by more than one pair, or the report has repeats, drops, frame wait timeouts or gaps over 25 ms. These are review prompts. Compare frame age, interval tails and image quality before making any performance claim. A blank dropped or refresh count means the test lacked that measurement.
