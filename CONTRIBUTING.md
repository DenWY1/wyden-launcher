# Contributing to Wyden Launcher

Thank you for your interest in contributing to **Wyden Launcher**!

## Requirements

- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

## Building & Testing Locally

```powershell
dotnet build Wyden.sln -c Debug
dotnet test Wyden.sln -c Debug
dotnet run --project src/Wyden.UI/Wyden.UI.csproj
```

### Optional: Local CurseForge API Key

Public source control does not contain any CurseForge API keys. To test CurseForge catalog queries locally, either:
1. Enter your own key in **Settings → Integrations → Use custom CurseForge API Key**, or
2. Copy `Directory.Build.secrets.props.example` to `Directory.Build.secrets.props` (git-ignored) and paste your key inside `<WydenCurseForgeApiKey>`.

## Architecture Guidelines

- Keep `src/Wyden.Core` free of any Avalonia or UI dependencies.
- All UI styling must use theme `DynamicResource` tokens (no hardcoded hex colors in `Views/` or `Controls/`).
- Keep `Strings.ru.axaml` and `Strings.en.axaml` strictly in 1:1 key parity.
- All views, windows, controls, and `DataTemplate`s must specify `x:DataType` (compiled bindings).
- Do not introduce WebView, Electron, or embedded browser dependencies.

## License

By contributing to this repository, you agree that your contributions will be licensed under the **GNU General Public License v3.0 (GPL-3.0)**.
