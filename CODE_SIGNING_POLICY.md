# Code Signing Policy

**Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).**

This document describes how official Windows binaries and installers for **Wyden Launcher** (`https://github.com/DenWY1/wyden-launcher`) are built, verified, and digitally signed.

---

## Status

- **Current Status:** Pending review / onboarding with SignPath Foundation.
- Releases published prior to acceptance into the SignPath Foundation program are unsigned and can be verified via their published `SHA256SUMS.txt` checksums in [GitHub Releases](https://github.com/DenWY1/wyden-launcher/releases).

---

## Scope — What Is Signed

Only official release artifacts built directly from the public GitHub repository are submitted for production code signing:

- **Covered binaries:**
  - Windows installer: `WydenSetup-<version>-win-x64.exe`
  - Wyden Launcher first-party binaries (when configured in artifact policy): `WyDen.exe`, `WyDen.dll`, `Wyden.Core.dll`, `Wyden.Infrastructure.dll`
- **Exclusions:**
  - Third-party runtime libraries bundled with the application (.NET runtime DLLs, Avalonia, SkiaSharp, SQLite, etc.) retain their original upstream signatures or remain unsigned.
  - Debug builds, pull-request previews, test builds, and binaries compiled locally on a developer machine are **never** signed with the production certificate.

---

## Build Provenance & Security Controls

1. **Trusted CI Only:** All signed releases are built exclusively on GitHub-hosted runners (`windows-latest`) via the public workflow [`.github/workflows/release.yml`](.github/workflows/release.yml). Self-hosted runners are not used.
2. **Automated Origin Verification:** SignPath verifies the GitHub Actions workflow run, repository identity, and artifact provenance directly via the SignPath GitHub App before issuing a signature.
3. **HSM Key Protection:** The signing certificate private key is stored inside SignPath's Hardware Security Module (HSM). Maintainers never have direct access to the private key.
4. **Manual Release Approval:** Production signing requests under the `release-signing` policy require explicit manual review and approval by an authorized project approver in the SignPath dashboard.

---

## Team Roles & Responsibilities

All project participants with commit, review, or signing approval privileges enforce Multi-Factor Authentication (MFA) on both GitHub and SignPath:

- **Committers & Reviewers:** `@DenWY1`
  - Maintain source code, review contributions and pull requests before merging to `main`.
- **Approvers:** `@DenWY1`
  - Review release tags, CI test results, and approve production signing requests in SignPath.

---

## Privacy Policy & Terms

- This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.
- Wyden Launcher does not collect telemetry or transmit personal data to third-party analytics services. Network requests are sent directly from the user's machine only to the Minecraft and ecosystem endpoints explicitly needed for requested actions (Mojang/Microsoft, Ely.by, Modrinth, CurseForge, Adoptium, GitHub, and `wydenmc.net`).
- Full legal documents:
  - **Privacy Policy:** [https://wydenmc.net/privacy/](https://wydenmc.net/privacy/)
  - **Terms of Service:** [https://wydenmc.net/terms/](https://wydenmc.net/terms/)

---

## Verifying a Signed Release

1. **Authenticode Signature (Windows):**
   - Right-click `WydenSetup-<version>-win-x64.exe` → **Properties** → **Digital Signatures** and verify the signer is **SignPath Foundation**.
   - Or run in PowerShell:
     ```powershell
     Get-AuthenticodeSignature .\WydenSetup-<version>-win-x64.exe
     ```
     The `Status` field must be `Valid` and the certificate subject must reference **SignPath Foundation**.
2. **SHA-256 Checksum (All Releases):**
   ```powershell
   Get-FileHash -Algorithm SHA256 .\WydenSetup-<version>-win-x64.exe
   ```
   Compare the output against `SHA256SUMS.txt` attached to the official GitHub Release.
