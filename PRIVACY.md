# Xeno Capture privacy policy

Xeno Capture processes video and audio on this PC. Xeno does not upload your capture, recordings, snapshots or diagnostics. The app has no background account check, analytics service or automatic runtime download. Your choice of recording folder can put files on a network drive or in a folder synchronized by another application.

## Local data

- The Rust preview stores preferences under `%LOCALAPPDATA%\XenoCaptureRust`. The managed build uses `%LOCALAPPDATA%\XenoCapture`. Preferences may include device names, playback selections and folder paths. Diagnostic commands write local reports and can write test images to the requested folder.
- Optional GPU components, notices and model caches use `%LOCALAPPDATA%\Xeno Capture`. A compatible graphics driver is required for hardware features.
- Android USB mirroring requires USB debugging and approval on the device. Xeno uses a local helper, a loopback media relay and a per-user authorization key. The helper receives a limited set of Windows paths and session settings. The bridge checks that the phone command matches your audio choice and keeps device control and clipboard sync disabled. Audio is off by default. USB debugging authorizes more access than screen viewing. Disconnect, revoke USB debugging authorizations on the phone and turn off USB debugging when finished.

## Optional network requests

- **GPU setup → Download** requests the pinned Xeno release from GitHub and its release asset service. Importing an existing local folder works offline. See [GitHub's privacy statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).
- **Install VFG** downloads the optional Video Effects package from NVIDIA. Opening agreement links uses your default browser. NVIDIA software and drivers may use NVIDIA services under [NVIDIA's privacy policy](https://www.nvidia.com/en-us/about-nvidia/privacy-policy/).
- These servers can see normal request data such as the IP address and requested file. Xeno sends no credentials or capture data with the requests.
- The RIFE provider disables ONNX Runtime telemetry. The DirectML license allows Microsoft to collect usage data. See the [Microsoft privacy statement](https://www.microsoft.com/privacy/privacystatement) and the license presented in GPU setup. Skip these optional components or remove them to avoid using them. Windows, graphics drivers and third-party applications have their own settings and policies.

## Removal

Close all copies of Xeno. Remove the extracted application folder. To remove the optional GPU files delete only the applicable version under `%LOCALAPPDATA%\Xeno Capture\GpuRuntimes` or `%LOCALAPPDATA%\Xeno Capture\VideoEffects`. Other Xeno builds on this account may share those folders. Interrupted setup may leave an inactive `.pending-*` folder under GpuRuntimes. Review local settings and recordings separately before deleting anything you want to keep.
