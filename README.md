# Xeno Capture

Xeno Capture is an open-source Windows x64 app for viewing and recording HDMI video from a capture card. Play in a window or fullscreen on a monitor you choose, listen to capture audio on your PC, and save local MP4 recordings or PNG snapshots. The desktop app uses WPF and Direct3D 11.

**Frame generation, RTX Video, DLSS and DLAA are experimental preview features.** They process the captured image on the PC, are off by default, and leave recordings and snapshots on their existing paths. Use the standard preview to see the source cadence with the least processing.

[Download the Windows app](https://github.com/retroazure/xeno-capture/releases/latest) · [Build from source](#build-the-windows-app-from-source) · [Start playing](#start-playing)

## Optional GPU setup

The base app supports HDMI preview, recording, image scaling, standard motion modes and driver-backed optical flow. Keep the supplied **gpu** folder with Xeno. The Rust build needs only its small optical-flow bridge there. GPU setup is optional. It does not change your playback settings.

1. For RTX Video, DLSS, DLAA, DLSS Frame Generation or RIFE, choose **GPU setup** in the top bar. These features require compatible hardware.
2. Choose **Import folder** and select the original `gpu` folder of an older matching Xeno installation, such as **Rust Fullscreen Timing**, or choose **Download** to fetch the [0.10.26-r8 archive](https://github.com/retroazure/xeno-capture/releases/tag/v0.10.26-r8) from GitHub (189 MB). Allow 450 MB free. No older application is unpacked or run. Xeno checks the exact archive SHA-256 and copies only 18 approved GPU files and licenses. Offline imports use the same per-file SHA-256 checks.
3. Review the licenses, accept if authorized, then choose **Install**. Close the dialog and choose the desired mode. Videos continue with the available fallback when a provider cannot load. NVIDIA VFG uses **Install VFG** independently.
4. To verify the installed files, reopen **GPU setup**. To repair or remove them, close all Xeno instances and move or delete only `%LOCALAPPDATA%\Xeno Capture\GpuRuntimes\0.10.26-r8`. Other copies using that version will also lose access. To uninstall the app, close it and delete its folder. See [local data and removal](PRIVACY.md#removal).

## Code signing policy

The open package is being prepared for review. Local builds are unsigned. See the [Code signing policy](SIGNING.md) and [Privacy policy](PRIVACY.md).

Download from [Xeno Capture releases](https://github.com/retroazure/xeno-capture/releases) and compare the ZIP's SHA-256 with the published digest before extracting it into a fresh folder. A matching digest checks the download but does not authenticate the publisher. Keep Windows security protections enabled. Xeno runs without administrator privileges.

GPU setup verifies versioned files before activation. For the separately installed NVIDIA Video Effects package, Xeno checks all 18 DLLs in the library folder before the first effect loads and keeps those files open while the API is in use. If verification fails, close Xeno, keep the suspect folder separate for inspection and reinstall through the app. Avoid mixing files from different builds.

## Scope

The HDMI workflow starts with an unprotected SDR signal and ends with local preview, audio monitoring, or files. Android phones can also be previewed over a USB data cable. A 1080p60 signal with stereo audio is a good starting point for console capture. Active video playback requests that Windows keep the system and display awake until the capture session disconnects or the app closes. Console rendering and controller input stay on the console. Game emulation, live streaming, HDR, VRR, and protected HDMI capture are outside the app's scope.

Xeno Capture sees the finished video frames from the capture card. The capture feed supplies no game-engine motion vectors, depth, or separate HUD layers. The optional filters estimate motion and detail from those finished frames, and the actual results depend on the source, GPU, capture card, and display.

See the [Quick Start](QUICK%20START.txt) for setup and the [license section](#license) for source and third-party terms.

## Appearance

Use the appearance button in the top bar to switch between light and dark mode. Xeno Capture saves the selection with its other preferences. On first launch it imports settings from the previous app name when a Xeno settings file is absent.

Use **Feedback** in the top bar to control interface sounds and animations. Both are on by default. Motion follows the Windows animation setting. Entering fullscreen expands the rounded window with a soft rebound. Hover at the top center or top right to minimize, exit fullscreen or close the app. **Exit fullscreen**, **Esc** and **F11** bring live video back to the preview with a gentle rebound, even across monitors. Xeno keeps the same window frame throughout the transition and restores the controls at full brightness. Interface sounds are paused during recording. A saved default recording folder with the previous app name moves to Xeno Capture under the same parent.

## Output settings

**Sharing in Discord** — Choose the **Xeno Capture** app window when you start sharing. Press **F11** to fill the selected display with video. **Esc** or **F11** restores the same window to its previous position. Viewers can see the controls and any visible settings when you return to the preview. Keep the window unminimized while sharing.

Choose **Fullscreen display** and **Playback** in Output. Start with **Balanced** for synchronized standard motion. Playback profiles leave audio and recording unchanged.

| Playback | When to use it | Motion settings |
| --- | --- | --- |
| Instant | Prioritize the newest frame. Tearing is possible. | Sync off, all frames, generation off |
| Balanced | Play with display sync and a short jitter allowance. | Sync on, automatic duplicate removal, generation off |
| Smooth | Reduce uneven camera motion on a matching high-refresh display. Early frames may wait longer. | Balanced plus Steady fullscreen cadence |
| 30 FPS · VFG 2× + DLSS | Play a 30 FPS game captured at 59.94 or 60 FPS, up to 1080p, with NVIDIA VFG and DLSS installed. | 60 → 30 FPS, VFG 2× targeting 60 FPS, display sync on, Steady and Frame Warp off |
| Custom | Edit frame generation, duplicate removal and sync independently. | Restores your manual choices, including after a restart |

Selecting a preset temporarily locks the controls it sets. Only **30 FPS · VFG 2× + DLSS** changes the picture. It uses DLSS model M, zero vectors for scaling, the Quality hint, original input size and full effect strength. It turns off AI Video Super Resolution and extra fullscreen edge smoothing. Auto fits the preview or fullscreen display and uses DLAA when no enlargement is needed.

Use **Custom** or **Balanced** for true 60 FPS games. The 30 FPS preset discards every other input frame and zero vectors can leave trails during fast turns. Choose **Custom** to restore your manual picture and motion settings. The console preset pauses during phone mirroring.

- **Motion & sync** controls duplicate removal, display sync, steady fullscreen cadence and the selected generator’s motion and repair options.
- **Picture & HUD** controls sharpness, effect strength, fullscreen smoothing and protection for text and overlays.
- **Model & motion** appears with DLSS and DLAA. The processing resolution stays visible above it.
- **RTX tuning** appears under AI Video Super Resolution for models that support pre-scaling and a second pass. AI Video overrides the regular upscaler while enabled.

## Experimental AI preview upscaling

Xeno Capture starts with **Standard · Fast scaling** and **AI Video Super Resolution** off unless you saved **30 FPS · VFG 2× + DLSS**, which resumes with DLSS. To use an AI Video model, choose **Custom** and turn on the AI switch under **Output**.

| Model | When to try it | Quality |
| --- | --- | --- |
| Standard | General RTX Video enhancement | Performance, Balanced, High, Ultra |
| High bitrate | Clean HDMI game capture | Performance, Balanced, High, Ultra |
| Streaming | Compression artifacts in streamed video | Balanced, Ultra |
| Deblur | Soft edges at the original resolution | Performance, Balanced, High, Ultra |
| Denoise | Noise at the original resolution | Performance, Balanced, High, Ultra |
| Game SR · Experimental | Soft, low-resolution games and jagged diagonals | Performance, Balanced, High, Ultra |

**Game SR · Experimental** combines NVIDIA RTX Video Super Resolution with adaptive detail enhancement and directional anti-aliasing. It works in the preview and fullscreen. The anti-aliasing is built in, so you can leave fullscreen edge smoothing off. Start with **Auto** and **High**. With input pre-scale and the second pass off, Xeno checks for an already enlarged console image. Auto can process above display size, for example at 1440p for a 720p source on a 1080p monitor. Select a fixed resolution to limit GPU work. Reduce **AI effect strength** if textures look too strong. The filter cannot recover missing game data and does not change recordings.

High bitrate, Streaming, Deblur and Denoise require the optional NVIDIA Video Effects runtime. Standard and Game SR use the RTX Video files available through **GPU setup**. Xeno continues to display the source while the model loads. Check the preview status for the actual processing size or a fallback.

Start with **Auto** or **1440p** and leave **RTX input pre-scale** off to preserve source detail. Fixed targets range from 720p through 8K. Xeno keeps the aspect ratio and fits the processed result to the window. Higher targets can reduce frame rate or exceed GPU limits. To lighten the input workload, choose a smaller input size or 50–90% of the source dimensions. Deblur and Denoise always use the source resolution.

**AI effect strength** blends the processed image with the source for RTX Video, DLSS and DLAA. Lower it if fine textures look overprocessed. This changes the final image only. To save GPU time, lower the processing resolution or turn off the effect.

**Smart SR · Detect render size** is experimental. Try it with Standard and the second pass off if a console sends an already enlarged image. For example, Xeno can detect a 720p picture enlarged to 1080p, reduce it to 720p and send that to RTX Video. Your output target stays the same. The status shows the estimate or “original input”. Smart SR temporarily replaces manual input pre-scaling.

The detector samples small areas of 16:9 video at 720p, 1080p, 1440p or 2160p. It looks for common bilinear scaling patterns in both directions and requires three matching observations before switching. It can miss other scaling methods or mistake a repeating texture for scaling. Disable it if fine lines soften or the estimate changes frequently.

**Second RTX pass** is optional. Try Standard at 1080p followed by High bitrate · Balanced at 1440p. For compressed footage the second pass also offers Streaming · Balanced or Ultra. Choose a target larger than the first pass. The preview keeps the first result during loading, on failure, or if the second pass would not enlarge it. Both passes stay on the GPU and reuse unchanged frames. Two passes require more GPU time and memory, and can sharpen compression artifacts. Deblur and Denoise run alone.

### DLSS Super Resolution and DLAA

Scaling and frame generation each have a motion selector. Auto uses optical flow for DLSS. Choose Zero vectors to test a stationary scene without estimated displacement. This can increase ghosting in motion.

Turn **AI Video Super Resolution** off and choose **DLSS Super Resolution** or **DLAA** under **Preview upscaling** on a supported RTX GPU. Start with model K. K, M and L select NVIDIA presets.

- **DLAA processing resolution** defaults to **Native**. Xeno runs DLAA at the capture resolution, skips the extra edge smoothing pass and fits the result to your screen. Sharpness still applies. For example, a Switch 2 captured at 1080p uses 1080p DLAA even on a QHD monitor. HDMI video does not expose the game's internal rendering resolution. Fixed targets from 720p through 8K resize the source before anti-aliasing and can cost more GPU time and memory.
- **DLSS processing resolution** defaults to **Auto**. It fits the preview and uses DLAA when enlargement is unnecessary. For a fixed processing target, select QHD or 4K through 8K. Quality, Balanced, Performance and Ultra Performance are SDK hints.
- **DLSS input pre-scale** optionally reduces the image before reconstruction to fit 720p, 900p, 1080p, 1440p or 50–90% of the original dimensions. Leave it off for maximum input detail. DLAA ignores this control.

The two modes remember their resolutions separately. Both preserve the source aspect ratio and leave recordings unchanged.

The preview continues during DLSS runtime startup. Changing resolution reuses the device runtime. Auto waits for 120 ms of stable window dimensions before changing the processing size. A change of processing size still creates a new feature on the render thread, so a short pause is possible. For the most consistent results when switching between preview and fullscreen, select a fixed target.

This experimental integration uses NVIDIA NGX. It estimates movement from captured pixels and supplies approximate depth. Watch for trails around text, fast turns and newly visible scenery. Check the preview status for active processing and fallbacks. Start with frame generation off and try 1440p before increasing the processing size. Large targets may exceed the available GPU memory or frame budget.

The separate **AI Video Super Resolution** switch takes priority over all preview upscalers. Turning it off restores the saved selection. GPU effects run locally and leave the display mode, audio and recording settings unchanged.

DLSS and DLAA use a fixed sampling grid for captured frames to reduce shimmer around still text. Xeno estimates movement from pixels and has no access to the game's depth buffer. Fast turns and newly visible scenery can still show trails.

Xeno reuses inference output for identical retained capture packets. Fullscreen resizes the existing video surface in the same window. Changes to model or resolution may require fresh GPU resources. The cadence estimator pairs successive capture times to reduce the effect of alternating early and late deliveries. It cannot replace missing source frames or guarantee a particular display latency.

## Experimental frame generation

**Output → Motion & sync → Sync preview to display** is on by default. The preview uses a one-frame DXGI queue. With frame generation **Off** and a display running at least twice the capture rate, Xeno checks 24 frame intervals for uneven delivery. If jitter persists, it can hold an early frame for up to 2 ms in the preview or fullscreen. Rendering starts before the wait, so upscaling can use that time. Stable feeds skip the wait. Turn sync off to use the next available presentation slot.

**Output → Motion & sync → Steady fullscreen cadence** gives early frames more time to absorb jitter when the display refreshes two, three or four times per capture. For 59.94 or 60 FPS, try 120, 180 or 240 Hz. With frame generation off, ordinary jitter correction allows up to half a capture interval or 8 ms, whichever is shorter. Leave display sync on. Windows keeps its selected display mode.

Some capture cards deliver a run of 16 ms frames followed by a 32 ms interval. With **Smooth** or **Steady fullscreen cadence**, Xeno recognizes this pattern from both timestamps and arrivals. It spaces early frames around the source rate and can hold one for up to 13.5 ms. A newer arrival can interrupt the wait. Regular delivery, a clock discontinuity or a mode change releases the correction. A stable display clock can move a submission earlier. This cannot replace missing source frames. Choose **Instant** to skip pacing waits.

Choose **Output → Frame generation**. Generation supports input up to 1080p. With automatic duplicate removal, a 2× multiplier targets 60 FPS for a 30 FPS game captured at 60 FPS and 120 FPS for genuine 60 FPS motion. The GPU and display must sustain the target.

**Frame Warp · Experimental** is an optional checkbox below **Frame generation**. Choose **Custom**, select Adaptive, Smooth, Auto, VFG, RIFE or DLSS generation and tick the box. Xeno keeps the selected generator and advances steady motion equally on intermediate and real frames. Two identical, verified camera movements allow up to half a display slot at the generated rate, capped at 4.17 ms and four capture pixels. Other consistent motion gets up to a quarter of a slot or 2.5 ms, whichever is shorter. These are prediction distances in time. Interpolation still waits for the next image. The checkbox is saved independently and inactive with generation off or original frames only.

**Frame Warp only · Experimental** at the bottom of the list generates predicted frames without waiting for the next capture. Choose this for the lowest buffering with generated motion. Try a 1080p60 input on a 120, 180 or 240 Hz display with display sync on. QHD and 4K output can still use your selected upscaler. Leave **Remove duplicate frames** on **Automatic**. Select **Off** to return to standard playback.

Xeno presents the real frame first. During spare refreshes it estimates motion from three recent captures and shifts the already processed image. It checks short diagonal pans as well as horizontal and vertical ones. It holds uncertain pixels, protected HUD regions and newly exposed edges. It predicts at most 80% of a content frame or 16.7 ms ahead, whichever is shorter. New captures take priority, irregular timestamps break motion history, and a stall restores the real image. Recordings use the original source.

With display sync in fullscreen, Frame Warp only can submit a prediction up to a quarter of a refresh early (at most 1.5 ms) to leave room for the next capture. At 2× through 4×, VFG can prepare one intermediate image while the display finishes the previous frame. It reuses that work only for the same capture pair, phase, multiplier and model settings. Neither optimization adds a capture buffer.

This video-only experiment cannot see controller input, game depth or the next camera pose used by [NVIDIA Reflex Frame Warp](https://developer.nvidia.com/performance-rendering-tools/reflex). It cannot anticipate the start of a turn or reduce the console's input delay. Sudden stops, scrolling text and overlapping objects can still distort. Try a protected HUD area, or turn the mode off.

**Output → Motion & sync → Remove duplicate frames** works in the preview and fullscreen, even with frame generation off. Recordings keep the source cadence.

| Option | Preview behavior |
| --- | --- |
| Off | Pass every capture through without duplicate filtering. |
| Automatic (default) | With generation off, skip only identical images. With generation on, use content cadence detection and motion analysis. |
| 60 → 30 FPS | Keep every other frame of a 59.94 or 60 FPS input before optional frame generation. |
| 60 → 30 FPS · Original frames only | Apply the same reduction and pause generation. Switching away restores your previous generation choice. |

Use the forced modes for a known 30 FPS game when capture noise prevents reliable detection. They also discard half the motion in genuine 60 FPS content. The old **Force 30 FPS game cadence** setting migrates to **60 → 30 FPS** when enabled.

- **Adaptive 2×–8×** uses Xeno's motion checks with NVIDIA hardware optical flow where available and a software fallback. Auto chooses a multiplier for the display. Mixed quality settings prioritize the middle phase.
- **Smooth 2×** allows one extra capture interval to handle irregular repeats in 30 FPS games on a 60 FPS feed.
- **NVIDIA VFG 2×–8×**, **VFG Auto** and **VFG Smooth 2×** use NVIDIA Video Effects on compatible GPUs. Default quality uses Medium. The mixed quality options give the central frame the higher setting. Auto chooses a multiplier that fits the display.
- **VFG Medium flow resolution** offers the default 540p and experimental 720p, 864p and 1080p choices. It changes motion estimation for Medium phases only. Higher settings can improve a moving edge at additional GPU cost. These choices require the optional Video Effects runtime. Xeno sets a temporary process environment variable during Medium inference for custom sizes and leaves existing overrides alone.
- **DLSS 2×, 3×, 4× and 6×** use NVIDIA Frame Generation on supported hardware. Performance mode requests lighter blending. The driver and GPU determine available multipliers.
- **RIFE 2×** uses 4.26 and **3×** uses 4.22 Lite through DirectML. With hardware optical flow, Xeno can run the neural pass at 640×360 for 1080p input and reconstruct at source resolution. This saves GPU time but fine motion may lose detail.

With generation enabled, Steady uses the same recurring capture pattern to schedule intermediate frames at full source rate. Interpolation still adds delay. In synced fullscreen, NVIDIA VFG leaves the last displayed source in place while waiting for the next pair. A gap in the input can still be visible. Switching between fullscreen and preview keeps a compatible VFG model loaded and starts with fresh frames.

If too many captures are replaced before they can be used, Xeno tries a lower supported multiplier where available. If playback still falls behind or motion analysis repeatedly exceeds its time budget, Xeno shows source frames for two seconds and then retries with a fresh pair. Check the live status to see the actual multiplier.

**Picture & HUD → Protect HUD text** is on by default for all preview modes. At capture size or larger, the final pass restores narrow, high-contrast strokes from the original capture. Generated images check both original frames for changes. This is a pixel filter and can also affect fine scenery. Disable it if textures look too sharp. When shrinking the preview, Xeno keeps the normal reduction filter.

Try **Auto-detect HUD edges** during frame generation if text or icons wobble. Xeno looks for high-contrast edges that stay in place across two source frames. It can also hold stationary scenery or miss animated and translucent graphics. Leave it off to avoid the extra GPU work.

Use **Protected HUD areas** to hold a reticle or a corner minimap at the original cadence. Choose **Multiple areas** to combine the center with any of the four corners. **Hold lower subtitle area** protects bottom-center captions. Each fixed region includes its background. You can combine these regions with automatic edge detection.

Turn on **Keep HUD free of preview effects** to restore the selected areas after sharpening and upscaling. This also exposes the area selector when frame generation is off. The preview blends the edges of the restored areas into the surrounding image. This option applies to fixed regions and the subtitle area. Automatic edge detection still operates only on generated frames. Recordings use the original capture.

**Adaptive 3×** and **Auto** at 3× can recognize a uniform horizontal or vertical pan on the hardware optical flow path. Xeno checks 512 locations across each pair of source images for a unique translation. When the check succeeds, the GPU verifies the two endpoints at each pixel and prepares the first intermediate image before the next presentation slot. The status shows **Camera pan**. Rotation, perspective changes, competing objects and ambiguous patterns can still need optical flow. If Xeno cannot verify the motion, it can repeat an image to avoid a distorted frame.

Adaptive 3× and 4× with DLSS or DLAA and hardware flow can prepare additional intermediate images from the current pair before reconstruction. At 1080p, this uses about 8 MiB or 16 MiB of extra GPU memory respectively. Each image still passes the motion checks. Xeno can reduce the multiplier when the display path cannot sustain it.

For VFG, RIFE and DLSS generation, try **Repair screen borders** when a camera pan distorts the outside edges, or **Reduce flicker** if nearly stationary details pulse. Both start off. **Refine motion edges** uses matching motion in the two source frames to correct displaced details. It starts on for VFG, RIFE and DLSS performance mode with motion vectors. These experimental controls affect generated images only.

The models can take several seconds to initialize. Xeno can use its own interpolation while preparing them or when the chosen engine is unavailable. Check the active engine and actual generated FPS in the status display. Xeno skips expired generated frames and can lower the multiplier after sustained misses. This protects the next captured frame when the GPU falls behind.

Adaptive interpolation adds one content frame of buffering. For 30 FPS games, NVIDIA optical flow checks whether a motion estimate points to matching pixels in both source frames. The preview can use a single verified warp at an occlusion or hold pixels from the nearer source when the match is uncertain. The hardware path also checks an individual flow vector at rejected high-contrast boundaries in faster captures. It uses the recovered motion only when both endpoints agree. Adaptive modes hold the previous source frame until a scene cut is due. The shader checks that motion agrees across both endpoints and rejects frame pairs with too much unsupported high-contrast motion. Complex motion can still produce artifacts or repeats. The extra frames can make motion look smoother. Controller response still follows the console and capture path. **Off** shows the latest captured frame at the next available presentation slot. The same path is used when frame generation is unavailable. The FPS display separates accepted presentations, accepted generated frames, and capture input frames. These are software measurements, not physical display scanout or button-to-screen latency.

**Preview Upscaling → RTX Video Super Resolution** runs the same model when enlarging the preview. **AI Active** appears after successful model evaluation. This mode requires a compatible NVIDIA RTX GPU, driver, and matching GPU files. First use initializes the model and can pause output temporarily. **Normal** uses NVIDIA Image Scaling and **Standard** uses fast scaling. **Performance** uses basic scaling and skips preview sharpening and fullscreen edge smoothing to reduce GPU work. The separate AI Video Super Resolution switch takes priority when enabled. If RTX Video is unavailable, the app falls back to Normal, then Standard.

Keep the matching **gpu** folder beside **XenoCapture.exe**. Xeno checks native code and required models against pinned hashes. Use **GPU setup** for optional DLSS, RTX Video and RIFE files. The standalone package includes the .NET runtime. Effects apply only to preview.

### Optional NVIDIA Video Effects

On a compatible Windows x64 RTX system, choose **Install VFG** beside the description under **Output → Frame generation**. Review NVIDIA’s [software agreement](https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-software-license-agreement/), [AI product terms](https://www.nvidia.com/en-us/agreements/enterprise-software/product-specific-terms-for-ai-products/) and [model license](https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-open-model-license/). If your use is authorized, check the box and choose **Download & install**. Allow 1.2 GB of free space during setup. Close setup to let the active preview retry. Select **VFG** under **Frame generation** or choose a supported Video Effects upscaling model. Standard RTX Video, DLSS and RIFE can run independently.

Setup downloads [NVIDIA’s Windows nvidia-vfx 0.2.0.0 package](https://pypi.nvidia.com/nvidia-vfx/) directly from NVIDIA (436 MB). It checks the archive against the pinned SHA-256, extracts the complete package locally and verifies the native libraries before loading. Xeno uses the native SDK 1.3.0.0 libraries without running Python or installing system components. Only an explicit download contacts the package server. Xeno does not request NVIDIA credentials or send captured content.

The per-user install lives in `%LOCALAPPDATA%\Xeno Capture\VideoEffects\1.3.0.0`. The original terms and notices are under `nvidia_vfx-0.2.0.0.dist-info\licenses\packaging` there. Choose **VFG setup** in the same spot to verify the installation. To remove it, close all Xeno instances and remove only that version folder. For a damaged install, move the version folder aside before retrying. Only the private legacy build can use bundled Video Effects files.

Frame generation adapts its scheduling margin to the measured GPU work and skips expired output phases. On high-refresh displays, Xeno can reduce the multiplier when presentation repeatedly misses its target. The status shows the active rate. Changing generation mode, refresh rate, or the selected upscaler rechecks the rate. Byte-identical capture repeats bypass motion analysis and reuse completed Normal or RTX upscaling output. With standard motion, DLSS and DLAA reset temporal history after a large, widespread brightness jump or a break in capture timestamps.

Xeno prefers **YUY2** when the card offers it at the default resolution and frame rate. It treats 59.94 and 60 fps as equivalent. Packed 4:2:2 preserves separate color samples for every row, which helps fine colored text and horizontal lines. **NV12** uses less input bandwidth and uses full-resolution brightness edges to reduce color bleed between rows. An incompatible YUY2 or NV12 negotiation or first frame falls back to Windows RGB conversion.

**MJPG** remains selectable for cards that send compressed video over USB. Windows decodes it to RGB without Xeno requesting a hardware transform. This avoids a first-frame failure on the Ripsaw HD. GPU preview and upscaling settings still apply after decoding.

## Start playing

1. Connect **Switch 2 dock HDMI OUT → capture card HDMI IN**.
2. Connect the capture card's USB cable to a USB 3 port on your PC. Your monitor stays connected to your PC. The capture card's HDMI OUT does not need to be connected to the monitor.
3. Open **XenoCapture.exe**. Select your capture card and a **1920 × 1080 / 60 fps** format.
4. Select the capture card's HDMI audio input. A matching device is selected automatically when Windows reports the same name. Choose another input manually if needed.
5. Click **Play** to start in the embedded preview. Choose **Output → Fullscreen display** to use a specific monitor, then press **Fullscreen** or **F11**. If the saved display is unavailable, the preview opens on the app's display. Matching capture-card audio plays through the PC's default output automatically. **Listen on this PC** controls this manually.
6. Hover the top-right corner and click **Exit fullscreen**, or press **Esc** or **F11**. The app returns to its original monitor. **Disconnect** releases the inputs. Keep your controller connected to the Switch 2.

Start with a 1080p60 SDR signal and stereo audio from the console. On Switch 2, TV resolution, HDR and 120 Hz output are controlled under System Settings → Display. Use a wired headphone/speaker output if responsiveness matters; Bluetooth introduces its own audio delay.

The generated test signal uses no camera or microphone. Its audio is a quiet 440 Hz tone and is only audible when audio playback is enabled.

## Phone screens

Open **Input → Phone screen** for Android USB mirroring.

- **Android over USB.** Connect one Android phone with a USB data cable. Enable **USB debugging** under Android's **Developer options**, unlock the phone, and choose **Play Android over USB**. Approve the Android debugging prompt if shown. Leave **Always allow from this computer** unchecked for temporary approval. Check **Phone output** before starting to hear the phone during mirroring. Use **Disconnect** to end the direct USB session. Xeno Capture uses its own debugging identity, protected by the Windows key store, so you may see a new approval prompt. To clear saved trust, use **Revoke USB debugging authorizations** on the phone. You can also turn USB debugging off when finished. [Android USB debugging guide](https://developer.android.com/studio/run/device#setting-up).

Android USB preview requires Windows 10 version 2004 or later, Windows Graphics Capture, and a working WinUSB driver for the Android ADB interface. Xeno Capture connects directly over USB without starting an ADB server. Only its own helper processes can use the private command pipe and local media relay. It renders the scrcpy helper window off-screen with phone controls and clipboard sync disabled. Xeno Capture previews that window in memory. Phone mirroring is a live preview. Protected content can appear blank. USB debugging grants the approved computer broader access than video preview. [scrcpy release](https://github.com/Genymobile/scrcpy/releases/tag/v5.0.1)

Audio starts off each session. **Phone output** is available on Android 11 or newer and sends the device's sound over USB to the Windows playback output. Adjust **Phone volume** in the preview to set the mirroring volume. The slider shows the current Windows session volume once phone audio starts. Video can continue when Android audio capture is unavailable. [scrcpy audio forwarding](https://github.com/Genymobile/scrcpy/blob/v5.0.1/doc/audio.md)

Phone preview defaults to **Responsive**, which caps the long edge at 1280 pixels, the frame rate at 30 FPS, and requests a 4 Mbps video bitrate. **Smooth** raises the cap to 60 FPS at 1280 pixels. **High detail** allows up to 1920 pixels at 60 FPS. **Dynamic FPS** uses a 1280-pixel long edge and requests 8 Mbps. It lets compatible phones deliver more than 60 FPS when the app is updating quickly. The actual rate depends on the phone, its encoder, and Windows capture and display timing. Pick the profile before starting the USB session. Each phone connection starts with **Standard · Fast scaling** and AI upscaling off. [scrcpy video settings](https://github.com/Genymobile/scrcpy/blob/v5.0.1/doc/video.md#size)

Xeno verifies the Android helpers in a per-user session directory and makes the directory read-only for that session. Windows system DLLs take priority when the helpers start.

The Android helper uses zero added video buffering. With frame generation and display sync off, both views display the latest available phone frame as soon as the presentation slot is ready. [scrcpy video buffering](https://github.com/Genymobile/scrcpy/blob/v5.0.1/doc/video.md#buffering)

## Included features

- Media Foundation video-device and native-format enumeration.
- Separate capture-card/microphone audio input (16-bit PCM, mono/stereo, 44.1 or 48 kHz).
- Latest-frame preview: at most one pending frame instead of a growing playback queue.
- Direct3D 11 display scaling and optional single-pass GPU sharpening. The same video preview runs on a dedicated render thread in both windowed and fullscreen modes.
- Event-driven WASAPI audio playback using the default shared-mode engine buffer and a bounded queue. No exclusive device lock.
- Borderless fullscreen on the selected monitor, with aspect-preserving scaling. **Smooth jagged edges in fullscreen** is on by default and works at native size and with each upscaler.
- Optional local MP4 recording with H.264 video and AAC audio at the capture source frame rate, including fractional rates. Selectable 20/40/80/120 Mbps.
- Match-input, 1080p, 1440p and 4K recording sizes, with aspect-preserving bicubic resizing.
- Stereo audio meters, input-resolution PNG snapshots and a local recording folder selector.
- Local preferences under `%LOCALAPPDATA%\XenoCaptureRust\settings.json` for the Rust build or `%LOCALAPPDATA%\XenoCapture\settings.json` for the managed build. Inputs connect only after you click Play.

## Performance and quality limits

Standard preview uses the next available DXGI slot and selects the newest capture after any resize. When a slow draw runs into the next input frame, the renderer can replace it once before presenting. Generated frames and animation redraws yield when DXGI is busy. Capture-card buffering, USB, Windows composition, the monitor and audio device still contribute to button-to-screen latency. A 4K processing target produces a larger preview image from the same source. Edge smoothing and AI upscaling can reduce visible jagged edges or improve local contrast, but missing source detail has to be estimated. Synthetic tests check these behaviors on controlled inputs. Live results vary with the capture setup and content.

The app keeps at most one pending capture packet. Optional interpolation keeps two source images and one reusable generated image on the GPU. At 1080p the NVIDIA flow path uses about 29.4 MiB of additional image surfaces, excluding driver overhead. A 4× setting reuses these surfaces. Motion analysis has a processing-budget fallback. VSR adds GPU work and its own surfaces/model resources; combining it with high output rates can be more demanding.

Video is SDR and 8-bit, with one video input and one mono or stereo audio input. Audio monitoring uses shared-mode WASAPI. Recording uses Windows H.264/AAC encoders, requesting hardware encoding when available. Encoder support for high resolutions/frame rates varies. Upscaling recordings to 1080p or larger uses GPU bicubic scaling when available, with a CPU fallback. Downscaling keeps the CPU prefilter. Heavy settings can skip recorded frames if the encoder falls behind. Audio/video timestamps use the host clock; device latency and long-session drift still need hardware validation.

## Build the Windows app from source

Use [build.ps1](build.ps1) to compile the Rust playback engine, native optical-flow bridge and WPF desktop app together. The standalone build includes the .NET runtime. You can build and run it without a proprietary GPU SDK or a signing certificate.

### 1. Install the build tools

On Windows x64, install the following tools, then open a new PowerShell window.

- [Git for Windows](https://git-scm.com/downloads/win) to clone the repository.
- [.NET 10 SDK for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0), version 10.0.405 or later in the 10.0 series. Choose the **SDK** download.
- [Microsoft C++ Build Tools](https://visualstudio.microsoft.com/visual-cpp-build-tools/). Select **Desktop development with C++** and include the MSVC x64/x86 tools and a Windows 10 or 11 SDK.
- [Rust via rustup](https://rustup.rs/). Use the stable **x86_64-pc-windows-msvc** toolchain.

### 2. Get the source

```powershell
git clone https://github.com/retroazure/xeno-capture.git
Set-Location -LiteralPath .\xeno-capture
```

If you already have the source, open PowerShell in the folder containing `build.ps1` and skip the clone.

### 3. Build the app

Choose **one** of the two builds below. The first build may download .NET and Windows SDK packages.

**With Android USB support** (same features as the R9 release), download [scrcpy-win64-v5.0.1.zip](https://github.com/Genymobile/scrcpy/releases/download/v5.0.1/scrcpy-win64-v5.0.1.zip) to your Downloads folder. Leave it zipped. The build script checks the archive's SHA-256 before copying the Android helpers.

```powershell
$scrcpy = Join-Path $HOME 'Downloads\scrcpy-win64-v5.0.1.zip'
.\build.ps1 -Rust -Standalone -AndroidUsbArchive $scrcpy
```

**For capture cards only**, skip the scrcpy download and run this command.

```powershell
.\build.ps1 -Rust -Standalone
```

### 4. Launch Xeno Capture

A successful build prints `Verified open package` and the path to the executable. Run this command from the repository root.

```powershell
.\artifacts\rust-open-standalone\XenoCapture.exe
```

Choose **Try a test signal** to check the preview without a capture card. For optional AI and frame generation features, see [GPU setup](#optional-gpu-setup) and [NVIDIA Video Effects](#optional-nvidia-video-effects).

**To move or share the app**, copy or ZIP the entire `artifacts\rust-open-standalone` folder. Keep `xeno_core.dll`, `gpu` and the optional `android` folder beside `XenoCapture.exe`. The app checks the Rust engine at startup. Mixing files from different builds can prevent it from launching.

### Rebuilding and other configurations

Close the app before rebuilding. If you switch Android support on or off, rename the previous output folder first so the package check starts with a clean folder. If PowerShell cannot find `dotnet` or `cargo`, reopen it after installation and check `dotnet --list-sdks` and `rustc -vV`.

| Build | PowerShell command | Output folder |
| --- | --- | --- |
| Rust with .NET installed separately | `.\build.ps1 -Rust` | `artifacts\rust-open-portable` |
| Managed reference with .NET included | `.\build.ps1 -Standalone` | `artifacts\open-standalone` |

The framework-dependent Rust build requires the Windows x64 .NET Desktop Runtime 10.0.16 or a later 10.0 patch. See the [Rust build and test guide](rust/README.md#build-and-test) for engine checks and comparisons.

### Private legacy GPU build

Only for developers rebuilding older combined packages with `-LegacyGpu`, use MSVC and the Windows SDK versions configured in `tools/Build-GpuBridge.ps1` and obtain the official [NVIDIA RTX Video SDK v1.1.0](https://developer.nvidia.com/rtx-video-sdk). Before running `build.ps1`, prepare the native files expected by the project:

1. Run `./tools/Build-GpuBridge.ps1 -SdkRoot <sdk-directory> -OutputDirectory ./XenoCapture/Native/bin` from the project root to build the bridge. The bridge links the SDK's NGX library and uses NVIDIA's MIT-licensed Optical Flow headers. The NVIDIA driver supplies `nvofapi64.dll`.
2. Place the SDK's `bin/Windows/x64/rel/nvngx_vsr.dll` and `NVIDIA_RTX_Video_SDK_License.pdf` from the SDK root in `XenoCapture/ThirdParty/RTXVideo`.
3. For DLSS, review the [NVIDIA SDK terms and source](https://github.com/NVIDIA/DLSS/tree/9981c6350dc58c0ce21f024fd65e31e851c31689). Run `./tools/Build-DlssBridge.ps1 -SdkRoot <unmodified-sdk-root>` with the actual release libraries, including the Git LFS files.
4. For RIFE, extract Microsoft.ML.OnnxRuntime.DirectML 1.24.4 and Microsoft.AI.DirectML 1.15.4 into a shared staging folder. Keep the ONNX license as LICENSE and DirectML license as LICENSE.txt. Save each package's third-party notices under the names in `tools/Build-RifeBridge.ps1`. Include [Practical-RIFE's license](https://github.com/hzwer/Practical-RIFE/blob/main/LICENSE) as RIFE-LICENSE.txt and the [vs-mlrt models](https://github.com/AmusementClub/vs-mlrt/releases/tag/external-models) under `rife_v2`. Run `./tools/Build-RifeBridge.ps1 -SdkRoot <staging-folder>`. Both scripts build local optional components before publishing.
5. Run `./tools/Build-VfgBridge.ps1` to compile Xeno’s native bridge. Legacy builds include this bridge in `gpu/vfg`. Use a clean publish directory. For local testing with an authorized runtime, the optional `-Runtime <runtime-folder> -Licenses <notices-folder>` arguments stage verified files. Only an explicit `dotnet publish` with `-p:BundleLocalVfx=true` includes those files. Keep this local package private unless you have confirmed redistribution rights.

## Build and diagnostics

Use `XenoCapture.exe --render-benchmark <folder> --compare-frames` to compare full scans with duplicate detection on synthetic 1080p and 4K frames. Times are median microseconds per comparison across five batches. A matching center sample always requires full-frame verification. These CPU timings exclude GPU and display latency.

Use `tools/Build-FrameShaders.ps1` to rebuild preview and compute bytecode after shader edits.

The card test requires live HDMI. The synthetic checks use generated video.

- `XenoCapture.exe --card-test "<capture card name>" <folder> --motion-timing --fullscreen-ultra --recover-gaps` measures 12 seconds of live HDMI arrival timing, motion counts and fullscreen presentation on the highest-resolution display. It saves only aggregate counts and timings.
- `XenoCapture.exe --recording-tests <folder>`: source-rate MP4 output, fractional rates, 1440p resize throughput, and GPU color and aspect-ratio checks. Add `--fullscreen` to compare recording with GPU and CPU resizing alongside synthetic 4K Ultra fullscreen playback.
- `XenoCapture.exe --ai-video-tests <folder>`: explicit output sizes, quality, exact-frame cache, native/range/fallback, recording independence and six AI fullscreen round trips.
- `XenoCapture.exe --presentation-tests <folder>`: synthetic preview pacing, DXGI display refresh gaps when available, and fullscreen transitions.
- `XenoCapture.exe --self-test <folder>`: complete encoding, audio, GPU, UI and lifecycle suite.
- `XenoCapture.exe --window-capture-tests <folder>`: synthetic preview window, pixel checks, resizing, disconnect and source closure.
- `XenoCapture.exe --framegen-tests <folder>`: pixel oracles, hardware/software paths, cadence and 2×/3×/4× UI checks.
- Add `--pan-pixels` to check the two Adaptive 3× images against known motion, reject cuts and ambiguous patterns, and compare protected areas before and after processing. This diagnostic requires NVIDIA hardware flow and RTX Video. Run `--presentation-tests <folder> --benchmark-pan --adaptive-3x` to measure repeats and presentation intervals. Add `--fast-turns` for larger steps, `--restore-hud` for multiple protected areas, or `--dlss-pan --fixed-qhd` to include DLSS.
- Run `XenoCapture.exe --framegen-tests <folder>` with one of `--dlssg-only`, `--rife-only` or `--extended-motion-only` in a fresh folder per test. The first two require compatible hardware and runtime files. The last exercises live mode changes with synthetic frames.
- Run `XenoCapture.exe --gpu-setup-tests <fresh-folder>` for isolated negative tests. Add `--archive <original-r8-zip>` for the full import and approval tests or `--test-download` to test the GitHub download. These tests use synthetic data and a diagnostic-only directory. For provider tests add `--gpu-fixture <fresh-folder>\GpuRuntimes` to a diagnostic command. The normal application never reads a diagnostic path.
- For an offline setup test, place your authorized `nvidia_vfx-0.2.0.0-cp312-abi3-win_amd64.whl` in a fresh test folder and run the public build with `--framegen-tests <folder> --vfx-setup-only`. This checks the dialog, invalid packages, cancellation, VFG and super resolution on a supported RTX GPU. The test installation stays inside that folder.
- `XenoCapture.exe --upscaling-tests <folder>` checks scaling, DLSS and DLAA on supported GPUs.
- Add `--smart-tests` to test render-size detection, recovery when native video returns, RTX input pixels and automatic HUD protection. For fullscreen timings, run `--presentation-tests <folder> --benchmark-pan` with `--smart-pan` or `--dlss-pan --fixed-qhd --adaptive-3x --auto-hud`.
- Use `--double-sr` with the upscaling tests for two-pass and HUD pixel checks. Use `--dlss-timing` for repeated 1440p and 4K motion tests. Add `--serial-phases` to compare the original scheduling and `--check-pixels` for output hashes. Readback changes timing, so measure speed separately.
- Use `--vfg-flow` with the frame generation tests to compare flow sizes on repeated pairs and verify restoration of the default.
- Use `--framegen-tests <folder> --warp-pixels` for motion, cut, HUD and combined phase checks. Use `--presentation-tests <folder> --warp-lifecycle` for stall recovery and shutdown. Use `--presentation-tests <folder> --benchmark-pan --frame-warp` to count predicted and real presentations separately. Add `--vfg-3x` or `--adaptive-3x` to exercise the checkbox, `--clock-pan` for uneven delivery or `--warp-ai` for 4K Ultra AI. Warped frames are a subset of submissions, not additional FPS. Choose a fresh folder each time.
- Add `--temporal-only` for static and moving pixel measurements, `--effects-only` for RTX model output and strength checks, or `--sizes-only` for 1440p pre-scaling and 5K through 8K processing. Run each in a fresh folder.
- `XenoCapture.exe --presentation-tests <folder> --benchmark-pan` measures 12 seconds of synthetic 1080p60 fullscreen motion after warmup. Add one of `--high-bitrate`, `--streaming`, `--dlss-pan` or `--vfg-2x`. Add `--secondary-display` to use the second monitor. Times measure submissions from Xeno. They exclude physical scanout and controller latency.
- For a repeatable comparison, add `--packed-pan --clock-pan --frame-warp --vfg-3x` and repeat with `--serial-phases` to disable advance preparation. Check that the selected multiplier stayed active. The `latency` fields show median and 95th-percentile milliseconds. `delivery` runs from arrival in the preview to source submission. `queued`, `render` and `submit` cover waiting for the renderer, drawing and scheduling (including interpolation), and the presentation call with status updates. `firstPhase` measures time to the first submitted intermediate for an interpolated pair. `sourceAgeP95Ms` also includes time before arrival in the preview.
- Add `--mixed-motion` to the 3× benchmark to move the two halves of the picture in opposite directions. To compare builds under load, run a second instance with `--presentation-tests <another-folder> --gpu-load --paced-load` and start the benchmark when the load instance writes `load ready` to `stage.txt`. Add `--heavy-load` to double the burst size. Omitting `--paced-load` runs the full 21-second saturation test. Compare the effective multiplier, dropped sources, and frame intervals alongside latency.
- On a compatible RTX PC with NVIDIA Video Effects installed and a 180 Hz or faster display, `--presentation-tests <folder> --benchmark-pan --packed-pan --frame-warp --vfg-3x --switch-effects` checks six live changes between Standard, Enhanced, 1440p High bitrate AI and VFG 2× and 3×. It checks continued frame delivery and reuse of the VFG session. Save other work before testing a system with known driver timeouts.
- `XenoCapture.exe --theme-tests <folder>` checks the window controls, multi-monitor fullscreen transitions, minimize and restore, and shutdown from the fullscreen overlay.
- `XenoCapture.exe --window-capture-tests <folder> --share-fullscreen` checks that one Windows Graphics Capture session keeps receiving changing synthetic video across fullscreen on each monitor and after restoring the app window.
- `XenoCapture.exe --capped-game-tests <folder> --duplicates-only` checks all four choices, settings migration, fullscreen playback and source-rate recording.
- `XenoCapture.exe --capped-game-soak <folder>`: automatic/forced 30 FPS pacing and 20 fullscreen round trips.
- `XenoCapture.exe --rtx-video-tests <folder>`: model-versus-bicubic pixel comparison, RGB/NV12 range, 1440p/4K, fallback and combined generation.

Current AI-filter and pacing evidence is in **AI PREVIEW AND PACING REVIEW.md**; **GPU FEATURES FIX REVIEW.md** describes the preceding 0.7.0 repair. Earlier review documents describe the versions named in those documents and are retained as history.

## License

Xeno Capture's original source code and documentation are licensed under the [MIT License](LICENSE).

NVIDIA components have their own terms. The NVIDIA Image Scaling and Optical Flow headers carry their respective MIT notices. The RTX Video SDK and model are covered by NVIDIA's separate license, shown in GPU setup and installed as `NVIDIA_RTX_Video_SDK_License.pdf` in the optional package. See [Third-party notices](THIRD-PARTY%20NOTICES.txt).


