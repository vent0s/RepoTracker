; App identity and install mode must remain stable across releases.
#ifndef PayloadDir
  #error PayloadDir is required; run build-installer.ps1.
#endif
#ifndef ProductId
  #define ProductId "Septim.RepoTracker"
#endif
#ifndef ProductName
  #define ProductName "RepoTracker"
#endif
#ifndef AppPathName
  #define AppPathName "RepoTracker.Desktop.exe"
#endif
#ifndef RunningMutex
  #define RunningMutex "Local\Septim.RepoTracker.Installed"
#endif
#ifndef StartupPrefix
  #define StartupPrefix "RepoTracker."
#endif

[Setup]
AppId={#ProductId}
AppName={#ProductName}
AppVersion={#ReleaseVersion}
AppPublisher=RepoTracker
VersionInfoVersion={#ReleaseFileVersion}
DefaultDirName={localappdata}\Programs\{#ProductName}
DefaultGroupName={#ProductName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
UsePreviousAppDir=yes
DisableDirPage=auto
DisableProgramGroupPage=yes
AllowNoIcons=yes
AllowRootDirectory=no
AllowUNCPath=no
AllowNetworkDrive=no
UninstallDisplayIcon={app}\RepoTracker.Desktop.exe
UninstallDisplayName={#ProductName}
SetupMutex=Local\{#ProductId}.Setup
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=yes
OutputDir={#OutputDir}
OutputBaseFilename=RepoTracker-{#ReleaseVersion}-win-x64-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\RepoTracker.Desktop\Assets\RepoTracker.ico

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.UpgradePath=检测到已安装版本。请使用原安装位置：%1
english.UpgradePath=An installation already exists. Please use its registered directory: %1
chinesesimplified.NewerVersion=已安装较新版本。为保护配置，安装程序不会降级覆盖。
english.NewerVersion=A newer version is installed. Downgrading is blocked to protect your settings.
chinesesimplified.NonEmpty=首次安装请选择新的空文件夹。用户配置会自动从原数据目录读取。
english.NonEmpty=Choose a new empty folder for the first installation. Existing settings are read from your separate data folder.
chinesesimplified.CloseBeforeUninstall=请先从 RepoTracker 托盘菜单选择“退出”，然后重新卸载。仓库和个人设置会保留。
english.CloseBeforeUninstall=Exit RepoTracker from its tray menu before uninstalling. Your repositories and settings will be preserved.
chinesesimplified.Launch=启动 RepoTracker
english.Launch=Launch RepoTracker
chinesesimplified.MigrateTitle=迁移旧便携版
english.MigrateTitle=Migrate an older portable copy
chinesesimplified.MigrateDescription=自动接管检测到的旧便携版，保留配置与仓库。
english.MigrateDescription=Replace detected portable copies while preserving settings and repositories.
chinesesimplified.MigrateDetails=安装会检测当前用户正在运行或已登记自启的便携版，正常关闭旧版，将已有自启切换到安装目录，并在安装成功后删除清单校验通过的旧程序文件。修改过的文件和个人数据会保留。未自动检测到的旧便携版可在下方指定；留空则仅处理自动检测到的版本。
english.MigrateDetails=Setup detects portable copies running in your session or registered for login startup, closes them normally, moves existing startup entries to the installed copy, and removes verified old program files after installation succeeds. Modified files and personal data are preserved. Optionally select another portable folder below; leave blank to use automatic detection only.
chinesesimplified.LegacyDirectory=其他旧便携版目录（可选）：
english.LegacyDirectory=Another old portable folder (optional):
chinesesimplified.MigrationFailed=旧版迁移未完成。请处理下列问题后重试；不要手动删除个人配置。
english.MigrationFailed=Migration could not finish. Resolve the following issue and retry; keep your personal settings.

[Files]
Source: "PortableMigration.ps1"; Flags: dontcopy
Source: "PortableMigration.Core.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; BeforeInstall: CheckPortableStopped
Source: "{#FileList}"; DestDir: "{app}"; DestName: "installed-files.sha256"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#ProductName}"; Filename: "{app}\RepoTracker.Desktop.exe"; AppUserModelID: "{#ProductId}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\{#AppPathName}"; ValueType: string; ValueName: ""; ValueData: "{app}\RepoTracker.Desktop.exe"; Flags: uninsdeletekey

[INI]
Filename: "{app}\installed.ini"; Section: "Installation"; Key: "AppId"; String: "{#ProductId}"; Flags: uninsdeleteentry uninsdeletesectionifempty

[UninstallDelete]
Type: files; Name: "{app}\installed.ini"

[Run]
Filename: "{app}\RepoTracker.Desktop.exe"; Description: "{cm:Launch}"; Flags: nowait postinstall skipifsilent; Check: OfferDefaultLaunch

[Code]
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductId}_is1';
var
  PreviousFiles: TArrayOfString;
  MigrationPage: TInputQueryWizardPage;
  MigrationFailed: Boolean;
  PortableStoppedVerified: Boolean;

procedure InitializeWizard;
begin
  MigrationPage := CreateInputQueryPage(wpSelectDir, CustomMessage('MigrateTitle'),
    CustomMessage('MigrateDescription'), CustomMessage('MigrateDetails'));
  MigrationPage.Add(CustomMessage('LegacyDirectory'), False);
  MigrationPage.Values[0] := ExpandConstant('{param:LEGACYDIR|}');
end;

function RunPortableMigration(const Phase: String): String;
var
  Script, Arguments, Report: String;
  ExitCode, I: Integer;
  Lines: TArrayOfString;
  Succeeded: Boolean;
begin
  Script := ExpandConstant('{tmp}\PortableMigration.ps1');
  if not FileExists(Script) then ExtractTemporaryFile('PortableMigration.ps1');
  if not FileExists(ExpandConstant('{tmp}\PortableMigration.Core.ps1')) then
    ExtractTemporaryFile('PortableMigration.Core.ps1');
  Arguments := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ' + AddQuotes(Script) +
    ' -Phase ' + Phase + ' -TargetDirectory ' + AddQuotes(ExpandConstant('{app}')) +
    ' -PlanPath ' + AddQuotes(ExpandConstant('{tmp}\portable-migration.json')) +
    ' -ReportPath ' + AddQuotes(ExpandConstant('{tmp}\portable-migration-report.txt')) +
    ' -ResourcePath ' + AddQuotes(ExpandConstant('{tmp}\portable-resources.txt')) +
    ' -ProductName ' + AddQuotes('{#ProductName}') + ' -StartupPrefix ' + AddQuotes('{#StartupPrefix}') +
    ' -ReleaseVersion ' + AddQuotes('{#ReleaseVersion}');
  if MigrationPage.Values[0] <> '' then
    Arguments := Arguments + ' -LegacyDirectory ' + AddQuotes(MigrationPage.Values[0]);
  DeleteFile(ExpandConstant('{tmp}\portable-migration-report.txt'));
  Succeeded := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Arguments,
    '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  Report := '';
  if LoadStringsFromFile(ExpandConstant('{tmp}\portable-migration-report.txt'), Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do Report := Report + Lines[I] + #13#10;
  Log('Portable migration ' + Phase + ': ' + Report);
  Result := '';
  if not Succeeded or (ExitCode <> 0) then
    Result := CustomMessage('MigrationFailed') + #13#10 + Report + #13#10 + 'Exit code: ' + IntToStr(ExitCode);
end;

function OfferDefaultLaunch: Boolean;
begin
  Result := not FileExists(ExpandConstant('{tmp}\portable-migration.json.resumed'));
end;

procedure RegisterExtraCloseApplicationsResources;
var
  Resources: TArrayOfString;
  I: Integer;
begin
  if LoadStringsFromFile(ExpandConstant('{tmp}\portable-resources.txt'), Resources) then
    for I := 0 to GetArrayLength(Resources) - 1 do
      if Resources[I] <> '' then
        if not RegisterExtraCloseApplicationsResource(Resources[I]) then
          RaiseException('Cannot register old application for graceful shutdown: ' + Resources[I]);
end;

function GetFileAttributes(FileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function CanonicalDir(const Path: String): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Path));
end;

function InitializeSetup(): Boolean;
var
  OldVersion: String;
  OldPacked, NewPacked: Int64;
begin
  Result := True;
  if RegQueryStringValue(HKCU, UninstallKey, 'DisplayVersion', OldVersion) then
    if StrToVersion(OldVersion, OldPacked) and StrToVersion('{#ReleaseFileVersion}', NewPacked) then
      if ComparePackedVersion(OldPacked, NewPacked) > 0 then begin
        SuppressibleMsgBox(CustomMessage('NewerVersion'), mbError, MB_OK, IDOK);
        Result := False;
      end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  PreviousDir, Target: String;
  Entry: TFindRec;
begin
  Result := '';
  PortableStoppedVerified := False;
  Target := CanonicalDir(ExpandConstant('{app}'));
  if RegQueryStringValue(HKCU, UninstallKey, 'Inno Setup: App Path', PreviousDir) then begin
    if CompareText(CanonicalDir(PreviousDir), Target) <> 0 then begin
      Result := FmtMessage(CustomMessage('UpgradePath'), [PreviousDir]);
      Exit;
    end;
    LoadStringsFromFile(AddBackslash(Target) + 'installed-files.sha256', PreviousFiles);
  end else if FindFirst(AddBackslash(Target) + '*', Entry) then begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then begin
          Result := CustomMessage('NonEmpty');
          Exit;
        end;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
  Result := RunPortableMigration('Prepare');
end;

function SafeOwnedPath(const RelativePath: String): Boolean;
var
  Part: String;
  Attributes: LongWord;
begin
  Result := False;
  if (RelativePath = '') or (Pos(':', RelativePath) > 0) or
     (Pos('..', RelativePath) > 0) or (RelativePath[1] = '\') or
     (RelativePath[1] = '/') then Exit;
  Part := ExpandConstant('{app}') + '\' + RelativePath;
  while Length(Part) >= Length(ExpandConstant('{app}')) do begin
    Attributes := GetFileAttributes(Part);
    if (Attributes <> $FFFFFFFF) and ((Attributes and $400) <> 0) then Exit;
    Part := ExtractFileDir(Part);
  end;
  Result := True;
end;

procedure RemoveObsoletePackageFiles;
var
  CurrentFiles: TArrayOfString;
  I, J: Integer;
  Hash, RelativePath, FilePath: String;
  StillPresent: Boolean;
begin
  if not LoadStringsFromFile(ExpandConstant('{app}\installed-files.sha256'), CurrentFiles) then Exit;
  for I := 0 to GetArrayLength(PreviousFiles) - 1 do begin
    if Copy(PreviousFiles[I], 65, 2) = ' *' then begin
      Hash := Copy(PreviousFiles[I], 1, 64);
      RelativePath := Copy(PreviousFiles[I], 67, MaxInt);
      StillPresent := False;
      for J := 0 to GetArrayLength(CurrentFiles) - 1 do
        if CompareText(Copy(CurrentFiles[J], 67, MaxInt), RelativePath) = 0 then StillPresent := True;
      if not StillPresent and SafeOwnedPath(RelativePath) then begin
        FilePath := ExpandConstant('{app}\') + RelativePath;
        // Never remove modified or unlisted user files, even in the program directory.
        if FileExists(FilePath) then
          if CompareText(GetSHA256OfFile(FilePath), Hash) = 0 then begin
            Log('Removing obsolete package file: ' + RelativePath);
            DeleteFile(FilePath);
          end;
      end;
    end;
  end;
end;

procedure CheckPortableStopped;
var
  Error: String;
begin
  // ssInstall happens BEFORE Restart Manager shutdown; the first payload callback happens after it.
  if not PortableStoppedVerified then begin
    Error := RunPortableMigration('CheckStopped');
    if Error <> '' then RaiseException(Error);
    PortableStoppedVerified := True;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Error: String;
begin
  if CurStep = ssPostInstall then begin
    RemoveObsoletePackageFiles;
    Error := RunPortableMigration('Complete');
    MigrationFailed := Error <> '';
    if MigrationFailed then SuppressibleMsgBox(Error, mbError, MB_OK, IDOK);
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if MigrationFailed then Result := 20;
end;

function InitializeUninstall(): Boolean;
begin
  Result := not CheckForMutexes('{#RunningMutex}');
  if not Result then SuppressibleMsgBox(CustomMessage('CloseBeforeUninstall'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Names: TArrayOfString;
  I: Integer;
  Command, Prefix: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  // Remove only login entries pointing at this exact installed executable.
  Prefix := '"' + ExpandConstant('{app}\RepoTracker.Desktop.exe') + '" --profile "';
  if RegGetValueNames(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Copy(Names[I], 1, 12) = 'RepoTracker.' then
        if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', Names[I], Command) then
          if CompareText(Copy(Command, 1, Length(Prefix)), Prefix) = 0 then
            RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', Names[I]);
end;
