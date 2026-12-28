# Xeno Capture Rust engine preview

## Status

The [fullscreen timing report](FULLSCREEN-TIMING.md) covers the ABI 15 preview. The [media and devices report](MEDIA-AND-DEVICES.md) covers ABI 14. The [playback and shutdown report](PLAYBACK-AND-SHUTDOWN.md) covers ABI 13. The tables below describe the earlier ABI 7 preview.

### MJPG and YUY2 follow-up

The `mjpg-rust` and `mjpg-managed` builds prefer YUY2 at a matching resolution and nominal frame rate. The Ripsaw HD advertised NV12, MJPG and YUY2 at 1080p60 in that order. Both builds selected YUY2 and delivered 120 frames for each tested format at approximately 60 fps. The regular reader checks also exercise both RGB processing policies on synthetic media.

The original hardware-assisted MJPG conversion failed on the first read with `0x80004005`. A separate probe checked the reader's current native type. Requesting YUY2 or NV12 output switched the input format. The compatible RGB path kept MJPG as the native input and delivered frames. This check counted video frames without displaying or recording them. Live image quality, audio and physical disconnect remain unverified. Local evidence is in `artifacts/veyra-adaptation/mjpg-*-card/results.json`.

The portable Windows executable SHA-256 is `E73E1B10950B4851C17042A58D6D903BDE71A41EED4B9D278A3799241D4C27EA`. The matching Rust engine SHA-256 is `41B99B447B71BA92D31C365E4622E9AEFBB3AF3583E82CDDAC5079E2B33FC296`.

This is a working in-process migration for Windows x64. Keep the regular build available. The preview has a Rust media engine with a managed WPF host, Windows adapters, and native GPU SDK bridges. Full replacement of the host and a hardware parity decision remain open. No external publication is part of this test.

## Reference and scope

The starting point is 0.10.26 at `410dd86a0e61230bb877c6eb53a31ffd37c0e34b` plus the uncommitted Frame Warp and VFG preview. That preview includes the additional shaders, presentation and diagnostic code, preferences, UI, documentation and packaging changes. All those features are included in the comparison. The portable folders and raw diagnostic reports below are local to `artifacts/veyra-adaptation`. They are excluded from Git.

| Build | SHA-256 |
| --- | --- |
| Original Frame Warp + VFG executable, combo-g | `E2F82A41D3245312247D1FBD7F064B6D43A51D611F50D79CC03BAF4ED50C6C9B` |
| Rebuilt managed reference with the extra diagnostics, rust-reference-final | `4477B0F027BB54ACE89F97FD729716AB913C3D988CFB7F8CD8178E934C24AD73` |
| Rust preview executable, rust-i | `03FBDEED0F38027ED74F04EC61F2738CA37B5969A621C05A25A93D4AF3F70C9D` |
| Rust core, ABI 7 | `0E114D5A2E3CB415CF3090C5A500DC476A3046DA71CB89E1EF0FF2BE849B8602` |

The previous installation and its preferences remain in place. The preview reads the existing settings when its own file is absent. It writes to `%LOCALAPPDATA%\XenoCaptureRust\settings.json`. Both variants retain the chosen recording directory, per-user GPU installations and existing Android credentials. Close the preview before switching back to the original build on a capture card that permits only one session.

## Coverage by path

Evidence names in this table use the prefix `rust-i-` and the file `results.json` unless specified. The corresponding engine, GPU, Warp and input reference reports use `rust-reference-final-`. Diagnostics use generated media. An application check establishes only the behavior it exercises.

