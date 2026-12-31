#Requires -Version 5.1
# Run with Windows PowerShell 5.1 or PowerShell 7. All OS effects are in-memory simulations.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ('../.artifacts/migration-' + [guid]::NewGuid().ToString('N').Substring(0,8))))
$product = 'RepoTracker Migration Tests'
$prefix = 'RepoTracker.MigrationTests.'
$runName = $prefix + [guid]::NewGuid().ToString('N')
$core = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../installer/PortableMigration.Core.ps1'))
. $core
# Tripwires: accidental direct host calls from the core fail before touching the host.
function Get-CimInstance { throw 'Host process access is forbidden in simulation tests.' }
function Invoke-CimMethod { throw 'Host process access is forbidden in simulation tests.' }
function Get-Process { throw 'Host process access is forbidden in simulation tests.' }
function Start-Process { throw 'Launching a real application is forbidden in simulation tests.' }
function Stop-Process { throw 'Stopping a real application is forbidden in simulation tests.' }
function Set-ItemProperty { throw 'Host registry writes are forbidden in simulation tests.' }
function New-ItemProperty { throw 'Host registry writes are forbidden in simulation tests.' }
function Remove-ItemProperty { throw 'Host registry writes are forbidden in simulation tests.' }
$sim = @{
    Startup = @{}; Processes = @(); Launches = [Collections.Generic.List[object]]::new()
    Writes = [Collections.Generic.List[object]]::new(); FailWriteName = ''; FailAfterWrite = $false
    FailLaunch = $false; ReopenOnLaunch = $null
}
$platform = @{
    GetProcesses = { $sim.Processes }.GetNewClosure()
    GetStartup = { return $sim.Startup.Clone() }.GetNewClosure()
    SetStartup = {
        param($Name, $Command)
        $sim.Writes.Add([pscustomobject]@{ Name = $Name; Command = $Command })
        if ($sim.FailWriteName -eq $Name) {
            $sim.FailWriteName = ''
            if ($sim.FailAfterWrite) { $sim.Startup[$Name] = $Command }
            throw 'Simulated startup write denied.'
        }
        $sim.Startup[$Name] = $Command
    }.GetNewClosure()
    StartApplication = {
        param($Executable, $Profile)
        if ($sim.FailLaunch) { throw 'Simulated application launch denied.' }
        $sim.Launches.Add([pscustomobject]@{ Executable = $Executable; Profile = $Profile })
        if ($sim.ReopenOnLaunch) { $sim.Processes = @($sim.ReopenOnLaunch) }
    }.GetNewClosure()
}
$checks = [Collections.Generic.List[string]]::new()
New-Item -ItemType Directory -Path $root | Out-Null
$target = Join-Path $root 'installed'
New-Item -ItemType Directory -Path $target | Out-Null
# These are text/byte fixtures, never executable PE files. Nothing here is installed or launched.
[IO.File]::WriteAllBytes((Join-Path $target 'RepoTracker.Desktop.exe'), [byte[]]@(1,2,3,4))
$newHash = (Get-FileHash -LiteralPath (Join-Path $target 'RepoTracker.Desktop.exe')).Hash
"$newHash *RepoTracker.Desktop.exe" | Set-Content -LiteralPath (Join-Path $target 'installed-files.sha256')
$profile = Join-Path $root 'external profile'
New-Item -ItemType Directory -Path $profile | Out-Null
'{"repositories":[]}' | Set-Content -LiteralPath (Join-Path $profile 'state.json')

