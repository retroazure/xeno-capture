# Rust media and devices preview

## Status

This Windows x64 build uses Xeno Capture 0.10.26, engine ABI 14 and the same working tree as the [MJPG and YUY2 preview](PARITY.md). It retains YUY2 preference and the Windows-compatible MJPG decoder. Keep it alongside the previous build. The WPF interface and several managed adapters remain. A full Rust cutover has not passed validation.

| File | SHA-256 |
| --- | --- |
| XenoCapture.exe | `B5DE8124E49C234CAE8677DDD59E58CF470D92247E73AA16C1D8CD1B857318A2` |
| xeno_core.dll | `D513CDC106CE100BB75AC1CE04D06D586BFA5A64E458F3ADA9AB7465315E336F` |

The previous local reports were deleted after measurement. The names below identify the runs that produced the observations. See the [reproduction instructions](README.md) for running fresh tests. A rebuild with the verified .NET 10.0.405 SDK reproduced both hashes. All 38 files in the new Desktop folder were checked, including the preview guide, Android helper and GPU components.

After the rebuild Windows Code Integrity logged event 3077 under VerifiedAndReputableDesktop on both the previous and current unsigned executables. Further fullscreen tests and a Desktop launch check remain blocked. No security settings were changed. For a trusted signed build, sign the first-party native libraries before embedding their hashes, then sign the published executable. Preserve vendor files and signatures.

## Ported paths

| Original area | Rust implementation | Results before the interruption |
| --- | --- | --- |
| AudioMonitor | `audio.rs` owns the event, WASAPI device and render client, PCM buffering, partial reads, silence on underrun and buffer reuse. | Unit checks cover partial packets, overflow and silence. Three concurrent audio stop cycles passed. The host starts the apartment and surfaces failures. |
| Recorder and VideoScaler | `queue.rs` interleaves up to three video and 128 audio leases. `resize.rs` draws GDI+ high-quality bicubic output into a pinned array. | The recording test matched all six CPU pattern hashes against the managed build. UI recordings retained 30, 60 and 120 fps. Each NV12 and YUY2 case at 1080p and 1440p wrote all 180 samples at 60000/1001. Both variants release queued packets when stopped before startup. |
| D3D11 renderer and staging | `resource.rs` creates the hardware device, textures and views. It checks readback lengths, row pitch and format, and unmaps before returning. | Five fixtures, 34 images and all 112 VFG phase errors matched the previous preview. No increase in measured test surfaces. |
| AndroidWinUsb | `usb.rs` selects one registered ADB interface, validates bulk endpoints, sets timeouts and handles transfers, cancellation and cleanup. | Protocol, helper isolation, dynamic FPS and peer checks passed. Unit tests cover descriptor parsing and export resolution. No physical phone was opened. |
| MultimediaScheduling | `scheduling.rs` enters Windows MMCSS, checks the owning OS thread and counts release failures. | The scheduling benchmark restored process affinity, left zero registrations and reported zero failed reversions. Unsupported tasks retained normal scheduling. |
| MainWindow.Preferences | `preferences.rs` reads bounded files with a legacy fallback and replaces the current file using a new sibling temporary file. | Collision, invalid path, 64 KiB boundary and oversized input tests passed. The appearance suite exercised legacy import and delayed saving. The host still serializes the existing JSON model. |
| MainWindow.Display and WindowPlacement | `windows.rs` enumerates displays and positions and restores the original window. | A single Windows capture item followed normal and maximized fullscreen on 1440p180 and 1080p240. All 117 sampled exit frames had zero flashes or missing images. The separate appearance test recorded no exit gap over 25 ms. Discord was not involved. |

## Validation

The original run used `rust-r-final` as the candidate, `rust-r-base` as the previous preview and `rust-r-scaler-ref` for the extra managed recording patterns. Offline Rust formatting, Clippy with warnings denied, 45 unit tests and the separate Media Foundation integration fixture passed. The regular Windows build compiled and passed engine, theme and recording checks. Both a missing engine and the earlier ABI 13 library were rejected before the new executable started its diagnostics.

The shutdown suite covered 64 concurrent capture stops, 12 closes while frames were being submitted and four repeated idle closes. It finished with zero pooled buffers, power requests and Media Foundation workers. It simulated unplugging a device. No HDMI input was reopened for this revision.

The full Windows self-test passed the stages through shutdown and failed the final high-rate test. On the 240 Hz display the 4× camera-pan test averaged 133.19 fps in both builds. A separate new-build run averaged 132.79 fps. The previous build's passing repeat ended at 2× and averaged 124.97 fps. QHD at 180 Hz exercised 2× and 3× only. A 60 fps input requires 240 Hz for 4×.

After rebuilding, all 45 unit tests and three additional Rust timing simulations passed. The simulations show that two sustained slow half-second intervals can trigger 2× fallback. A stable fallback can then retry 4× inside the test's 1.6–4.1 second observation window. A final multiplier snapshot cannot identify the active multiplier throughout the interval. Confirm the transition times in an instrumented live run before assigning a cause or changing the policy. Test thresholds are unchanged.

## Synthetic fullscreen timing

The standard QHD pan averaged 59.96 fps, with a 17.190 ms P99 submission interval. Native fullscreen at 1080p240 delivered 180 real submissions with a 17.861 ms P99 and zero missing source frames. Both runs had zero gaps over 25 ms. The QHD pan lacked a source loss counter.

The 12-second VFG series ran in order `b,c,a,e,f,d,h,i,g` with a 1080p60 NV12 test pattern. The comparison used saved Veyra 2.2.7 CUDA traces 2 and 3 for 1080p 2×, 6 and 7 for 1080p 3× and 5 for 1440p 3×. Veyra used encoded input. Xeno used a synthetic source and also used Frame Warp on QHD. All numbers are app timings, excluding physical scanout.

| Display and mode | Xeno fps | Xeno median P99 | Veyra median P99 | Observations |
| --- | --- | --- | --- | --- |
| 1080p240 VFG 2× | 120.00–120.01 | 8.721 ms | 8.782 ms | All three runs met the cadence check. |
| 1080p240 VFG 3× | 178.87–180.02 | 5.756 ms | 8.193 ms | Runs `f` and `i` missed the strict cadence check. No repeats or gaps over 25 ms. |
| 1440p180 VFG 3× with Warp | 105.10–179.75 | Rejected | 5.829 ms | Run `d` hit eight frame wait timeouts, an 828.131 ms maximum interval and 2× fallback. Run `a` delivered 161.48 fps. Run `g` delivered 179.75 fps. |

The initial nine shutdowns all completed in 58.57–72.13 ms with no live buffers, renderers or connections. The different workloads, QHD fallback and inconsistent delivery preclude claiming a general performance advantage.

## Remaining work

The managed host still owns WPF events and accessibility, capture and render coordination, the packet pool, several SDK adapters, recording worker orchestration, Android authorization and helper launch, installation and the Windows diagnostics. HLSL shaders and native vendor bridges remain. Repeat the alternating QHD runs, check the 4× transitions and verify physical HDMI, phone video, sound, hot unplug, long sessions and sharing before switching the default.
