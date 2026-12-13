#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$CompilerPath = (Join-Path $PSScriptRoot '../.local/installer-tools/inno-7.1.0/ISCC.exe'),
    [switch]$DisposableWindowsEnvironment
)
$ErrorActionPreference = 'Stop'
# This suite really installs/uninstalls EXEs and writes startup entries. Never run by default on a workstation.
if (!$DisposableWindowsEnvironment) {
    throw 'Native installer tests require a disposable Windows environment and -DisposableWindowsEnvironment. Use PortableMigration.Tests.ps1 for local simulation.'
}
$fixtureName = 'installer-' + [guid]::NewGuid().ToString('N').Substring(0,8)
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ('../.artifacts/' + $fixtureName)))
$appId = 'Septim.RepoTracker.InstallerTests'
$uninstallKey = "HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall/${appId}_is1"
$appPathKey = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/App Paths/RepoTracker.InstallerTests.exe'
$target = Join-Path $root 'installed 中文'
$runKey = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Run'
$ownRunName = 'RepoTracker.InstallerTests.Owned'
$foreignRunName = 'RepoTracker.InstallerTests.Foreign'
$portableRunName = 'RepoTracker.InstallerTests.Portable'
if ((Test-Path -LiteralPath $root) -or (Test-Path -LiteralPath $uninstallKey) -or (Test-Path -LiteralPath $appPathKey)) { throw 'Installer fixture already exists. Inspect before retrying.' }
if ((Get-ItemProperty -LiteralPath $runKey).PSObject.Properties.Name -contains $ownRunName -or
    (Get-ItemProperty -LiteralPath $runKey).PSObject.Properties.Name -contains $foreignRunName -or
    (Get-ItemProperty -LiteralPath $runKey).PSObject.Properties.Name -contains $portableRunName) { throw 'Fixture startup values already exist.' }
New-Item -ItemType Directory -Path $root | Out-Null
$profile = Join-Path $root 'external profile'
New-Item -ItemType Directory -Path $profile | Out-Null
$state = Join-Path $profile 'state.json'
'{"repositories":["keep"],"language":"zh-Hans"}' | Set-Content -LiteralPath $state
$stateHash = (Get-FileHash -LiteralPath $state).Hash
$checks = [Collections.Generic.List[string]]::new()
$portableProcess = $null

function Invoke-Setup([string]$File, [string[]]$Extra, [string]$Log, [switch]$ExpectFailure) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true; $start.WindowStyle = 'Hidden'
    foreach ($arg in @('/VERYSILENT','/SUPPRESSMSGBOXES','/SP-','/NORESTART','/RESTARTEXITCODE=3010',"/LOG=$Log") + $Extra) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(90000)) {
            $process.Kill($true); $process.WaitForExit(10000) | Out-Null
            throw 'Fixture installer exceeded 90 seconds; owned process tree stopped before cleanup.'
        }
        if ($ExpectFailure) { if ($process.ExitCode -eq 0) { throw 'Expected the installer to reject this operation.' } }
        elseif ($process.ExitCode -ne 0) { throw "Installer returned $($process.ExitCode); see $Log" }
        # Inno's uninstaller can finish its launcher before the temporary child closes the log.
        $logClosed = $false
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while ([DateTime]::UtcNow -lt $deadline) {
            try {
                $stream = [IO.File]::Open($Log, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
                $stream.Dispose(); $logClosed = $true; break
            } catch [IO.IOException] { Start-Sleep -Milliseconds 100 }
        }
        if (!$logClosed) { throw 'Installer child still owns its log; retaining fixture for inspection.' }
    } finally { $process.Dispose() }
}

