# Rust playback and shutdown verification

This Windows x64 build keeps the WPF interface and uses an in-process Rust engine. It remains a side-by-side preview. The previous Desktop build and the regular application are independent. There is no installer, replacement of system components or change to GPU scheduling priority.

## What moved into Rust

| Entry point | Ownership in this build | Evidence and limitations |
| --- | --- | --- |
| MediaCaptureBackend and SourceReaderCallback | `input.rs`, `format.rs` and `reader.rs` handle reader creation, format negotiation, the IMFSourceReaderCallback, one pending sample, cancellation, bounded flush and contiguous buffer lifetime. Each worker retains its cancellation handle until the read returns. | The input lists agreed on two video and six audio devices. The generated MP4 passed sixteen asynchronous open, read and cancel cycles. The separate Rust integration test ran four RGB and four PCM cycles through IMFMediaSource, including cancellation during a read. No physical input was activated. |
| Recorder | `recording.rs` now owns exclusive file creation, sink lifetime, H.264 and AAC configuration, writing and finalization. `media.rs` handles admission limits and independent audio and video clocks. | The reader decoded 90 video frames and 141 audio packets. An existing file survived a collision. UI recordings retained 30, 60 and 120 fps. Each NV12 and YUY2 case at 1080p and 1440p retained all 180 samples at 60000/1001. Resize color and aspect passed. |
| D3DPreview graphics and output | `pipeline.rs` initializes sampler state, shader bindings, constants and layout-specific uploads. `output.rs` owns the swap chain and back buffer. | `gpu` and `pixels` matched all 34 reference images, five engine fixture hashes, motion checks and Warp. The measured surface budgets did not grow. Device setup and some graphics resource lifetime remain in C#. |
| D3DPreview.Vfg and VideoEffects | `effects.rs` owns CUDA streams, registrations, mapped resources, pitched images, VFG models and Video Effects super resolution. The host resolves the existing verified runtime. The Rust path calls its exports directly. The managed comparison build and setup checks retain the packaged bridge. | All 112 VFG phase errors matched the previous Rust preview. The direct SDK implementation passed the 18 Video Effects settings and the double SR checks in `rust-m-effects` and `rust-m-double`. Later builds added the reader and graphics state changes. The standard RTX, NGX, optical flow and DirectML integrations still use existing adapters. |
| Direct3DHost generation | `provider.rs` selects the models and flow height for each factor. Timing responds to missed slots and lost real inputs. An overloaded renderer can start work sooner, prioritize the source, reduce the multiplier or temporarily pause generation. | A lower multiplier can recover after a stable interval. Successive failures increase that interval from 2.5 seconds to at most 20 seconds. On repeated VFG stalls the source-only cooldown grows from two to four to eight seconds. Reconnecting or changing generator resets the cooldown. |
| Startup and deployment | ABI 13 checks native structure sizes and a pinned library digest. The offline Rust workspace has no third-party crates. | Rust formatting and Clippy passed with warnings denied. All 33 Rust unit tests and the separate media source integration test passed. Both Windows variants compiled and their engine and input reports matched. Separate startup probes rejected a missing core and an inert replacement. The 38-file Desktop copy was verified and its engine output matched the managed reference. |

## Shutdown and playback

The original 1080p failures were intermittent. The old diagnostic could subscribe to Closed after it had already fired. The new code observes the window's lifetime from creation and shares completion with all callers. Cleanup resumes at normal dispatcher priority. The renderer rechecks persistent stop state before each indefinite idle wait, including after a timer or display wait consumes a notification. WPF keeps the child window alive until the rendering thread exits.

Three full DXGI readiness timeouts permit one nonblocking presentation attempt. A busy or occluded swap chain still counts as a failed submission. A short wait on a generated phase cannot grant a recovery attempt. The eight-second shutdown limit is unchanged. Every new pan emits a separate shutdown report. A sample shorter than 11.9 seconds fails even if the remaining callbacks average 120 FPS.

The `shutdown` run passed 64 concurrent capture stops, 12 closes while submitting frames, four repeated idle closes and the late observer test. Power requests, pooled buffers and Media Foundation workers all ended at zero. These tests cover the known failure paths. They cannot establish which individual wait caused each earlier timeout.

