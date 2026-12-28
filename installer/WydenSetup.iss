; Wyden Launcher - Windows Installer & Dependency Bootstrapper (Inno Setup 6.2+)
;
; Modes (pass via ISCC /D flags):
;   Self-contained bundled (default recommended: .NET 10 bundled, zero .NET download):
;     iscc /DAppVersion=0.2.0-beta /DSELF_CONTAINED installer\WydenSetup.iss
;   Framework-dependent bundled (smaller size, auto-downloads .NET 10 + VC++ if missing):
;     iscc /DAppVersion=0.2.0-beta installer\WydenSetup.iss
;   Thin Web Bootstrapper (downloads app zip from wydenmc.net + auto-installs runtimes):
;     iscc /DAppVersion=0.2.0-beta /DWEB_BOOTSTRAPPER /DAppZipSha256=<sha256> installer\WydenSetup.iss

#ifndef AppVersion
  #define AppVersion "0.2.0-beta"
#endif

#ifndef AppNumericVersion
  #define AppNumericVersion "0.2.0.0"
#endif

#ifndef BaseDownloadUrl
  #define BaseDownloadUrl "https://wydenmc.net/releases"
#endif

#ifndef AppZipSha256
  #define AppZipSha256 ""
#endif

#define AppName "Wyden Launcher"
#define AppShortName "Wyden"
#define AppPublisher "Wyden"
#define AppURL "https://wydenmc.net"
#define AppExeName "WyDen.exe"
#define DotNetDesktopUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"
#define VcRedistUrl "https://aka.ms/vs/17/release/vc_redist.x64.exe"
#define AppZipUrl BaseDownloadUrl + "/" + AppVersion + "/Wyden-" + AppVersion + "-win-x64.zip"