| Original caller | Rust responsibility | Exercise and result | Remaining work |
| --- | --- | --- | --- |
| App, MainWindow.Preferences, MainWindow.Preview | controls and policy translate saved IDs, legacy duplicate modes, profiles, visibility, resolutions and motion choices | engine and theme/appearance-result.txt passed. The two builds agreed on 5,040 combinations of generator, quality, motion and control flags. An interpolation selection exposes the independent Warp checkbox. Standalone prediction and Original frames only keep their separate behavior. | C# owns JSON, WPF bindings, the dialog and file handling. Preserve startup with enhancement defaults reset. |
| CaptureDevices, MediaCaptureBackend, WindowCaptureBackend | devices enumerates activations, opens the selected source and orders its native formats. media verifies layout, stride, capacity and direction before copying. | inputs compared metadata in memory, finding two video and six audio entries in both scans. No source was opened by this test. engine covers NV12, YUY2, BGRA, padding, invalid sizes and conversion. record uses the actual MF reader for generated files. | Managed callbacks, packet pool, driver setup, cancellation and session synchronization remain. Live HDMI, source activation, audio routing and USB disconnect need physical checks. |
| FramePresentation, Direct3DHost source and generation paths | clock, generation, motion and policy implement source clocks, fractional epochs, phase preparation and release, timing correction, multiplier limits, recovery and warp confidence. windows owns the native wait implementation. | engine matched 43,200 synthetic clock steps. native fullscreen on 1080p240 delivered 180 real submissions, no generated images, no missing inputs and no gap over 25 ms. P99 was 17.913 ms. life passed source priority and restoration. | The host still orchestrates render-thread events and activation. Standard modes, deliberate load and VFG are measured separately below. |
| D3DPreview, camera pan, duplicates and frame interpolation | output owns the wait handle, swap chain, credit, resize, offscreen surfaces, readback copy, frame counts and statistics. gpu handles upload, dispatch, draw, Present and VFG input reuse. image handles pan, repeats, cut history, smart scale and conversion. | gpu matched 34 PNGs by SHA-256 and had zero static HUD differences. Measured frame surfaces were 30,787,200 bytes at 1080p in both builds. pixels matched standalone and combined Warp, all three horizontal phase errors were zero. Diagonal error remained 9.75 in the test metric. | Device creation, some shader state, provider loading, history lifetime and diagnostics remain managed. Arbitrary pans, occlusions and subtitles in games need visual comparison. |
| D3DPreview provider partials and GPU bridges | policy and controls validate DLSS, DLAA, VSR, Smart, double pass, quality, model, input and target selections. gpu invokes the installed VFG implementation. | vfg passed model and layout reuse checks. The verified warped pan had 0.95 mean error against the shifted target and 15.76 against the unshifted one. GPU checks include software fallback, late phase, cuts, 30-in-60 and history reset. | HLSL, vendor runtimes and C++ bridges remain. The optional installer stays in the Windows host. Timing and visual quality depend on the actual device. |
| Recorder, MainWindow.Recording, AudioMonitor | recording creates and submits MF samples. media controls queue and timestamp policy. audio owns WASAPI playback. devices calculates PCM peaks. | record had no dropped frames at 30, 60 and 120 FPS. Each NV12 and YUY2 recording at 1080p and 1440p retained 180 of 180 frames at 60000/1001. Resize color and aspect passed. shutdown preserved an existing recording and finalized a disconnect. | C# owns recorder and endpoint configuration, dispatch, queue storage, and snapshot file I/O. Headphone listening, low disk space and long A/V drift are unverified. |
| AndroidAdbConnection, AndroidUsbCaptureBackend | phone validates protocol lengths, header magic and legacy checksum handling. media chooses the phone profile. | android passed USB protocol, private peer and helper, isolation, stop while waiting and dynamic FPS checks. The report explicitly marks physicalPhone false. | WinUSB I/O, user authorization, key operations, secure pipes, helper launch, volume UI and rotation still need a connected phone. |
| MainWindow, FullscreenWindowPop, Direct3DHost | window owns viewport fit, motion samples and docking geometry. windows queries refresh and holds the display awake. | share used one Windows capture item through four normal or maximized exits on both displays. All 118 exit samples had no missing frames or flashes. theme checked motion on and off, interrupted exit, cross-display animation and shared handle identity. | WPF/XAML, accessibility, input, window chrome, sounds, display selection, feedback and system snap behavior remain in the host. Discord and a physical 4K monitor were not tested. |
| Lifecycle, packaging and shutdown | Rust COM and handle owners release native resources. The host verifies the exact Rust DLL digest and checks ABI sizes before startup. | shutdown covered 64 concurrent capture stops and 12 closes while submitting. Power requests, pooled buffers and MF workers all ended at zero. integrity rejected missing and inert replacement DLLs before engine startup. All 38 Desktop files were verified, including the preview guide. desktop-engine matched the reference. | Test long sessions, suspend/resume and real device loss before any cutover. Public release packaging and licensing review remain separate. |

## Validation

