---
name: control-center-release
description: Publish and validate a local versioned Vantage Windows portable ZIP without uploading or changing installed apps.
---

# Local portable release

Run from the CodexControlCenter project root. Match the app project version to the supported publish name, such as `Vantage-0.6.15-win-x64` for 0.6.15. Run `./publish.ps1 -ReleaseName <name>` with the existing .NET SDK. Reuse a matching directory only if it came directly from a verified publish in this checkout and has stayed untouched. Preserve existing archives.

Run `pwsh -NoProfile -File ./.agents/skills/control-center-release/scripts/New-PortableZip.ps1 -ReleaseName <name>`. The helper checks both published app binaries, packages known assets and dependencies, scans archive paths, verifies a fresh extraction against source hashes, then publishes the final ZIP. Report its exact path and SHA-256. Investigate rejected files before changing the allowlist.

The portable app requires 64-bit Windows and WebView2. Extract the actual ZIP to a fresh directory and verify hashes even if launch is unavailable. For a clean launch, use a disposable Windows profile or VM. Verify the responsive window and executable path and version. The installed and portable apps share a single-instance lock. Preserve an existing running app and mark clean launch NOT TESTED if it prevents an independent launch. Never close active work to test a package. Record asset verification and actual launch results separately. Do not upload or install the package.