try {
    $setups = @{}
    foreach ($version in @('0.4.0','0.5.0')) {
        $payload = Join-Path $root "payload-$version"
        New-Item -ItemType Directory -Path $payload | Out-Null
        # A tiny native-window fixture allows Restart Manager shutdown without a product profile or tray icon.
        $source = Join-Path $root "fixture-$version.cs"
        @'
using System;
using System.IO;
using System.Windows.Forms;
[assembly:System.Reflection.AssemblyFileVersion("VERSION.0")]
class Fixture : Form {
    string root = AppDomain.CurrentDomain.BaseDirectory;
    [STAThread] static void Main() {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        if (File.Exists(Path.Combine(root, "hold"))) Application.Run(new Fixture());
        else if (File.Exists(Path.Combine(root, "record-start"))) File.WriteAllText(Path.Combine(root, "resumed-command.txt"), Environment.CommandLine);
    }
    Fixture() { Text = "RepoTracker installer fixture"; ShowInTaskbar = false; Opacity = 0; Width = 1; Height = 1; }
    protected override void WndProc(ref Message message) {
        if (message.Msg == 0x11 || message.Msg == 0x16 || message.Msg == 0x10)
            File.AppendAllText(Path.Combine(root, "shutdown-messages.txt"), message.Msg + ":" + message.WParam + ":" + message.LParam + Environment.NewLine);
        if (message.Msg == 0x11 && File.Exists(Path.Combine(root, "refuse-close"))) { message.Result = IntPtr.Zero; return; }
        if (message.Msg == 0x16 && message.WParam != IntPtr.Zero) File.WriteAllText(Path.Combine(root, "closed-normally"), "yes");
        base.WndProc(ref message);
    }
    protected override void OnFormClosing(FormClosingEventArgs args) {
        if (File.Exists(Path.Combine(root, "refuse-close"))) args.Cancel = true;
        base.OnFormClosing(args);
    }
}
'@.Replace('VERSION', $version) | Set-Content -LiteralPath $source
        & "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:winexe /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "/out:$(Join-Path $payload 'RepoTracker.Desktop.exe')" $source
        if ($LASTEXITCODE -ne 0) { throw 'Fixture PE compilation failed.' }
        if ($version -eq '0.4.0') {
            'old runtime' | Set-Content -LiteralPath (Join-Path $payload 'obsolete.dll')
            'original' | Set-Content -LiteralPath (Join-Path $payload 'modified.txt')
        } else {
            'record test resume only' | Set-Content -LiteralPath (Join-Path $payload 'record-start')
        }
        $list = Join-Path $root "files-$version.sha256"
        Get-ChildItem -LiteralPath $payload -File | ForEach-Object { '{0} *{1}' -f (Get-FileHash -LiteralPath $_.FullName).Hash,$_.Name } | Set-Content -LiteralPath $list -Encoding utf8BOM
        & $CompilerPath /Qp "/DPayloadDir=$payload" "/DReleaseVersion=$version" "/DReleaseFileVersion=$version.0" "/DOutputDir=$root" "/DFileList=$list" "/DProductId=$appId" '/DProductName=RepoTracker Installer Tests' '/DAppPathName=RepoTracker.InstallerTests.exe' '/DRunningMutex=Local\Septim.RepoTracker.InstallerTests' '/DStartupPrefix=RepoTracker.InstallerTests.' (Join-Path $PSScriptRoot '../installer/RepoTracker.iss')
        if ($LASTEXITCODE -ne 0) { throw 'Fixture installer compilation failed.' }
        $setups[$version] = Join-Path $root "RepoTracker-$version-win-x64-Setup.exe"
    }
    $occupied = Join-Path $root 'occupied'
    New-Item -ItemType Directory -Path $occupied | Out-Null
    'leave this alone' | Set-Content -LiteralPath (Join-Path $occupied 'personal.txt')
    Invoke-Setup $setups['0.4.0'] @("/DIR=$occupied") (Join-Path $root 'reject-nonempty.log') -ExpectFailure
    if ((Get-Content -LiteralPath (Join-Path $occupied 'personal.txt') -Raw).Trim() -ne 'leave this alone') { throw 'First install changed an occupied destination.' }
    Invoke-Setup $setups['0.4.0'] @("/DIR=$target") (Join-Path $root 'install.log')
    if ((Get-ItemProperty -LiteralPath $uninstallKey).DisplayVersion -ne '0.4.0') { throw 'First install did not register its version.' }
    if ((Get-Item -LiteralPath $appPathKey).GetValue('') -ne (Join-Path $target 'RepoTracker.Desktop.exe')) { throw 'App Paths registration is incorrect.' }
    $shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'RepoTracker Installer Tests.lnk'
    if (!(Test-Path -LiteralPath $shortcut)) { throw 'Start menu shortcut missing.' }
    $checks.Add('Fresh install: version, App Paths, Chinese destination and Start menu registration.')
    'user data' | Set-Content -LiteralPath (Join-Path $target 'personal.txt')
    'user changed this' | Set-Content -LiteralPath (Join-Path $target 'modified.txt')
    $ownCommand = '"' + (Join-Path $target 'RepoTracker.Desktop.exe') + '" --profile "' + $profile + '" --minimized'
    $foreignCommand = '"E:\Different App\RepoTracker.Desktop.exe" --profile "E:\Other Profile" --minimized'
    New-ItemProperty -LiteralPath $runKey -Name $ownRunName -Value $ownCommand | Out-Null
    New-ItemProperty -LiteralPath $runKey -Name $foreignRunName -Value $foreignCommand | Out-Null
    $portable = Join-Path $root 'old portable 中文'
    New-Item -ItemType Directory -Path $portable | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'payload-0.4.0/RepoTracker.Desktop.exe') -Destination $portable
    'obsolete runtime' | Set-Content -LiteralPath (Join-Path $portable 'old.dll')
    'original' | Set-Content -LiteralPath (Join-Path $portable 'modified.txt')
    'personal config' | Set-Content -LiteralPath (Join-Path $portable 'state.json')
    $portableFiles = @(Get-ChildItem -LiteralPath $portable -File | ForEach-Object {
        @{ Path = $_.Name; Bytes = $_.Length; Sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    @{ FormatVersion = 1; Product = 'RepoTracker Installer Tests'; Version = '0.4.0'; RuntimeIdentifier = 'win-x64';
        Deployment = 'self-contained portable folder'; Files = $portableFiles } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $portable 'package-manifest.json') -Encoding utf8
    'user edit' | Set-Content -LiteralPath (Join-Path $portable 'modified.txt')
    'unlisted personal file' | Set-Content -LiteralPath (Join-Path $portable 'personal.txt')
    'hold' | Set-Content -LiteralPath (Join-Path $portable 'hold')
    $portableCommand = '"' + (Join-Path $portable 'RepoTracker.Desktop.exe') + '" --profile "' + $profile + '" --minimized'
    New-ItemProperty -LiteralPath $runKey -Name $portableRunName -Value $portableCommand | Out-Null
    # Access denied/security blocks fail immediately; never retry execution automatically.
    $fixtureStart = [Diagnostics.ProcessStartInfo]::new((Join-Path $portable 'RepoTracker.Desktop.exe'))
    $fixtureStart.UseShellExecute = $false
    $fixtureStart.CreateNoWindow = $true
    $fixtureStart.WindowStyle = 'Hidden'
    foreach ($argument in @('--profile',$profile,'--minimized')) { $fixtureStart.ArgumentList.Add($argument) }
    $portableProcess = [Diagnostics.Process]::Start($fixtureStart)
    if (!$portableProcess.WaitForInputIdle(10000)) { throw 'Portable fixture did not initialize its message loop.' }
    Invoke-Setup $setups['0.5.0'] @("/DIR=$(Join-Path $root 'wrong path')") (Join-Path $root 'reject-path.log') -ExpectFailure
    'refuse session close' | Set-Content -LiteralPath (Join-Path $portable 'refuse-close')
    Invoke-Setup $setups['0.5.0'] @() (Join-Path $root 'reject-busy-portable.log') -ExpectFailure
    if ($portableProcess.HasExited -or !(Test-Path -LiteralPath (Join-Path $portable 'RepoTracker.Desktop.exe')) -or
        (Get-ItemProperty -LiteralPath $runKey).$portableRunName -ne $portableCommand -or
        (Get-ItemProperty -LiteralPath $uninstallKey).DisplayVersion -ne '0.4.0') { throw 'Refused shutdown did not preserve old application and settings.' }
    Remove-Item -LiteralPath (Join-Path $portable 'refuse-close')
    $checks.Add('Refused graceful shutdown blocks installation before replacing files or changing startup; the old process is not killed.')
    Invoke-Setup $setups['0.5.0'] @() (Join-Path $root 'upgrade.log')
    if (!$portableProcess.WaitForExit(10000) -or !(Test-Path -LiteralPath (Join-Path $portable 'closed-normally'))) { throw 'Portable fixture was not closed gracefully.' }
    if ((Test-Path -LiteralPath (Join-Path $portable 'RepoTracker.Desktop.exe')) -or
        (Test-Path -LiteralPath (Join-Path $portable 'old.dll'))) { throw 'Verified old portable files were not removed.' }
    if ((Get-Content -LiteralPath (Join-Path $portable 'modified.txt') -Raw).Trim() -ne 'user edit' -or
        !(Test-Path -LiteralPath (Join-Path $portable 'personal.txt')) -or
        (Get-Content -LiteralPath (Join-Path $portable 'state.json') -Raw).Trim() -ne 'personal config') { throw 'Portable migration changed user files.' }
    if ((Get-ItemProperty -LiteralPath $runKey).$portableRunName -ne $ownCommand) { throw 'Portable startup did not move to the installed path with its original profile.' }
    $resumeLog = Join-Path $target 'resumed-command.txt'
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (!(Test-Path -LiteralPath $resumeLog) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
    if (!(Test-Path -LiteralPath $resumeLog) -or (Get-Content -LiteralPath $resumeLog -Raw) -notlike ('*' + $profile + '*')) { throw 'Installed copy did not resume with the old profile.' }
    $checks.Add('Running portable copy: graceful shutdown, original-profile startup migration, verified-file removal and preservation of modified/unlisted/config files.')
    if ((Get-ItemProperty -LiteralPath $uninstallKey).DisplayVersion -ne '0.5.0' -or (Test-Path -LiteralPath (Join-Path $target 'obsolete.dll'))) { throw 'Upgrade or obsolete file removal failed.' }
    if ((Get-Content -LiteralPath (Join-Path $target 'modified.txt') -Raw).Trim() -ne 'user changed this') { throw 'Upgrade deleted a modified file.' }
    if ((Get-ItemProperty -LiteralPath $runKey).$ownRunName -ne $ownCommand) { throw 'Upgrade changed the existing startup preference.' }
    $checks.Add('Upgrade reuses registered location, replaces files, removes obsolete unchanged files, preserves modified files and startup preference.')
    Invoke-Setup $setups['0.4.0'] @() (Join-Path $root 'reject-downgrade.log') -ExpectFailure
    if ((Get-ItemProperty -LiteralPath $uninstallKey).DisplayVersion -ne '0.5.0') { throw 'Downgrade changed registration.' }
    $checks.Add('Relocation and downgrade are rejected without changing the installed version.')
    $running = [Threading.Mutex]::new($false, 'Local\Septim.RepoTracker.InstallerTests')
    try { Invoke-Setup (Join-Path $target 'unins000.exe') @() (Join-Path $root 'reject-running-uninstall.log') -ExpectFailure }
    finally { $running.Dispose() }
    if (!(Test-Path -LiteralPath $uninstallKey)) { throw 'Running uninstall removed registration.' }
    Invoke-Setup (Join-Path $target 'unins000.exe') @() (Join-Path $root 'uninstall.log')
    if ((Test-Path -LiteralPath $uninstallKey) -or (Test-Path -LiteralPath $appPathKey) -or (Test-Path -LiteralPath $shortcut)) { throw 'Uninstall left application registration.' }
    if ((Get-ItemProperty -LiteralPath $runKey).PSObject.Properties.Name -contains $ownRunName) { throw 'Uninstall left its own login entry.' }
    if ((Get-ItemProperty -LiteralPath $runKey).$foreignRunName -ne $foreignCommand) { throw 'Uninstall changed a foreign login entry.' }
    if (!(Test-Path -LiteralPath (Join-Path $target 'personal.txt')) -or (Get-FileHash -LiteralPath $state).Hash -ne $stateHash) { throw 'Uninstall changed user data.' }
    $checks.Add('Uninstall removes registration/shortcut/owned startup only and preserves external profile and unlisted files.')
    $checks | Write-Output
    @{ Passed = $true; Checks = $checks.ToArray(); ProfileHash = $stateHash } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'report.json')
} finally {
    # Only the fixed fixture identity and its own directory are eligible for cleanup.
    if (Test-Path -LiteralPath $uninstallKey) {
        $registered = (Get-ItemProperty -LiteralPath $uninstallKey).'Inno Setup: App Path'
        if ([IO.Path]::GetFullPath($registered).TrimEnd('\') -ne $target) { throw 'Unexpected fixture install path; refusing cleanup.' }
        Invoke-Setup (Join-Path $target 'unins000.exe') @() (Join-Path $root 'cleanup-uninstall.log')
    }
    if ($null -ne $portableProcess) {
        if (!$portableProcess.HasExited) {
            $portableProcess.CloseMainWindow() | Out-Null
            if (!$portableProcess.WaitForExit(3000)) { $portableProcess.Kill(); $portableProcess.WaitForExit(10000) | Out-Null }
        }
        $portableProcess.Dispose()
    }
    foreach ($name in @($ownRunName,$foreignRunName,$portableRunName)) { Remove-ItemProperty -LiteralPath $runKey -Name $name -ErrorAction SilentlyContinue }
}
$evidence = Join-Path $PSScriptRoot ('artifacts/installer-{0}-{1}' -f (Get-Date -Format yyyyMMdd-HHmmss), [guid]::NewGuid().ToString('N').Substring(0,6))
New-Item -ItemType Directory -Path $evidence | Out-Null
Get-ChildItem -LiteralPath $root -File | Where-Object Extension -In @('.log','.json') | Copy-Item -Destination $evidence
$expected = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ('../.artifacts/' + $fixtureName)))
if ((Resolve-Path -LiteralPath $root).Path -ne $expected -or
    @(@(Get-Item -LiteralPath $root -Force) + @(Get-ChildItem -LiteralPath $root -Recurse -Force) | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Unsafe fixture cleanup path.' }
Remove-Item -LiteralPath $root -Recurse -Force
Write-Output "PASS: installer fixture removed. Evidence: $evidence"