The offline Cargo workspace has zero third-party crates. Formatting, Clippy with warnings denied, 22 unit tests, locked release compilation and both Windows publish variants passed. The executable and companion files were staged from the local standalone toolchain and verified Android package. No Veyra files were added. See [local build and comparison instructions](README.md) for reproduction. Keep licensed local components and recordings out of any public source or release payload.

The previous candidate G passed the full application self-test. Candidate H moved DXGI output ownership into Rust and adjusted the 2× cadence on 180 Hz. It failed one two-second prediction throughput assertion. The diagnostic requires more than 26 real and five predicted submissions per second. Its failure report did not save which counter fell short. Candidate I adds device discovery, PCM meters, option rules and their corresponding checks. Its results are tracked separately.

## Final preview timing

The tests use an RTX 5070 Ti with driver 621.47. An NV12 test pattern pans at 1080p60. Each fullscreen run warms up for 1.5 s and measures 12 s. FHD is 1920×1080 at 240 Hz. All other results are 2560×1440 at 180 Hz, including the 2160p processing test. Frame times are app submission intervals in milliseconds. Age is the P95 age of real input at submission. Warp is an overlapping count. Gaps exceed 25 ms. Waits are frame-slot timeouts.

Read each row from `rust-i-<run>/results.json` with [Read-Pan.ps1](Read-Pan.ps1). Run order was j, a, d, k, b, e, l, c, f, i, g, h, std, dlss, dlaa, fast, adaptive, rife, dlssg, standalone, ai and plain. GPU utilization sampled between runs varied from 2% to 76%. Three consecutive 1080p 3× requests started at 54–68% load. A lower multiplier is marked explicitly.

| Run | Requested and effective mode | FPS | Real | Gen | Pred | Warp | Repeats | P50 | P95 | P99 | Max | Age | Gaps | Waits |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| j | QHD VFG 2× | 120 | 720 | 720 | 0 | 0 | 0 | 8.472 | 8.603 | 8.700 | 9.048 | 10.165 | 0 | 0 |
| k | QHD VFG 2× | 120.01 | 720 | 720 | 0 | 0 | 0 | 8.460 | 8.714 | 9.047 | 9.129 | 10.553 | 0 | 0 |
| l | QHD VFG 2× | 117.66 | 707 | 705 | 0 | 0 | 0 | 8.233 | 11.759 | 16.166 | 17.209 | 30.326 | 0 | 0 |
| a | QHD VFG 3× + Warp | 180 | 720 | 1440 | 0 | 2160 | 0 | 5.555 | 5.560 | 5.597 | 5.855 | 19.075 | 0 | 0 |
| d | QHD VFG 3× + Warp | 180 | 720 | 1440 | 0 | 2160 | 0 | 5.555 | 5.559 | 5.582 | 5.895 | 21.717 | 0 | 0 |
| g | QHD VFG 3× + Warp → 2× | 111.14 | 673 | 661 | 0 | 1201 | 0 | 8.567 | 14.624 | 18.703 | 20.765 | 33.084 | 0 | 2 |
| b | FHD VFG 2× | 119.92 | 720 | 719 | 0 | 0 | 0 | 8.467 | 8.644 | 9.722 | 16.660 | 10.200 | 0 | 0 |
| e | FHD VFG 2× | 119.92 | 720 | 719 | 0 | 0 | 0 | 8.477 | 8.620 | 8.928 | 22.505 | 10.173 | 0 | 0 |
| h | FHD VFG 2× | 119.33 | 716 | 716 | 0 | 0 | 0 | 8.428 | 11.121 | 14.309 | 20.389 | 24.914 | 0 | 0 |
| c | FHD VFG 3× → 2× | 119.51 | 717 | 717 | 0 | 0 | 0 | 8.342 | 11.116 | 15.165 | 20.410 | 21.450 | 0 | 0 |
| f | FHD VFG 3× → 2× | 118.71 | 712 | 712 | 0 | 0 | 0 | 8.347 | 11.947 | 15.286 | 20.367 | 27.296 | 0 | 0 |
| i | FHD VFG 3× → 2× | 118.59 | 712 | 711 | 0 | 0 | 0 | 8.376 | 11.129 | 15.191 | 20.652 | 22.263 | 0 | 0 |
| std | Standard | 60 | 721 | 0 | 0 | 0 | 0 | 16.568 | 17.114 | 17.193 | 17.290 | 0.584 | 0 | 0 |
| dlss | DLSS K at 1440p | 60 | 720 | 0 | 0 | 0 | 0 | 16.574 | 17.166 | 17.360 | 20.404 | 1.141 | 0 | 0 |
| dlaa | DLAA K at native 1080p | 60 | 720 | 0 | 0 | 0 | 0 | 16.573 | 17.126 | 17.303 | 17.427 | 1.067 | 0 | 1 |
| ai | Video SR Ultra at 2160p | 60 | 720 | 0 | 0 | 0 | 0 | 16.551 | 17.136 | 17.219 | 19.666 | 0.719 | 0 | 0 |
| standalone | Warp only | 107.14 | 720 | 0 | 566 | 0 | 0 | 9.448 | 13.192 | 14.077 | 14.264 | 4.645 | 0 | 0 |
| fast | VFG 3× + Warp, fast turns → 2× | 101.34 | 671 | 545 | 0 | 867 | 0 | 8.803 | 16.121 | 20.524 | 32.320 | 32.886 | 6 | 0 |
| adaptive | Adaptive 3× + Warp | 125.45 | 647 | 858 | 0 | 1166 | 0 | 8.302 | 12.464 | 12.554 | 13.063 | 35.784 | 0 | 0 |
| plain | VFG 3× → 2× | 111.08 | 680 | 653 | 0 | 0 | 0 | 8.489 | 15.772 | 20.380 | 20.640 | 30.561 | 0 | 0 |
| rife | RIFE 2× + Warp | 112.37 | 688 | 660 | 0 | 1232 | 0 | 8.983 | 13.468 | 16.020 | 16.179 | 33.389 | 0 | 0 |
| dlssg | DLSS-G 2× + Warp | 105.3 | 700 | 563 | 0 | 1063 | 1 | 8.950 | 16.542 | 17.061 | 17.215 | 31.736 | 0 | 0 |

