# macOS plugin isolation

**Status: implemented and passing macOS CI; a physical owner-machine run is still required before release.**

## Chosen package and transport

macOS plugins are signed `.app` bundles whose executable is under `Contents/MacOS`. The bundle identifier is derived by Axis from the first 128 bits of SHA-256 over the plugin ID (`com.axis.plugin.<32 lowercase hex characters>`), and the manifest command must name that executable by absolute path. Axis verifies the signature, bundle executable, identifier, and signed entitlements before launch. Only the App Sandbox entitlement and the .NET runtime's JIT entitlement are permitted; plugins receive no user file, network, or credential entitlements. Each identifier gets a private data container under `~/Library/Containers`.

The process still speaks MCP over stdio. Axis-owned helpers use a separate, authenticated Unix-domain socket for broker traffic, located inside the helper's own container so App Sandbox permits the helper to connect without a network entitlement. Axis checks the peer user and a random one-time token before accepting the channel. The socket path is bounded to macOS's `sockaddr_un` limit. Tool invocations continue through the existing `ExecutionGateway`. This is a signed App Sandbox helper bundle, **not XPC transport**: XPC would replace the current MCP stdio launch contract and require a separate protocol adapter. The package direction was selected to preserve the existing MCP host and broker.

The helper packaging script creates a development ad-hoc signature by default. Set `AXIS_MACOS_SIGNING_IDENTITY` to select a signing identity; non-ad-hoc signatures use Hardened Runtime and a secure timestamp. A valid signature proves the bundle has not changed since signing; it does not establish that its publisher is trusted. To notarize a release app, first create a `notarytool` Keychain profile (never store credentials in the repository), set `AXIS_MACOS_NOTARY_PROFILE`, then run `scripts/notarize-macos-app.sh <app-bundle>`. That script requires a timestamped Developer ID Application signature, waits for Apple's notary service, staples the ticket, and checks Gatekeeper acceptance. Apple requires a Developer ID certificate and Hardened Runtime for notarization; ad-hoc development signatures cannot be notarized.

## Safety properties and limitations

- No `sandbox-exec`, private sandbox API, broad file entitlement, or network entitlement is used.
- Plugins cannot choose a working directory outside their sandbox container. The launcher clears inherited environment variables, fixes `HOME`, `TMPDIR` and `PATH`, and rejects loader and broker-reserved environment overrides.
- App Sandbox is the OS boundary. Axis's manifest permissions remain an additional per-tool authorization boundary; they are not translated into direct plugin filesystem or network capabilities.
- The CLI and main local model retain their existing loopback-only restrictions.
- Removing a plugin's saved sandbox profile deletes its dedicated container data after validating the expected location.

## Build and validation

`run-axis.sh` builds the solution, publishes the built-in MCP helper as a self-contained single-file apphost for the current macOS architecture, then packages it as a signed app bundle. Self-contained publishing keeps the process from needing to read a shared .NET runtime outside its container; single-file publishing keeps managed .NET assemblies from being mistaken for nested native code by macOS code signing. Native libraries are bundled for extraction into the plugin's container `TMPDIR`. The macOS CI job publishes the helper and probe, packages the helper for the CLI and test outputs, plus a probe bundle. The macOS-only tests check that the probe cannot read a file under Application Support or connect to a loopback TCP listener, then verify that a helper call allowed by `ExecutionGateway` succeeds and a denied call never reaches its tool.

The macOS CI run passes the signed bundle packaging and isolation tests. A Windows build can check the shared solution and project wiring but cannot establish the App Sandbox boundary. Physical macOS validation remains necessary before release. The current self-contained helper is about 115 MB on the macOS ARM CI runner; Native AOT is a possible size experiment, but it must first pass MCP SDK compatibility, trimming, and runtime tests before replacing the current package.

## Apple references

- [Configuring the macOS App Sandbox](https://developer.apple.com/documentation/xcode/configuring-the-macos-app-sandbox)
- [Embedding a helper tool in a sandboxed app](https://developer.apple.com/documentation/xcode/embedding-a-helper-tool-in-a-sandboxed-app)
- [XPC](https://developer.apple.com/documentation/XPC)
- [Notarizing macOS software before distribution](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution/)
- [Customizing the notarization workflow](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow/)
- [.NET Native AOT deployment overview](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/index)
- [PR #39 review notes](https://github.com/basketballsmash/Axis/pull/39) (do not rely on the unsupported `sandbox-exec` route)
