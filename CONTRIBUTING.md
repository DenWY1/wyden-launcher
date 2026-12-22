# Contributing to Wyden Launcher

Thank you for your interest in contributing to **Wyden Launcher**!

## Ways to Contribute

- **Report bugs:** Open an issue using the [Bug Report](.github/ISSUE_TEMPLATE/bug_report.yml) form and attach relevant lines from `%APPDATA%\Wyden\logs\launcher.log`.
- **Suggest improvements:** Use the [Feature Request](.github/ISSUE_TEMPLATE/feature_request.yml) form.
- **Submit code or localization fixes:** Fork the repository, create a feature branch from `main`, and open a Pull Request.

## Development Setup

### Prerequisites
- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build, Test & Run
```powershell
dotnet build Wyden.sln -c Debug
dotnet test Wyden.sln -c Release
dotnet run --project src/Wyden.UI/Wyden.UI.csproj
```

## Guidelines

1. **Architecture:** Keep domain models and interfaces in `Wyden.Core` (zero Avalonia/UI references), backend services in `Wyden.Infrastructure`, and Avalonia views/ViewModels in `Wyden.UI`.
2. **Localization:** Any user-visible string added to `src/Wyden.UI/Localization/Strings.ru.axaml` must have a matching key in `src/Wyden.UI/Localization/Strings.en.axaml`.
3. **Tests:** Run `dotnet test Wyden.sln -c Release` and make sure all tests pass with zero build warnings before opening a PR.
4. **Secrets:** Never commit API keys, tokens, or `Directory.Build.secrets.props`.
5. **License:** All contributions to this repository are licensed under **GNU GPL-3.0** (see [LICENSE](LICENSE)).

## Security & Code Signing

If you discover a security vulnerability, please avoid posting exploit details publicly in an issue and contact the maintainer privately. See [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for release signing rules.