Only the fast-turn run used the independent device clock. It counted **49 missed source frames**. Other runs do not establish zero capture loss. The DLAA result on candidate G included a 31.54 ms gap. Neither H nor I reproduced that gap. The latest DLAA run still had one frame-slot timeout. The standard, DLAA, DLSS and AI runs did not provide enough consecutive refresh data for a display timing conclusion.

## Approximate Veyra comparison

The skill's `compare_vfg.py` read local `combo-veyra-<number>/timing` traces for Veyra 2.2.7 CUDA VFG. Trial 1 used DirectML and is excluded. The comparison uses a matching pan, resolution and refresh rate. Veyra played an encoded file and Xeno used a paced NV12 generator. The Veyra traces measure Present completions and Xeno timestamps its callbacks immediately after Present. The runs occurred at different times with different GPU load. Veyra did not use Xeno's additional warp pass. These measurements do not measure physical scanout or controller latency.

| Output | Rust P99 median and range, ms | Veyra P99, ms | Interpretation |
| --- | --- | --- | --- |
| 1440p180, 2× | 9.047 (8.700–16.166) | 8.825, trial 4 | Veyra's single interval percentile was lower. |
| 1440p180, 3× with Xeno Warp | 5.589 (5.582–5.597), two qualifying runs | 5.829, trial 5 | The two full-rate samples were tighter. A third run fell to 2× and was rejected by the comparison tool. |
| 1080p240, 2× | 9.722 (8.928–14.309) | 8.782 (8.742–8.823), trials 2 and 3 | Veyra was tighter. |
| 1080p240, 3× | All three initial requests fell to 2× | 7.489 and 8.898, trials 6 and 7 | Inconclusive. Veyra trial 7 also had rejected pairs and averaged 142.72 FPS. |

The earlier G and H 1440p180 2× groups ran in G/H, H/G, G/H order. P99 medians were 9.414 and 8.688 ms. H kept 120 FPS deadlines on the same timeline between vertical blanks and queued verified CUDA work earlier. One H sample had a 25.24 ms gap. This comparison included the switch to Rust DXGI ownership. It cannot isolate the effect of scheduling alone. The I results show that pressure on the GPU can outweigh those improvements.

## Alternating runs against the original implementation