function New-Package([string]$Name, [string[]]$Files = @('RepoTracker.Desktop.exe','old.dll')) {
    $directory = Join-Path $root $Name
    New-Item -ItemType Directory -Path $directory | Out-Null
    foreach ($file in $Files) {
        $path = Join-Path $directory $file
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        [IO.File]::WriteAllText($path, "fixture payload: $file")
    }
    $entries = @($Files | ForEach-Object {
        $file = Get-Item -LiteralPath (Join-Path $directory $_)
        @{ Path = $_; Bytes = $file.Length; Sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
    })
    @{ FormatVersion = 1; Product = $product; Version = '0.4.0-preview.3'; RuntimeIdentifier = 'win-x64';
        Deployment = 'self-contained portable folder'; Files = $entries } | ConvertTo-Json -Depth 6 |
        Set-Content -LiteralPath (Join-Path $directory 'package-manifest.json') -Encoding utf8
    return $directory
}
function Invoke-Migration([string]$Phase, [string]$Directory = '', [switch]$Fail, [string]$Reason = '') {
    $result = Invoke-PortableMigration -Phase $Phase -TargetDirectory $target `
        -PlanPath (Join-Path $root 'plan.json') -ReportPath (Join-Path $root 'report.txt') `
        -ResourcePath (Join-Path $root 'resources.txt') -ProductName $product -StartupPrefix $prefix `
        -ReleaseVersion '0.5.2' -LegacyDirectory $Directory -Platform $platform -CurrentSid 'test-user' `
        -SessionId 42 -DefaultProfile (Join-Path $root 'local-app-data/RepoTracker')
    if ($Fail -and $result.ExitCode -eq 0) { throw "Expected rejection for $Phase/$Directory" }
    if (!$Fail -and $result.ExitCode -ne 0) { throw "Helper failed: $($result.Messages -join '; ')" }
    if ($Reason -and ($result.Messages -join '; ') -notlike "*$Reason*") { throw "Unexpected failure: $($result.Messages -join '; ')" }
}
function Old-Command([string]$Directory, [string]$ProfilePath = $profile) {
    return '"' + (Join-Path $Directory 'RepoTracker.Desktop.exe') + '" --profile "' + $ProfilePath + '" --minimized'
}
function Fake-Process([string]$Directory, [string]$ProfilePath = $profile, [int]$Session = 42, [string]$Owner = 'test-user') {
    return [pscustomobject]@{ ExecutablePath = Join-Path $Directory 'RepoTracker.Desktop.exe';
        CommandLine = Old-Command $Directory $ProfilePath; SessionId = $Session; OwnerSid = $Owner }
}

try {
    $clean = New-Package 'clean portable'
    Invoke-Migration Prepare $clean
    Invoke-Migration CheckStopped $clean
    Invoke-Migration Complete $clean
    if (Test-Path -LiteralPath $clean) { throw 'Clean portable package was not completely removed.' }
    if ($sim.Startup.Count -or $sim.Launches.Count) { throw 'Idle migration enabled startup or launched an application.' }
    $checks.Add('Idle explicitly selected portable package is removed; startup stays disabled.')

    $outside = Join-Path $root 'outside.txt'
    'keep outside' | Set-Content -LiteralPath $outside
    $unsafe = New-Package 'traversal'
    $manifestPath = Join-Path $unsafe 'package-manifest.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifest.Files += [pscustomobject]@{ Path = '../outside.txt'; Bytes = (Get-Item $outside).Length; Sha256 = (Get-FileHash $outside).Hash }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath
    Invoke-Migration Prepare $unsafe -Fail
    if ((Get-Content -LiteralPath $outside -Raw).Trim() -ne 'keep outside') { throw 'Escaping path changed user data.' }
    $checks.Add('Manifest path traversal is rejected before any file changes.')

    $linked = New-Package 'linked directory'
    $outsideDirectory = Join-Path $root 'outside directory'
    New-Item -ItemType Directory -Path $outsideDirectory | Out-Null
    'outside data' | Set-Content -LiteralPath (Join-Path $outsideDirectory 'keep.txt')
    $junction = Join-Path $linked 'linked'
    New-Item -ItemType Junction -Path $junction -Target $outsideDirectory | Out-Null
    try {
        $manifestPath = Join-Path $linked 'package-manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $external = Get-Item -LiteralPath (Join-Path $outsideDirectory 'keep.txt')
        $manifest.Files += [pscustomobject]@{ Path = 'linked/keep.txt'; Bytes = $external.Length; Sha256 = (Get-FileHash -LiteralPath $external.FullName).Hash }
        $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath
        Invoke-Migration Prepare $linked -Fail
        if ((Get-Content -LiteralPath $external.FullName -Raw).Trim() -ne 'outside data') { throw 'Junction target was modified.' }
    } finally {
        if ((Split-Path -Parent $junction) -ne $linked) { throw 'Unsafe junction cleanup.' }
        # PS 5.1 Remove-Item prompts for a nonempty junction even with -Force.
        # Nonrecursive Delete removes only this verified junction, never its target.
        if (!((Get-Item -LiteralPath $junction -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Expected a fixture junction.' }
        [IO.Directory]::Delete($junction, $false)
    }
    $checks.Add('Directory junctions are rejected and their external targets remain untouched.')

    $checkout = New-Package 'source checkout'
    New-Item -ItemType Directory -Path (Join-Path $checkout '.git') | Out-Null
    Invoke-Migration Prepare $checkout -Fail
    $newer = New-Package 'newer portable'
    $manifestPath = Join-Path $newer 'package-manifest.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifest.Version = '99.0.0'
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath
    Invoke-Migration Prepare $newer -Fail
    $changed = New-Package 'changed executable'
    'user changed exe' | Set-Content -LiteralPath (Join-Path $changed 'RepoTracker.Desktop.exe')
    Invoke-Migration Prepare $changed -Fail
    Invoke-Migration Prepare $target -Fail
    $checks.Add('Source checkout, newer package, changed executable and install-target overlap are rejected.')

    $protected = New-Package 'protected data' @('RepoTracker.Desktop.exe','old.dll','profile/state.json','nested-repo/keep.txt')
    $innerProfile = Join-Path $protected 'profile'
    @{ repositories = @(@{ worktreeRoot = Join-Path $protected 'nested-repo' }) } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $innerProfile 'state.json')
    $oldCommand = '"' + (Join-Path $protected 'RepoTracker.Desktop.exe') + '" --profile "' + $innerProfile + '" --minimized'
    $sim.Startup[$runName] = $oldCommand
    Invoke-Migration Prepare $protected
    Invoke-Migration Complete $protected
    if ((Test-Path -LiteralPath (Join-Path $protected 'old.dll')) -or
        !(Test-Path -LiteralPath (Join-Path $protected 'profile/state.json')) -or
        !(Test-Path -LiteralPath (Join-Path $protected 'nested-repo/keep.txt'))) { throw 'Profile/repository protection failed.' }
    $expected = '"' + (Join-Path $target 'RepoTracker.Desktop.exe') + '" --profile "' + $innerProfile + '" --minimized'
    if ($sim.Startup[$runName] -ne $expected) { throw 'Custom profile was not preserved in startup.' }
    $sim.Startup.Clear()
    $checks.Add('Custom profile and tracked repository inside the old folder survive; startup keeps its original profile.')

    $race = New-Package 'startup changed'
    $oldCommand = '"' + (Join-Path $race 'RepoTracker.Desktop.exe') + '" --profile "' + $profile + '" --minimized'
    $sim.Startup[$runName] = $oldCommand
    Invoke-Migration Prepare $race
    $sim.Startup[$runName] = 'user changed preference'
    Invoke-Migration Complete $race -Fail
    if (!(Test-Path -LiteralPath (Join-Path $race 'RepoTracker.Desktop.exe')) -or
        $sim.Startup[$runName] -ne 'user changed preference') { throw 'Concurrent startup change was overwritten.' }
    $sim.Startup.Clear()
    $checks.Add('Concurrent startup preference changes abort cleanup and preserve the old package.')

    $changedManifest = New-Package 'manifest changed'
    Invoke-Migration Prepare $changedManifest
    Add-Content -LiteralPath (Join-Path $changedManifest 'package-manifest.json') -Value ' '
    Invoke-Migration Complete $changedManifest -Fail
    if (!(Test-Path -LiteralPath (Join-Path $changedManifest 'RepoTracker.Desktop.exe'))) { throw 'Changed manifest was trusted.' }
    $checks.Add('Manifest changes between discovery and cleanup abort removal.')

    $badTarget = New-Package 'incomplete install'
    Invoke-Migration Prepare $badTarget
    'bad installation' | Set-Content -LiteralPath (Join-Path $target 'RepoTracker.Desktop.exe')
    Invoke-Migration Complete $badTarget -Fail
    if (!(Test-Path -LiteralPath (Join-Path $badTarget 'RepoTracker.Desktop.exe'))) { throw 'Incomplete install removed the old package.' }
    $checks.Add('Failed verification of the new installation prevents deleting the old version.')
    [IO.File]::WriteAllBytes((Join-Path $target 'RepoTracker.Desktop.exe'), [byte[]]@(1,2,3,4))

    $busy = New-Package 'busy portable'
    $sim.Processes = @(Fake-Process $busy)
    $sim.Startup[$runName] = Old-Command $busy
    $beforeStartup = $sim.Startup[$runName]
    Invoke-Migration Prepare
    $writesBefore = $sim.Writes.Count
    Invoke-Migration CheckStopped -Fail -Reason 'Close the old application'
    Invoke-Migration Complete -Fail -Reason 'Close the old application'
    if ($sim.Writes.Count -ne $writesBefore -or $sim.Launches.Count -ne 0 -or
        !(Test-Path -LiteralPath (Join-Path $busy 'old.dll')) -or $sim.Startup[$runName] -ne $beforeStartup) {
        throw 'Refused shutdown changed startup, launched an app, or removed old files.'
    }
    $checks.Add('A still-running old process blocks both installation checkpoint and cleanup without any startup writes or launches.')
    $sim.Processes = @() # Simulates a successful graceful exit; no OS process was ever stopped.
    Invoke-Migration CheckStopped
    Invoke-Migration Complete
    if (Test-Path -LiteralPath $busy) { throw 'Stopped package was not removed.' }
    if ($sim.Launches.Count -ne 1 -or $sim.Launches[0].Profile -ne $profile -or
        $sim.Launches[0].Executable -ne (Join-Path $target 'RepoTracker.Desktop.exe') -or
        $sim.Startup[$runName] -ne (Old-Command $target)) { throw 'Resume did not retain the exact profile and new executable.' }
    $sim.Startup.Clear(); $sim.Launches.Clear()
    $checks.Add('After simulated graceful exit, existing startup and resumed launch use the installed copy and original profile.')

    $foreign = New-Package 'other session'
    foreach ($identity in @(@{Session=43; Owner='test-user'}, @{Session=42; Owner='other-user'})) {
        $sim.Processes = @(Fake-Process $foreign -Session $identity.Session -Owner $identity.Owner)
        Invoke-Migration Prepare $foreign -Fail -Reason 'another session'
    }
    $sim.Processes = @()
    $checks.Add('Other-session and other-user processes reject migration without shutdown attempts.')

    $unknownArgs = New-Package 'unknown running profile'
    $process = Fake-Process $unknownArgs
    $process.CommandLine += ' --unknown-option'
    $sim.Processes = @($process)
    Invoke-Migration Prepare $unknownArgs -Fail -Reason 'Cannot determine the profile'
    $sim.Processes = @()
    $checks.Add('A running old copy with unrecognized profile arguments must be exited manually before migration.')

    $noStartup = New-Package 'running without startup'
    $sim.Processes = @(Fake-Process $noStartup)
    Invoke-Migration Prepare
    $sim.Processes = @()
    Invoke-Migration Complete
    if ($sim.Startup.Count -or $sim.Launches.Count -ne 1) { throw 'Running migration enabled startup or failed to resume.' }
    $sim.Launches.Clear()
    $checks.Add('Running copy with startup disabled resumes without creating a startup entry.')

    $partial = New-Package 'multi startup rollback'
    foreach ($failAfterWrite in @($false,$true)) {
        $sim.Startup[$runName] = Old-Command $partial
        $sim.Startup[($runName + '.second')] = Old-Command $partial (Join-Path $root 'second profile')
        $beforeValues = $sim.Startup.Clone()
        Invoke-Migration Prepare
        $plan = Get-Content -LiteralPath (Join-Path $root 'plan.json') -Raw | ConvertFrom-Json
        $sim.FailWriteName = $plan.Candidates[0].Startup[1].Name
        $sim.FailAfterWrite = $failAfterWrite
        Invoke-Migration Complete -Fail -Reason 'Simulated startup write denied'
        foreach ($name in $beforeValues.Keys) {
            if ($sim.Startup[$name] -ne $beforeValues[$name]) { throw 'Partial startup writes were not rolled back.' }
        }
        if (!(Test-Path -LiteralPath (Join-Path $partial 'RepoTracker.Desktop.exe')) -or
            !(Test-Path -LiteralPath (Join-Path $partial 'old.dll'))) { throw 'Startup failure removed old files.' }
        $sim.Startup.Clear()
    }
    $checks.Add('Failure on a later startup write rolls back earlier writes, including providers that write then throw.')

    $launchFailure = New-Package 'launch failure'
    $sim.Processes = @(Fake-Process $launchFailure)
    $sim.Startup[$runName] = Old-Command $launchFailure
    Invoke-Migration Prepare
    $sim.Processes = @(); $sim.FailLaunch = $true
    Invoke-Migration Complete -Fail -Reason 'Simulated application launch denied'
    if ($sim.Startup[$runName] -ne (Old-Command $launchFailure) -or
        !(Test-Path -LiteralPath (Join-Path $launchFailure 'old.dll'))) { throw 'Failed launch removed old files or failed to restore startup.' }
    $sim.FailLaunch = $false; $sim.Startup.Clear()
    $checks.Add('New application launch failure restores startup and preserves the entire old package.')

    $reopened = New-Package 'reopened during migration'
    $sim.Processes = @(Fake-Process $reopened)
    $sim.Startup[$runName] = Old-Command $reopened
    Invoke-Migration Prepare
    $sim.Processes = @(); $sim.ReopenOnLaunch = Fake-Process $reopened
    Invoke-Migration Complete -Fail -Reason 'Close the old application'
    if ($sim.Startup[$runName] -ne (Old-Command $reopened) -or
        !(Test-Path -LiteralPath (Join-Path $reopened 'old.dll'))) { throw 'Reopened old process was not protected.' }
    $sim.ReopenOnLaunch = $null; $sim.Processes = @(); $sim.Startup.Clear(); $sim.Launches.Clear()
    $checks.Add('Old process reopening before cleanup prevents deletion and rolls startup back.')

    $first = New-Package 'multi candidate first'
    $second = New-Package 'multi candidate second'
    $sim.Startup[$runName] = Old-Command $first
    $sim.Startup[($runName + '.second')] = Old-Command $second
    Invoke-Migration Prepare
    $plan = Get-Content -LiteralPath (Join-Path $root 'plan.json') -Raw | ConvertFrom-Json
    Add-Content -LiteralPath (Join-Path $plan.Candidates[1].Root 'package-manifest.json') -Value ' '
    $writesBefore = $sim.Writes.Count
    Invoke-Migration Complete -Fail -Reason 'Old package changed'
    if ($sim.Writes.Count -ne $writesBefore -or !(Test-Path -LiteralPath (Join-Path $first 'old.dll')) -or
        !(Test-Path -LiteralPath (Join-Path $second 'old.dll'))) { throw 'Not all candidates were checked before mutation.' }
    $sim.Startup.Clear()
    $checks.Add('All portable candidates are validated before the first startup write or deletion.')

    $sharedFirst = New-Package 'shared profile first'
    $sharedSecond = New-Package 'shared profile second'
    $sim.Processes = @((Fake-Process $sharedFirst), (Fake-Process $sharedSecond))
    Invoke-Migration Prepare
    $sim.Processes = @()
    Invoke-Migration Complete
    if ($sim.Launches.Count -ne 1) { throw 'A shared profile was resumed more than once.' }
    $sim.Launches.Clear()
    $checks.Add('Multiple old copies sharing one profile produce only one installed launch.')

    $crossFirst = New-Package 'cross package data first'
    $crossSecond = New-Package 'cross package data second' @('RepoTracker.Desktop.exe','old.dll','repository/keep.txt')
    $crossProfile = Join-Path $root 'cross package profile'
    New-Item -ItemType Directory -Path $crossProfile | Out-Null
    @{ repositories = @(@{ worktreeRoot = Join-Path $crossSecond 'repository' }) } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $crossProfile 'state.json')
    $sim.Startup[$runName] = Old-Command $crossFirst $crossProfile
    $sim.Startup[($runName + '.second')] = Old-Command $crossSecond
    Invoke-Migration Prepare
    Invoke-Migration Complete
    if (!(Test-Path -LiteralPath (Join-Path $crossSecond 'repository/keep.txt'))) { throw 'Cross-package repository protection failed.' }
    $sim.Startup.Clear()
    $checks.Add('Tracked repositories are protected across all candidates, including references from another candidate profile.')

    $runtimeFailure = New-Package 'new runtime corruption'
    $runtime = Join-Path $target 'runtime.dll'
    'valid runtime' | Set-Content -LiteralPath $runtime
    $runtimeHash = (Get-FileHash -LiteralPath $runtime).Hash
    Add-Content -LiteralPath (Join-Path $target 'installed-files.sha256') -Value "$runtimeHash *runtime.dll"
    Invoke-Migration Prepare $runtimeFailure
    'corrupt runtime' | Set-Content -LiteralPath $runtime
    Invoke-Migration Complete -Fail -Reason 'installation verification'
    Remove-Item -LiteralPath $runtime
    Invoke-Migration Complete -Fail -Reason 'installation verification'
    if (!(Test-Path -LiteralPath (Join-Path $runtimeFailure 'old.dll'))) { throw 'Bad/missing runtime removed old files.' }
    "$newHash *RepoTracker.Desktop.exe" | Set-Content -LiteralPath (Join-Path $target 'installed-files.sha256')
    $checks.Add('A corrupted or missing new runtime DLL prevents old-package deletion even when the new EXE hash matches.')

    $invalidInventory = New-Package 'bad new inventory'
    Invoke-Migration Prepare $invalidInventory
    foreach ($entry in @("$newHash *../outside.txt", "$newHash *RepoTracker.Desktop.exe", 'malformed')) {
        @("$newHash *RepoTracker.Desktop.exe", $entry) | Set-Content -LiteralPath (Join-Path $target 'installed-files.sha256')
        Invoke-Migration Complete -Fail
    }
    "$newHash *RepoTracker.Desktop.exe" | Set-Content -LiteralPath (Join-Path $target 'installed-files.sha256')
    if (!(Test-Path -LiteralPath (Join-Path $invalidInventory 'old.dll'))) { throw 'Invalid inventory removed old files.' }
    $checks.Add('Traversal, duplicates and malformed installed inventories abort cleanup.')

    $badProfile = New-Package 'unreadable profile'
    $unreadable = Join-Path $root 'bad profile'
    New-Item -ItemType Directory -Path $unreadable | Out-Null
    '{invalid json' | Set-Content -LiteralPath (Join-Path $unreadable 'state.json')
    $sim.Startup[$runName] = Old-Command $badProfile $unreadable
    Invoke-Migration Prepare
    $writesBefore = $sim.Writes.Count
    Invoke-Migration Complete -Fail
    if ($sim.Writes.Count -ne $writesBefore -or !(Test-Path -LiteralPath (Join-Path $badProfile 'old.dll'))) { throw 'Unreadable profile did not prevent mutations.' }
    $sim.Startup.Clear()
    $checks.Add('Unreadable profile data aborts cleanup before changing startup or deleting files.')

    $preserve = New-Package 'user changes' @('RepoTracker.Desktop.exe','old.dll','modified.txt','logs/keep.txt','state.json')
    'changed payload' | Set-Content -LiteralPath (Join-Path $preserve 'modified.txt')
    'unlisted user data' | Set-Content -LiteralPath (Join-Path $preserve 'personal.txt')
    Invoke-Migration Prepare $preserve
    Invoke-Migration Complete
    foreach ($name in @('modified.txt','logs/keep.txt','state.json','personal.txt')) {
        if (!(Test-Path -LiteralPath (Join-Path $preserve $name))) { throw "User file was deleted: $name" }
    }
    if (Test-Path -LiteralPath (Join-Path $preserve 'old.dll')) { throw 'Verified payload was retained unexpectedly.' }
    $checks.Add('Modified payload, logs, configuration and unlisted personal files survive selective cleanup.')

    $aliases = New-Package 'invalid Windows paths'
    $manifestPath = Join-Path $aliases 'package-manifest.json'
    $originalManifest = Get-Content -LiteralPath $manifestPath -Raw
    foreach ($badPath in @('old.dll:stream','old.dll.','old.dll ','dir//file','CON.txt','*.dll','old.dll/../escape')) {
        $manifest = $originalManifest | ConvertFrom-Json
        $manifest.Files += [pscustomobject]@{ Path = $badPath; Bytes = 0; Sha256 = $newHash }
        $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath
        Invoke-Migration Prepare $aliases -Fail -Reason 'Invalid manifest path'
    }
    $checks.Add('Windows device names, streams, wildcard paths and trailing-dot/space aliases are rejected.')

    $alreadyInstalled = New-Package 'registered installation'
    '[Installation]' | Set-Content -LiteralPath (Join-Path $alreadyInstalled 'installed.ini')
    $sim.Startup[$runName] = Old-Command $alreadyInstalled
    $sim.Startup['OtherProduct.Keep'] = 'unrelated startup'
    $sim.Startup[($prefix + 'Malformed')] = '"\\network\app.exe"'
    Invoke-Migration Prepare
    Invoke-Migration Complete
    if ($sim.Startup[$runName] -ne (Old-Command $alreadyInstalled) -or $sim.Startup['OtherProduct.Keep'] -ne 'unrelated startup' -or
        !(Test-Path -LiteralPath (Join-Path $alreadyInstalled 'old.dll'))) { throw 'Unrecognized or installed application was migrated.' }
    $sim.Startup.Clear()
    Invoke-Migration Prepare $alreadyInstalled -Fail -Reason 'registered installations'
    $checks.Add('Existing installations and unrelated/malformed startup entries are skipped; explicit installed-folder selection is rejected.')

    $wrongPlan = New-Package 'mismatched plan'
    Invoke-Migration Prepare $wrongPlan
    $planPath = Join-Path $root 'plan.json'
    $planText = Get-Content -LiteralPath $planPath -Raw
    foreach ($field in @('UserSid','SessionId','Target','ReleaseVersion')) {
        $plan = $planText | ConvertFrom-Json
        $plan.$field = if ($field -eq 'SessionId') { 99 } else { 'not-this-installation' }
        $plan | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $planPath
        Invoke-Migration CheckStopped -Fail -Reason 'does not belong'
        Invoke-Migration Complete -Fail -Reason 'does not belong'
    }
    $checks.Add('Plans from a different user, session, target or release are rejected at both checkpoints.')

    $locked = New-Package 'locked old payload'
    Invoke-Migration Prepare $locked
    $handle = [IO.File]::Open((Join-Path $locked 'old.dll'), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        Invoke-Migration Complete -Fail
        if (!(Test-Path -LiteralPath (Join-Path $locked 'RepoTracker.Desktop.exe')) -or
            !(Test-Path -LiteralPath (Join-Path $locked 'package-manifest.json'))) { throw 'Cleanup failure removed its retry metadata or executable.' }
    } finally { $handle.Dispose() }
    Invoke-Migration Complete
    if (Test-Path -LiteralPath $locked) { throw 'Cleanup could not retry after an ordinary file lock was released.' }
    $checks.Add('Locked old payload fails without retry loops, retains EXE/manifest, and can be cleaned after the lock is released.')

    # Static boundary check complements the tripwires: production registry/process logic belongs only in the wrapper.
    $coreText = Get-Content -LiteralPath $core -Raw
    if ($coreText -match 'HKCU:|RegistryKey|Get-CimInstance|Invoke-CimMethod|Start-Process|Stop-Process|Diagnostics\.Process|Add-Type') {
        throw 'Core contains direct OS process/registry access.'
    }
    $checks.Add('Core contains no registry access, native process discovery, launches or termination; all platform effects use simulated adapters.')
    $checks | Write-Output
    @{ Passed = $true; Checks = $checks.ToArray(); PowerShell = $PSVersionTable.PSVersion.ToString();
        Platform = 'In-memory processes/startup/launch; no native installation'; CoreHash = (Get-FileHash $core).Hash } | ConvertTo-Json -Depth 4 |
        Set-Content -LiteralPath (Join-Path $root 'tests-report.json')
} catch {
    @{ Passed = $false; Checks = $checks.ToArray(); Error = $_.ToString() } | ConvertTo-Json -Depth 4 |
        Set-Content -LiteralPath (Join-Path $root 'tests-report.json')
    throw
}
# Small fixtures remain under .artifacts for deletion-boundary review.
Write-Output "PASS: portable migration helper. Evidence: $root"
