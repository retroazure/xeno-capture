# Fullscreen timing and frame generation

## Windows x64 preview

Xeno Capture 0.10.26, engine ABI 15. This is a side-by-side Rust media engine with the existing WPF host, managed adapters and GPU SDK libraries. The [migration ledger](PARITY.md) records the remaining work. This preview is unsigned. The [signing workflow](README.md#packaging-for-windows-application-control) requires a trusted publisher identity.

| Component | SHA-256 |
| --- | --- |
| XenoCapture.exe | `9958B289E851EE56DCA40ABD4740785DD2C79FEA9F8ED18746BDC76EEC0BB3AA` |
| xeno_core.dll | `D4565838532DABAF54F6FC719CBB3C6E5D853B971D682C8F546E3CA028ECA11E` |

## What changed

The earlier preview could report GPU saturation after three expensive CPU-side motion measurements. Those measurements included time waiting for the previous frame's GPU work. An input replacement burst could also trigger a pause. Neither signal measured total GPU utilization.

* With VFG or AI enabled, an analysis overrun alone no longer suspends generation. The Rust engine tracks delivery across eligible pairs. Four missed pairs in a rolling window of twelve, or confirmed input loss, request a lighter configuration. Static frames, scene cuts and model startup are excluded from pair monitoring.
* A High VFG request can temporarily run at Medium. Continued pressure can reduce single-pass High bitrate SR from Ultra or High to Balanced, or Balanced to Performance. The requested output size and saved selections stay unchanged. The status shows the active fallback. Playback configuration changes or a new connection start a fresh trial. Source-only playback remains available if a lighter configuration cannot keep up.
* Rust reconciles the presentation clock after a DXGI wait, prioritizes late real frames, and limits how long a busy flip chain can defer an endpoint before a nonblocking attempt. VFG 3× and 4× draws at one frame per refresh start earlier. Display sync still uses a waitable flip chain with two buffers, one frame of maximum latency and no tearing flag.
* After two sustained short delivery windows on synchronized 4× at four refreshes per input, the next trial needs ten seconds of stable reduced playback and a fresh input. Transient loss keeps the short retry path. The diagnostics distinguish requested, mixed and reduced rates.

## Reproducing the VFG problem

Each run used a generated 1080p60 YUY2 image with opposite horizontal movement in two halves, a simulated capture clock with 16 and 32 ms delivery intervals, automatic duplicate filtering, High motion quality, Frame Warp and display sync off on 1440p180. These settings exercise motion analysis and GPU readback instead of the uniform-pan shortcut. No physical input was opened. Results count accepted submissions and concurrent provider flags. They cannot establish optical scanout, physical input latency or gameplay quality.

The baseline was the same ABI 15 scheduling preview before the delivery changes. Without AI it showed source-only fallback on 695 of 715 source submissions. With 4K High bitrate Ultra it dropped 77 source frames and had six gaps over 25 ms. All six final samples below delivered 720 source frames, zero source drops, zero repeats, zero source-only fallback submissions and zero gaps over 25 ms in the measured 12 seconds.

| Case | Baseline generated | Final generated | Final with AI Video SR | FPS | P99 gap (ms) |
| --- | ---: | ---: | ---: | ---: | ---: |
| VFG 2× | 18 | 720 | Off | 120.01 | 20.67 |
| VFG 2× with 4K SR including quality transition | 208 | 719 | 633 | 119.84 | 10.97 |
| VFG 2× with 4K SR after warmup | — | 720 | 720 | 119.98 | 11.04 |
| VFG 2× with QHD SR | 12 | 718 | 630 | 119.96 | 14.92 |
| VFG 2× with DLAA | 24 | 720 | Separate DLAA path | 120.01 | 20.98 |
| Adaptive 2× with 4K SR | 417 | 719 | 656 | 119.92 | 20.90 |

The final VFG runs used Medium, and High bitrate SR ran at Balanced. During the quality transition some frames were generated while the replacement SR model was loading. The ordinary measurement waits 1.5 seconds before sampling. The separate settled measurement waits five seconds. The 4K setting is the AI processing target on a QHD monitor. Simulated USB cadence still caused uneven intervals even in runs reaching 120 fps.

Run `--presentation-tests <new-directory> --benchmark-pan --mixed-motion --packed-pan --clock-pan --frame-warp --high-motion` and add the flags below. Give each directory the same prefix followed by its suffix. Run sequentially.

| Suffix | Additional arguments |
| --- | --- |
| -plain | `--vfg-2x` |
| -profile | `--vfg-2x --high-bitrate --ultra-pan` |
| -settled | `--vfg-2x --high-bitrate --ultra-pan --settled-models` |
| -qprofile | `--vfg-2x --high-bitrate` |
| -vdl | `--vfg-2x --dlaa-pan` |
| -vad | `--adaptive-2x --high-bitrate --ultra-pan` |

Read reports using `./rust/Compare-Generation.ps1 -Candidate artifacts/veyra-adaptation/abi15-final`. Local baselines use the prefix `abi15n` for VFG and `abi15o` for Adaptive. The raw traces are excluded from source control.

## Other final checks and limits

* Three 12-second uniform pans at QHD with VFG 3× and Frame Warp delivered 180.00, 180.01 and 161.56 fps. Each carried all 720 sources and no repeats. The last run began at 61% GPU utilization, recorded one slot timeout and missed generated phases. No gap exceeded 25 ms. Standard playback measured 60.00 fps.
* On 1080p240, VFG 2× delivered 120.00 fps. VFG 3× ended at 2× under load. Both short synchronized Adaptive 4× runs ended at 2× near 120 fps. A longer run averaged 124.54 fps across the retry and ended at 2×. The tests do not establish sustained 240 fps or a driver cap. All 13 final pan sessions closed in under 200 ms with zero retained buffers or renderers.
* Rust formatting, Clippy, 52 unit tests, four cadence integrations and the generated MP4 reader passed. The managed host rebuilt and matched the five engine fixtures. The ABI 14 comparison matched 34 GPU images, all 112 VFG phase errors, Warp and six resize fixtures. Recording checks covered seven recordings per build. Shutdown, scheduling, simulated Android isolation, appearance, four shared-window exits and three native fullscreen modes passed.
* The Desktop executable passed the engine check. All 38 files were verified, including the preview guide. The signing preflight recognized Microsoft SignTool, found no eligible current-user certificate and rejected unsigned DLLs. A successful trusted signing run and enforcement-enabled launch remain untested. No Windows policy was changed by the build scripts.
* No fresh Veyra comparison, real HDMI session, physical phone test or microphone capture was performed. These results do not prove full Rust parity or absence of regressions on other configurations.
