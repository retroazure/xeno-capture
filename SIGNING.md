# Code signing policy

**Status** — Xeno Capture is preparing for review. No SignPath Foundation approval or signed Windows release is claimed. Verify any published signature in Windows file properties. Keep Windows security protections enabled.

## Responsibilities

Proposed for this single-maintainer repository, subject to owner confirmation before enrollment.

| Role | Responsible party |
| --- | --- |
| Author | [retroazure](https://github.com/retroazure) |
| Reviewer of outside contributions | [retroazure](https://github.com/retroazure) |
| Manual release and signing approver | [retroazure](https://github.com/retroazure) |

Review changes to source, binary assets, dependencies, packaging and CI before requesting a signature. Require MFA for GitHub and SignPath, protected release refs, manual signing approvals and restricted signing credentials. See the [privacy policy](PRIVACY.md) for user data and third-party services.

## Scope of a signing request

Only the Rust Windows x64 package built by this repository is proposed. The first request covers `xeno_core.dll` and `gpu/XenoFlowBridge.dll`. The second covers only `XenoCapture.exe`, published after verifying the signed DLLs. Each PE reports product name **Xeno Capture** and the same product version.

The base application uses Windows APIs, .NET, Rust, MIT-licensed image scaling and optical flow headers, and the installed graphics driver. Optical flow builds without NGX. Optional upstream Android helpers are independently hash-checked and excluded from signing requests. Never submit the old release ZIP, private SDK libraries, runtime downloads, upstream executables, models, license documents or a complete Desktop folder for signing.

## Before enrollment

1. Read the [Foundation conditions](https://signpath.org/terms) and [application](https://signpath.org/apply). They apply to the project as a whole. Disclose the earlier combined releases, SDK adapter source, GitHub r8 import/download, proprietary NGX-linked bridges and optional NVIDIA and Microsoft runtimes. Obtain guidance on eligibility before requesting any signatures. A separate install alone does not establish eligibility.
2. Confirm roles, MFA, code review and release protections. Review all licensing, including the upstream Android distribution. Release and document the clean format publicly before applying. Include links titled **Code signing policy** and **Privacy policy** in the README and every release description. After approval, include the Foundation's required attribution and identify the actual publisher.
3. Review the [GitHub integration](https://docs.signpath.io/trusted-build-systems/github) and [artifact configurations](https://docs.signpath.io/artifact-configuration/reference). Restrict the project to this repository, workflow and protected branch. Configure both XML templates under `tools/signpath` with a required version parameter. Require manual approval for each request. The workflow never publishes a GitHub release.

## Build and verification

Run `./build.ps1 -Rust -Standalone` from a clean checkout. Use the optional verified scrcpy archive for Android support. The build checks the allowlist, product metadata and helper hashes. Run `./tools/Test-OpenPackage.ps1 -Directory artifacts/rust-open-standalone` independently, adding `-WithAndroid` when appropriate. For an unsigned rehearsal, dispatch **Prepare Xeno signing** with signing off. Only the two native files and the unsigned host are staged separately. Never submit the rehearsal host for signing. Its embedded hashes refer to the unsigned libraries.

After approval, configure the protected GitHub environment `signpath` with the SignPath API token as secret `SIGNPATH_API_TOKEN`, plus `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT`, `SIGNPATH_POLICY` and `SIGNPATH_PUBLISHER_SHA256` as environment variables. Verify the SHA-256 fingerprint of the public certificate independently with the provider. Use the configuration slugs `native` and `host`. Limit the environment to the reviewed main branch and require a reviewer. Set repository variable `SIGNPATH_ENABLED` to `true` only after review. Dispatch with signing requested on that branch. Check source origin, product, version, artifact contents and hashes before each approval.

The signed DLLs are returned to a new directory. `build.ps1 -SignedNativeDirectory` checks Authenticode and the pinned certificate, republishes with the signed file hashes and checks the published DLL bytes. The final host must then be signed, timestamped and verified. Rebuild the host whenever a library changes. Recheck the product version, signatures, complete package, optical flow, Android and optional runtimes before release. Never distribute a partially signed build.
