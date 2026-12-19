# Security Policy

## Supported Versions

Only the latest release of **Wyden Launcher** receives security fixes.

## Reporting a Vulnerability

If you discover a security vulnerability (such as token exposure, Zip Slip / path traversal, command injection, or updater integrity bypass):

- **Do not** open a public GitHub issue with exploit details.
- Report it privately via GitHub Security Advisories on this repository or contact the maintainer through [wydenmc.net](https://wydenmc.net).
- Include reproduction steps, affected version, and any relevant details.

## Client Security Design

- OAuth tokens, proxy passwords, CurseForge API keys, and AI API keys are encrypted at rest with **Windows DPAPI** (`ProtectedData`, `DataProtectionScope.CurrentUser`), and plaintext byte buffers are zeroed after use.
- Archive extraction (`.mrpack`, `.zip`, world backups) enforces strict path-traversal protection (`ZipSlipGuard`).
- No embedded browser/WebView is used for Microsoft sign-in; OAuth uses Microsoft Live Device Code Flow in the user's system browser.
- No CurseForge API keys are committed to public source control; official builds inject protected keys at build time via CI secrets.