The 1080p240 follow-up requested NVIDIA VFG 3× on both executables under concurrent GPU load. Folders use the prefixes `rust-reference-final-paired` and `rust-i-paired` with run numbers 1 to 3. Test order was managed then Rust, Rust then managed, managed then Rust. Immediately before each launch the GPU reported 75%, 80%, 57%, 55%, 54% and 58% utilization respectively. This was an observational test without fixed background load.

| Variant | Run | Actual | FPS | Real | Generated | P99 ms | Maximum ms | P95 age ms |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Managed | 1 | 2× | 118.72 | 714 | 711 | 14.403 | 19.411 | 25.673 |
| Rust | 1 | 2× | 117.98 | 709 | 707 | 16.579 | 20.393 | 27.204 |
| Rust | 2 | 2× | 119.42 | 717 | 717 | 14.984 | 19.459 | 28.283 |
| Managed | 2 | 2× | 119.76 | 718 | 718 | 14.094 | 18.772 | 23.339 |
| Managed | 3 | 2× | 118.93 | 715 | 713 | 15.249 | 20.061 | 26.975 |
| Rust | 3 | 2× | 119.67 | 720 | 717 | 14.249 | 19.329 | 28.115 |

None reported a repeat, frame wait timeout or interval over 25 ms. All six were explicitly limited by presentation and therefore ineligible for a 3× win. The Rust median P99 was 14.984 ms against 14.403 ms for managed. Median source age at P95 was 28.115 ms against 25.673 ms. This result warrants further profiling before changing the default.

For the hardware optical flow microbenchmark, the first cold launch of each executable gave a warm 1080p analysis mean of 0.813 ms managed and 0.986 ms Rust. Four further pairs alternated order at 72–76% background GPU load. The means for runs `gpu2` through `gpu5` were 2.908, 1.546, 1.708 and 0.801 ms managed and 2.384, 3.100, 2.350 and 2.415 ms Rust. Each comprises ten timed pairs including GPU completion. Both implementations accepted all ten motion pairs in each run, with zero HUD differences. The timing spread and the slower Rust samples prevent certifying performance parity.

The first `rust-i-self` run stopped at the 30-to-60 FPS assertion. The separate `rust-i-repeat` frame generation suite passed with 30.00 real input FPS, 60.24 output FPS and 27.51 predicted FPS in the separate prediction stage. The high-rate checks measured 119.99 FPS at 2× and 155.20 FPS at 3×. A 4× request reduced to 2×. The earlier failure remains part of the record.

## Repeat with other GPU work paused

The full `rust-i-self2` rerun finished with PASS. Other GPU work paused during this run, before its motion tests. Input and output measured 30.00 and 60.00 FPS. In the separate prediction stage, source and predicted rates were 30.01 and 19.00 FPS. The high-rate checks delivered 119.99 FPS at 2× and 179.98 FPS at 3×. The 4× request was still limited to 2×. These checks use the camera pan path. The recording round trip decoded 90 video frames and 141 audio packets. WASAPI accepted 5,760 synthetic test frames. Power requests, MF workers and pooled buffers all returned to zero. This is a successful repeat with a different load, so the earlier failure under load still matters.

### Comparison after the pause

The installed Veyra 2.2.7 CUDA traces are the same ones described above. The Xeno results below use the verified Desktop payload, with fresh report folders under `rust-i-quiet*`. The requested modes, display selection, 1.5 s warmup and 12 s measurement are the same as the initial series. The run order was c, a, j, b, f, d, k, e, g, i, l, h, fast. Pre-launch GPU samples ranged from 1% to 31%. The additional 1080p 2× run, `verify2`, came after the separate shutdown investigation.

| Output | Rust P99 median, ms | Rust range, ms | Saved Veyra P99, ms | Limit |
| --- | ---: | ---: | ---: | --- |
| 1440p180, VFG 2× | 8.729 | 8.703–9.018 | 8.825 | Small gap within the spread. |
| 1440p180, VFG 3× with Xeno Warp | 5.599 | 5.567–5.613 | 5.829 | All three Xeno runs delivered all 2,160 submissions. One Veyra sample. |
| 1080p240, VFG 2× | 8.709 | 8.701–10.236 | 8.782 | Only complete windows included. Two separate shutdown timeouts and an incomplete window remain open. |
| 1080p240, VFG 3× | 5.648 | 5.609–5.938 | 8.193 | Xeno was also below Veyra's better 7.489 ms trial. One Xeno run delivered 1,438 of 1,440 expected intermediates. |