[Setup]
AppId={{8E9D2C4A-4B18-4D7E-A7C2-6B5138C91E40}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
AppUpdatesURL={#AppURL}
VersionInfoVersion={#AppNumericVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppNumericVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoDescription={#AppName} Setup ({#AppVersion})
DefaultDirName={autopf}\{#AppShortName}
DefaultGroupName={#AppName}
LicenseFile=..\LICENSE
SetupIconFile=..\src\Wyden.UI\Assets\Brand\wyden.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=output
#ifdef WEB_BOOTSTRAPPER
OutputBaseFilename=WydenSetup-{#AppVersion}-online-x64
#else
OutputBaseFilename=WydenSetup-{#AppVersion}-win-x64
#endif
AppMutex=Local\WydenLauncher_SingleInstance_v1
CloseApplications=yes
CloseApplicationsFilter=WyDen.exe
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.DownloadingDeps=Загрузка компонентов...
russian.DownloadingDepsDesc=Установщик загружает недостающие системные компоненты и файлы Wyden Launcher.
russian.InstallingDotNet=Установка .NET 10 Desktop Runtime (x64)...
russian.InstallingVcRedist=Установка Microsoft Visual C++ Redistributable (x64)...
russian.ExtractingApp=Распаковка Wyden Launcher...
russian.DownloadFailed=Не удалось загрузить необходимые файлы:%n%1%n%nПроверьте подключение к интернету и повторите попытку.
russian.InstallDepFailed=Ошибка установки системного компонента (%1). Код возврата: %2.
russian.InstallDepElevationCancelled=Установка компонента (%1) была отменена или не получила права администратора (код: %2).%n%nПодтвердите запрос UAC или установите компонент вручную и повторите установку.
russian.InstallDepVerifyFailed=Установщик компонента (%1) завершился, но компонент не обнаружен в системе. Возможно, установка была отменена или требует перезагрузки Windows.
russian.ExtractFailed=Не удалось распаковать архив Wyden Launcher (код возврата: %1).
russian.DesktopIcon=Создать ярлык на рабочем столе
russian.RemoveUserDataPrompt=Удалить также локальные данные Wyden Launcher (сборки, моды, миры, скриншоты и настройки в %1)?%n%nНажмите «Нет», чтобы сохранить все сборки и миры для будущих установок.
english.DownloadingDeps=Downloading required components...
english.DownloadingDepsDesc=Setup is downloading missing runtime dependencies and Wyden Launcher files.
english.InstallingDotNet=Installing .NET 10 Desktop Runtime (x64)...
english.InstallingVcRedist=Installing Microsoft Visual C++ Redistributable (x64)...
english.ExtractingApp=Extracting Wyden Launcher...
english.DownloadFailed=Failed to download required files:%n%1%n%nCheck your internet connection and try again.
english.InstallDepFailed=Failed to install system component (%1). Exit code: %2.
english.InstallDepElevationCancelled=Installation of component (%1) was cancelled or elevation was denied (code: %2).%n%nPlease approve the UAC prompt or install the component manually and retry.
english.InstallDepVerifyFailed=Component installer (%1) finished, but the component was not detected on this system. Installation may have been cancelled or requires a Windows restart.
english.ExtractFailed=Failed to extract Wyden Launcher archive (exit code: %1).
english.DesktopIcon=Create a desktop shortcut
english.RemoveUserDataPrompt=Also remove Wyden Launcher user data (instances, mods, worlds, screenshots, and settings in %1)?%n%nClick "No" to keep your instances and worlds for future installations.

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
#ifndef WEB_BOOTSTRAPPER
Source: "staging\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#endif
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon; Check: ShouldCreateDesktopIcon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  DownloadPage: TDownloadWizardPage;
  NeedDotNet10: Boolean;
  NeedVcRedist: Boolean;

function HasVcRedistX64(): Boolean;
var
  Installed: Cardinal;
begin
  Result :=
    RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', Installed)
    and (Installed = 1);
end;

function ShouldCreateDesktopIcon(): Boolean;
begin
  // Preserve existing desktop shortcut on upgrades so Windows Explorer keeps its icon position.
  Result := not FileExists(ExpandConstant('{autodesktop}\{#AppName}.lnk'));
end;

function HasDotNet10InRoot(const RootDir: String): Boolean;
var
  FindRec: TFindRec;
  Pattern: String;
begin
  Result := False;
  if RootDir = '' then
    Exit;

  Pattern := AddBackslash(RootDir) + 'shared\Microsoft.WindowsDesktop.App\10.0.*';
  if FindFirst(Pattern, FindRec) then
  begin
    try
      Result := True;
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasDotNet10DesktopX64(): Boolean;
var
  UserProfileDir: String;
  DotNetRootDir: String;
begin
  if HasDotNet10InRoot(ExpandConstant('{commonpf64}\dotnet')) then
  begin
    Result := True;
    Exit;
  end;

  if HasDotNet10InRoot(ExpandConstant('{localappdata}\Microsoft\dotnet')) then
  begin
    Result := True;
    Exit;
  end;

  UserProfileDir := GetEnv('USERPROFILE');
  if (UserProfileDir <> '') and HasDotNet10InRoot(AddBackslash(UserProfileDir) + '.dotnet') then
  begin
    Result := True;
    Exit;
  end;

  DotNetRootDir := GetEnv('DOTNET_ROOT');
  if (DotNetRootDir <> '') and HasDotNet10InRoot(DotNetRootDir) then
  begin
    Result := True;
    Exit;
  end;

  Result := False;
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(
    CustomMessage('DownloadingDeps'),
    CustomMessage('DownloadingDepsDesc'),
    @OnDownloadProgress);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  HasDownloads: Boolean;
begin
  Result := True;
  if CurPageID = wpReady then
  begin
    DownloadPage.Clear;

    NeedVcRedist := not HasVcRedistX64();
#ifdef SELF_CONTAINED
    NeedDotNet10 := False;
#else
    NeedDotNet10 := not HasDotNet10DesktopX64();
#endif

    if NeedVcRedist then
      DownloadPage.Add('{#VcRedistUrl}', 'vc_redist.x64.exe', '');

    if NeedDotNet10 then
      DownloadPage.Add('{#DotNetDesktopUrl}', 'windowsdesktop-runtime-10-x64.exe', '');

#ifdef WEB_BOOTSTRAPPER
    DownloadPage.Add('{#AppZipUrl}', 'Wyden-win-x64.zip', '{#AppZipSha256}');
    HasDownloads := True;
#else
    HasDownloads := NeedVcRedist or NeedDotNet10;
#endif

    if HasDownloads then
    begin
      DownloadPage.Show;
      try
        try
          DownloadPage.Download;
        except
          if DownloadPage.AbortedByUser then
          begin
            Result := False;
          end
          else
          begin
            SuppressibleMsgBox(
              FmtMessage(CustomMessage('DownloadFailed'), [GetExceptionMessage]),
              mbCriticalError, MB_OK, IDOK);
            Result := False;
          end;
        end;
      finally
        DownloadPage.Hide;
      end;
    end;
  end;
end;

procedure RunRuntimeInstaller(const FilePath, QuietParams, PassiveParams, DisplayName: String; const VerifyKind: String);
var
  ResultCode: Integer;
  ErrorCode: Integer;
  Verified: Boolean;
begin
  WizardForm.StatusLabel.Caption := DisplayName;

  if IsAdminInstallMode then
  begin
    // Already elevated: Exec waits and returns the exact installer exit code.
    if not Exec(FilePath, QuietParams, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      RaiseException(FmtMessage(CustomMessage('InstallDepFailed'), [DisplayName, IntToStr(ResultCode)]));
    end;
    // 0 = success, 3010 = reboot required (deferred), 1638 = newer version already installed
    if (ResultCode <> 0) and (ResultCode <> 3010) and (ResultCode <> 1638) then
    begin
      RaiseException(FmtMessage(CustomMessage('InstallDepFailed'), [DisplayName, IntToStr(ResultCode)]));
    end;
  end
  else
  begin
    // Per-user install: request UAC elevation only when a system runtime is actually missing.
    // ShellExec does not return the child process exit code on success, so we verify state afterwards.
    if not ShellExec('runas', FilePath, PassiveParams, '', SW_SHOWNORMAL, ewWaitUntilTerminated, ErrorCode) then
    begin
      RaiseException(FmtMessage(CustomMessage('InstallDepElevationCancelled'), [DisplayName, IntToStr(ErrorCode)]));
    end;

    if VerifyKind = 'vcredist' then
      Verified := HasVcRedistX64()
    else if VerifyKind = 'dotnet10' then
      Verified := HasDotNet10DesktopX64()
    else
      Verified := True;

    if not Verified then
    begin
      RaiseException(FmtMessage(CustomMessage('InstallDepVerifyFailed'), [DisplayName]));
    end;
  end;
end;

#ifdef WEB_BOOTSTRAPPER
function EscapePowerShellSingleQuoted(const Value: String): String;
begin
  Result := Value;
  StringChangeEx(Result, '''', '''''', True);
end;
#endif

procedure CurStepChanged(CurStep: TSetupStep);
#ifdef WEB_BOOTSTRAPPER
var
  ResultCode: Integer;
  ZipPath: String;
  DestPath: String;
  ExtractCmd: String;
#endif
begin
  if CurStep = ssInstall then
  begin
    if NeedVcRedist then
    begin
      RunRuntimeInstaller(
        ExpandConstant('{tmp}\vc_redist.x64.exe'),
        '/install /quiet /norestart',
        '/install /passive /norestart',
        CustomMessage('InstallingVcRedist'),
        'vcredist');
    end;

    if NeedDotNet10 then
    begin
      RunRuntimeInstaller(
        ExpandConstant('{tmp}\windowsdesktop-runtime-10-x64.exe'),
        '/install /quiet /norestart',
        '/install /passive /norestart',
        CustomMessage('InstallingDotNet'),
        'dotnet10');
    end;
  end
  else if CurStep = ssPostInstall then
  begin
#ifdef WEB_BOOTSTRAPPER
    WizardForm.StatusLabel.Caption := CustomMessage('ExtractingApp');
    ZipPath := EscapePowerShellSingleQuoted(ExpandConstant('{tmp}\Wyden-win-x64.zip'));
    DestPath := EscapePowerShellSingleQuoted(ExpandConstant('{app}'));
    ExtractCmd := '-NoProfile -ExecutionPolicy Bypass -Command "Expand-Archive -LiteralPath ''' + ZipPath + ''' -DestinationPath ''' + DestPath + ''' -Force"';
    if not Exec('powershell.exe', ExtractCmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    begin
      RaiseException(FmtMessage(CustomMessage('ExtractFailed'), [IntToStr(ResultCode)]));
    end;
#endif
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  UserDataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    UserDataDir := ExpandConstant('{userappdata}\Wyden');
    if DirExists(UserDataDir) then
    begin
      if SuppressibleMsgBox(
        FmtMessage(CustomMessage('RemoveUserDataPrompt'), [UserDataDir]),
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      begin
        DelTree(UserDataDir, True, True, True);
      end;
    end;
  end;
end;