Native 1080p fullscreen at 240 Hz delivered 180 real submissions with no missing inputs, generated frames or gaps over 25 ms. P99 was 17.89 ms. The Windows capture test for single-window sharing, the Android USB protocol tests, appearance and Warp lifecycle checks passed.

## Fullscreen timing

All 14 measured 1080p shutdowns on the 240 Hz display took 56.84 to 75.88 ms. Every report recorded a disconnected preview, zero renderers and zero live packet buffers. This includes the six regular VFG checks and the eight pressure checks on that display.

The VFG measurements used a synthetic 1080p60 NV12 pan. The comparison script also read the saved Veyra 2.2.7 CUDA traces from `combo-veyra-5`, `combo-veyra-2` and `-3`, and `combo-veyra-6` and `-7`, respectively. The table shows medians of interval P99 values. These are application timestamps. Veyra played an encoded file and Xeno used a paced synthetic input. Warp adds a separate pass on the QHD Xeno runs. Different event boundaries and background workloads limit this comparison.

| Display and requested mode | Xeno samples | Xeno FPS range | Xeno median P99 (range), ms | Veyra samples | Veyra median P99, ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1440p180, 3× with Frame Warp | 6 | 141.97–180.02 | 5.613 (5.564–8.729) | 1 | 5.829 |
| 1080p240, 2× | 3 | 120.00–120.00 | 8.729 (8.664–8.745) | 2 | 8.782 |
| 1080p240, 3× | 3 | 179.46–179.93 | 5.670 (5.579–5.744) | 2 | 8.193 |

The first three QHD samples (`a,d,g`) had a median P99 of 6.135 ms, slower than the single Veyra sample. Run `g` generated only 984 frames and averaged 141.97 fps despite ending at 3×. Three additional checks (`recheck1–3`) all reached about 180 fps. The cause of the earlier shortfall is unconfirmed. At 1080p the 2× difference is small, and one Veyra 3× trace also averaged only 142.72 fps. No cross-app performance lead is established.

The twelve regular Xeno runs had zero repeats and no gap over 25 ms. In the first series the order was `c,b,a,f,e,d,i,h,g`. The 1080p 2× reports are `b,e,h` and 3× are `c,f,i`. Runs `c,d,g,i` missed the strict cadence check. The separate `fast` QHD test with irregular delivery and fast turns presented 720 real and 1,440 generated frames, no measured input loss, no repeats and no gap over 25 ms. Regular pans lack the source loss counter enabled by `--clock-pan`.

The other 19 shutdowns on the 1440p180 display took 38.46 to 242.24 ms. All 33 runs completed inside the unchanged shutdown budget and released every measured renderer and packet buffer.

### Additional 1440p checks

One synthetic run per mode after startup. Every run in this table presented 720 source frames, with no repeat, frame wait timeout or interval over 25 ms. AI Video SR processed at 4K on the 1440p display. Frame Warp predicts from video. A predicted presentation is counted separately from interpolation.