Every complete repeat below had zero recorded repeats, frame wait timeouts and gaps over 25 ms. Source clocks and display refresh coverage remain distinct. The final column is the P99 number of refreshes between consecutive DXGI samples. During the independent-clock fast turns Xeno delivered 720 real and 1,440 generated images with zero missed inputs, compared with 49 misses in the loaded run. Input age stayed higher with interpolation than standard playback.

| Run | Seconds | FPS | Real | Gen | Warped | P50 | P95 | P99 | Max | Age | Refreshes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| quietj | 11.992 | 120 | 720 | 720 | 0 | 8.4618 | 8.6262 | 9.0177 | 9.0884 | 10.1863 | 2 |
| quietk | 11.991 | 120 | 720 | 720 | 0 | 8.4326 | 8.6189 | 8.7033 | 8.8921 | 10.1992 | 2 |
| quietl | 11.991 | 120.01 | 720 | 720 | 0 | 8.4565 | 8.6227 | 8.7295 | 9.087 | 10.209 | 2 |
| quieta | 11.994 | 180.01 | 720 | 1440 | 2160 | 5.555 | 5.5594 | 5.6132 | 5.8463 | 24.575 | 1 |
| quietd | 11.994 | 180 | 720 | 1440 | 2160 | 5.555 | 5.5602 | 5.5987 | 5.9638 | 19.8646 | 1 |
| quietg | 11.993 | 180.02 | 720 | 1440 | 2160 | 5.5549 | 5.5595 | 5.5666 | 5.8097 | 16.9952 | 1 |
| quietb | 12 | 120 | 720 | 721 | 0 | 8.4811 | 8.5867 | 8.7011 | 9.7029 | 10.1694 | 3 |
| quiete | 12.008 | 120 | 721 | 721 | 0 | 8.4768 | 8.5767 | 8.7086 | 9.0661 | 10.1812 | 3 |
| verify2 | 11.991 | 120 | 720 | 720 | 0 | 8.4562 | 8.6863 | 10.2362 | 18.3389 | 10.5412 | 3 |
| quietc | 12.007 | 179.98 | 721 | 1441 | 0 | 5.5551 | 5.5607 | 5.6483 | 5.7692 | 30.3545 | 2 |
| quietf | 11.993 | 179.85 | 720 | 1438 | 0 | 5.555 | 5.5647 | 5.9376 | 9.8447 | 27.3371 | 2 |
| quieti | 12 | 179.91 | 720 | 1440 | 0 | 5.5552 | 5.5632 | 5.6093 | 7.8151 | 33.3513 | 2 |
| quietfast | 11.994 | 180.01 | 720 | 1440 | 1980 | 5.555 | 5.5593 | 5.5811 | 5.7838 | 28.5776 | 1 |

**Unresolved 1080p 2× behavior.** The `quieth` and `quietconfirm` attempts ended with a timeout in MeasurePan. Timing and the exception match the eight-second close wait. The trace lacks a lower-level cause. In between, `quietretry` reported 119.74 FPS, but the 798 accepted frames spanned only 6.656 seconds. There were 170 frame wait timeouts. The reporting tool now flags truncated windows even when the average FPS looks healthy. The final paired check completed on both builds with no wait timeouts. Its managed P99 was 8.822 ms and Rust was 10.236 ms. Keep both failed reports and the incomplete report out of timing medians and in the reliability record.

In three alternating lower-load `quietgpu1` through `quietgpu3` trials, mean GPU analysis times for 1080p were 0.801, 0.753 and 0.723 ms for Rust versus 1.007, 0.950 and 0.710 ms for managed. All used hardware flow and each accepted ten of ten motion pairs. This lower-load result differs from the earlier stress runs. No cross-app or universal performance advantage has been established.

### ABI 7 decision

Retain the managed build and keep Rust opt-in. Before making it the default, isolate the intermittent 1080p 2× presentation and close failures, check real HDMI and Android playback, measure sustained operation and profile the slower loaded cases with matched GPU headroom. The window host, asynchronous capture and render coordination, settings persistence, parts of GPU resource management, Android transport and approval, installer and application diagnostics are still managed. They require further porting and verification for an all-Rust application.