| Report | Active mode | FPS | Generated | Predictions | P99 (ms) | P95 source age (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| std | Standard | 60.00 | 0 | 0 | 17.217 | 0.533 |
| dlss | DLSS SR K at 2560×1440 | 60.00 | 0 | 0 | 17.184 | 0.900 |
| dlaa | DLAA K at native 1920×1080 | 60.00 | 0 | 0 | 17.349 | 1.122 |
| adaptive | Adaptive 3× with Warp, camera pan | 180.00 | 1440 | 0 | 5.620 | 21.333 |
| rife | RIFE 2× with Warp, DirectML | 120.00 | 720 | 0 | 9.509 | 10.206 |
| dlssg | DLSS-G 2× with Warp | 120.00 | 720 | 0 | 9.220 | 10.144 |
| ai | AI Video SR Ultra at 3840×2160 | 60.00 | 0 | 0 | 17.214 | 0.685 |
| standalone | Standalone Frame Warp | 180.01 | 0 | 1440 | 5.612 | 1.663 |

## GPU pressure

The 12-second synthetic 1080p60 device clock sends 24 frames in 25 ticks of 16 ms. Every 24th step spans 32 ms. A second process rendered 4K enhancement batches for 21 seconds. The same load helper was used throughout. Median draw counts were 28,788 on the previous build and 28,584 on this build. The RTX 5070 Ti usually reported 95–98% utilization during the overlapping workload. Samples were taken at different times with other GPU work allowed.

The table shows totals across nine stress runs per build, three per case, with Steady off. The last two columns contain medians of the individual runs' 95th percentile source ages and 99th percentile intervals. The age starts at the synthetic capture timestamp. A frame readiness timeout during presentation is distinct from a shutdown timeout.

| Build | Source presentations | Lost source frames | Generated | Repeats | Gaps over 25 ms | Frame waits timed out | P95 age (ms) | P99 interval (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Previous Rust preview | 5,903 | 578 | 1,712 | 1 | 265 | 56 | 31.75 | 32.20 |
| Current Rust preview | 6,384 | 100 | 243 | 0 | 269 | 10 | 1.65 | 32.33 |

Source losses decreased by 83% in these runs. The preview yielded generation sooner and spent much of each run showing only real frames. It generated fewer frames and had four more gaps over 25 ms across the nine runs. This result measures how the fallback protects source delivery. It does not show an increase in VFG throughput.

| Display and requested mode | Previous losses per run | Current losses per run | Steady on, current losses | Steady on, gaps over 25 ms | Steady on, P95 age (ms) |
| --- | --- | --- | ---: | ---: | ---: |
| 1080p240, 3× | 117, 33, 93 | 26, 7, 11 | 7 | 1 | 14.53 |
| 1080p240, 2× | 86, 69, 41 | 5, 15, 9 | 7 | 0 | 14.59 |
| 1440p180, 3× with Warp and fast turns | 42, 47, 50 | 10, 9, 8 | 9 | 4 | 14.51 |

The three Steady checks used the same pressure workload, once per case. The 1080p 3× run repeated one frame. The 1440p fast-turn case had 28 gaps with Steady off in each run, and four with it on. Steady smooths irregular input at a cost in frame age. The user's setting is preserved.

The previous report suffixes are `load`, `match`, `confirm`. The current ones are `match`, `confirm`, `repeat` and the separate `steady` series. Append 0, 1 or 2 in table order. Use `--clock-pan` and either `--secondary-display --vfg-3x`, `--secondary-display --vfg-2x` or `--vfg-3x --frame-warp --fast-turns`. Add `--steady-pan` for the separate series. The earlier `rust-l-load1` experiment under additional pressure failed during VFG startup. It is excluded from playback timing. The current build cannot guarantee successful provider startup at arbitrary load.

## How to reproduce

Local reports are under `artifacts/veyra-adaptation`. The current prefix is `rust-q`. Compare with `rust-i` for the previous Rust preview and `rust-reference-final` for the original managed fixtures. `rust-reference-q` is the current managed rebuild. The Windows executables and licensed runtime files stay out of version control.

| File | SHA-256 |
| --- | --- |
| XenoCapture.exe | `64AFD1CC108D698B0409E1BADCF085A2225928400973FD6F1DD90102B8E6B369` |
| xeno_core.dll | `1B5C8798402B883048D36F4C0C120E2196B70EDF7682610B79760A0DF6893403` |
| Managed reference executable | `9E9283926E204409E92DCB17B810F8D13D0C2E7E4C8B8AF1A35AE287B1CA4E6C` |

```powershell
./rust/Compare-Playback.ps1 -Reference artifacts/veyra-adaptation/rust-i -Candidate artifacts/veyra-adaptation/rust-q -IncludeVfg
./rust/Read-Pan.ps1 -Report (Get-ChildItem artifacts/veyra-adaptation/rust-q-[beh]/results.json).FullName -Vfg 2
```

See [the test instructions](README.md) for individual flags. The older evidence remains in [the migration ledger](PARITY.md).

## Scope remaining

The WPF/XAML window, application events and preferences, packet pool, portions of render orchestration, capture session management, recording queues and resizing, Android USB transport, installer and diagnostic harness remain managed. Other SDK bridges and the HLSL shaders remain in their original languages. Testing used generated input. Live HDMI, phone video and sound, Discord, a physical 4K monitor, game-specific HUD artifacts and long-session stability remain open. No result here measures controller-to-photon latency.
