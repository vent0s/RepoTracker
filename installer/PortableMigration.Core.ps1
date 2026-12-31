#Requires -Version 5.1
# Filesystem migration logic. OS discovery, startup writes and launch are injected by the entry point.
# Tests supply in-memory adapters; this file never reads the registry or starts/stops a process.
function Invoke-PortableMigration {
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare','CheckStopped','Complete')][string]$Phase,
    [Parameter(Mandatory)][string]$TargetDirectory,
    [Parameter(Mandatory)][string]$PlanPath,
    [Parameter(Mandatory)][string]$ReportPath,
    [Parameter(Mandatory)][string]$ResourcePath,
    [string]$ProductName = 'RepoTracker',
    [string]$StartupPrefix = 'RepoTracker.',
    [string]$ReleaseVersion = '0.5.2',
    [string]$LegacyDirectory = '',
    [Parameter(Mandatory)][hashtable]$Platform,
    [Parameter(Mandatory)][string]$CurrentSid,
    [Parameter(Mandatory)][int]$SessionId,
    [Parameter(Mandatory)][string]$DefaultProfile
)
$ErrorActionPreference = 'Stop'
$messages = New-Object 'Collections.Generic.List[string]'

function Full-Path([string]$Path) {
    if ($Path -notmatch '^[a-zA-Z]:\\' -or $Path -match '["\x00-\x1f]') { throw "Not a local absolute path: $Path" }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.Length -gt 3) { $full = $full.TrimEnd('\') }
    return $full
}
function Is-Inside([string]$Path, [string]$Root) {
    return $Path.Equals($Root, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}
function Assert-NoLinks([string]$Path) {
    $part = $Path
    while ($part) {
        if (Test-Path -LiteralPath $part) {
            if ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Directory links are not eligible for migration: $part"
            }
        }
        $parent = [IO.Path]::GetDirectoryName($part)
        if ($parent -eq $part) { break }
        $part = $parent
    }
}
function Read-Json([string]$Path) {
    Assert-NoLinks $Path
    if ((Get-Item -LiteralPath $Path).Length -gt 4MB) { throw "Metadata is too large: $Path" }
    return Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
}
function Resolve-PayloadPath([string]$Root, [string]$Relative) {
    if (!$Relative -or [IO.Path]::IsPathRooted($Relative) -or $Relative -match '[:"<>|?*\x00-\x1f]' -or
        @($Relative -split '[/\\]' | Where-Object { $_ -in @('', '.', '..') -or $_ -match '[. ]$' -or
            $_ -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)' }).Count -gt 0) {
        throw "Invalid manifest path: $Relative"
    }
    $path = [IO.Path]::GetFullPath((Join-Path $Root $Relative))
    if (!(Is-Inside $path $Root)) { throw 'Escaping manifest entry.' }
    Assert-NoLinks $path
    return $path
}
function Get-Package([string]$Directory) {
    $root = Full-Path $Directory
    if ($root.Length -le 3 -or (Is-Inside $target $root) -or (Is-Inside $root $target)) {
        throw "Old and new application directories must be separate: $root"
    }
    Assert-NoLinks $root
    if ((Test-Path -LiteralPath (Join-Path $root '.git')) -or
        (Test-Path -LiteralPath (Join-Path $root 'installed.ini'))) {
        throw "Source checkouts and registered installations are not portable packages: $root"
    }
    $manifestPath = Join-Path $root 'package-manifest.json'
    $manifest = Read-Json $manifestPath
    if ($manifest.Product -ne $ProductName -or $manifest.FormatVersion -ne 1 -or
        $manifest.RuntimeIdentifier -ne 'win-x64' -or $manifest.Deployment -ne 'self-contained portable folder') {
        throw "Not a recognized $ProductName portable package: $root"
    }
    if ($manifest.Version -notmatch '^\d+\.\d+\.\d+(?:-[a-zA-Z0-9.-]+)?$' -or
        [version]($manifest.Version -split '-')[0] -gt [version]$ReleaseVersion) {
        throw "A newer or unknown portable version will not be replaced: $root"
    }
    $paths = @{}
    foreach ($entry in $manifest.Files) {
        $relative = [string]$entry.Path
        if ($entry.Sha256 -notmatch '^[a-fA-F0-9]{64}$' -or
            [string]$entry.Bytes -notmatch '^\d+$') {
            throw "Invalid portable manifest entry: $relative"
        }
        $path = Resolve-PayloadPath $root $relative
        if ($paths.ContainsKey($path)) { throw 'Duplicate manifest entry.' }
        $paths[$path] = $entry
    }
    $exe = Join-Path $root 'RepoTracker.Desktop.exe'
    if (!$paths.ContainsKey($exe) -or !(Test-Path -LiteralPath $exe -PathType Leaf) -or
        (Get-Item -LiteralPath $exe).Length -ne $paths[$exe].Bytes -or
        (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $paths[$exe].Sha256) {
        throw "Portable executable does not match its manifest: $exe"
    }
    return [pscustomobject]@{ Root = $root; Executable = $exe; Manifest = $manifest;
        ManifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash }
}
function Get-OwnedProcesses {
    foreach ($process in (& $Platform.GetProcesses)) {
        if ($process.SessionId -ne $sessionId -or !$process.ExecutablePath) { continue }
        if ($process.OwnerSid -eq $currentSid) { $process }
    }
}
function Parse-Command([string]$Command) {
    # These are the exact command forms emitted by StartupRegistration and Setup.
    if ($Command -notmatch '^\s*(?:"(?<exe>[^"\r\n]+\.exe)"|(?<exe>[^\s"]+\.exe))\s*(?<args>.*)$') { return $null }
    $exe = Full-Path $Matches.exe
    $arguments = $Matches.args.Trim()
    $profile = $DefaultProfile
    if ($arguments -match '^--profile "(?<profile>[^"\r\n]+)"(?:\s+--minimized)?$') {
        $profile = Full-Path $Matches.profile
    } elseif ($arguments -notin @('', '--minimized')) { return $null }
    return [pscustomobject]@{ Executable = $exe; Profile = $profile }
}
function Assert-Stopped($Candidates) {
    if (!@($Candidates).Count) { return }
    $running = @(& $Platform.GetProcesses)
    foreach ($candidate in $Candidates) {
        if (@($running | Where-Object { $_.ExecutablePath -eq $candidate.Executable }).Count) {
            throw "Close the old application, finish any open editor, then retry: $($candidate.Executable)"
        }
    }
}
function Assert-OnlyCurrentSession($Candidates) {
    if (!@($Candidates).Count) { return }
    foreach ($process in (& $Platform.GetProcesses)) {
        if (!@($Candidates | Where-Object { $_.Executable -eq $process.ExecutablePath }).Count) { continue }
        if ($process.SessionId -ne $sessionId -or $process.OwnerSid -ne $currentSid) {
            throw 'The old portable copy is used by another session; close it there before migration.'
        }
        try { $parsed = Parse-Command $process.CommandLine } catch { $parsed = $null }
        if (!$parsed -or $parsed.Executable -ne $process.ExecutablePath) {
            throw 'Cannot determine the profile of a running old copy; exit it before migration.'
        }
    }
}
function Write-Report {
    [IO.File]::WriteAllLines($ReportPath, $messages.ToArray(), [Text.Encoding]::UTF8)
}
function Assert-NewInstallation {
    $inventory = Join-Path $target 'installed-files.sha256'
    Assert-NoLinks $inventory
    if ((Get-Item -LiteralPath $inventory).Length -gt 4MB) { throw 'Installed file inventory is too large.' }
    $seen = @{}
    foreach ($line in (Get-Content -LiteralPath $inventory -Encoding UTF8)) {
        if ($line -notmatch '^([a-fA-F0-9]{64}) \*(.+)$') { throw 'Invalid installed file inventory.' }
        $hash = $Matches[1]; $relative = $Matches[2]
        $path = Resolve-PayloadPath $target $relative
        if ($seen.ContainsKey($path)) { throw 'Duplicate installed file inventory entry.' }
        $seen[$path] = $true
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hash) {
            throw "New application did not pass installation verification; old files were preserved: $relative"
        }
    }
    if (!$seen.ContainsKey((Join-Path $target 'RepoTracker.Desktop.exe'))) {
        throw 'Installed file inventory does not include the application.'
    }
}
function New-StartupCommand([string]$Executable, [string]$Profile) {
    $normalized = Full-Path $Profile
    if ($normalized.EndsWith('\')) { $normalized += '\' }
    return '"' + $Executable + '" --profile "' + $normalized + '" --minimized'
}

try {
    foreach ($operation in @('GetProcesses','GetStartup','SetStartup','StartApplication')) {
        if ($Platform[$operation] -isnot [scriptblock]) { throw "Missing platform operation: $operation" }
    }
    $DefaultProfile = Full-Path $DefaultProfile
    $target = Full-Path $TargetDirectory
    Assert-NoLinks $target
    if ($target.Length -le 3) { throw 'An installation directory below a drive root is required.' }
    if ($Phase -eq 'Prepare') {
        $candidates = @{}
        $running = @(Get-OwnedProcesses)
        $sources = New-Object 'Collections.Generic.List[object]'
        $startupValues = & $Platform.GetStartup
        foreach ($name in $startupValues.Keys) {
            if (!$name.StartsWith($StartupPrefix, [StringComparison]::Ordinal)) { continue }
            $command = $startupValues[$name]
            if ($command -isnot [string]) { continue }
            try { $parsed = Parse-Command $command } catch { $parsed = $null }
            if ($parsed) { $sources.Add([pscustomobject]@{ Executable = $parsed.Executable; Profile = $parsed.Profile;
                StartupName = $name; StartupCommand = $command; Running = $false; Explicit = $false }) }
        }
        foreach ($process in $running) {
            try { $parsed = Parse-Command $process.CommandLine } catch { $parsed = $null }
            if ($parsed -and $parsed.Executable -eq $process.ExecutablePath) {
                $sources.Add([pscustomobject]@{ Executable = $parsed.Executable; Profile = $parsed.Profile;
                    StartupName = ''; StartupCommand = ''; Running = $true; Explicit = $false })
            }
        }
        if ($LegacyDirectory) {
            $sources.Add([pscustomobject]@{ Executable = Join-Path (Full-Path $LegacyDirectory) 'RepoTracker.Desktop.exe';
                Profile = $DefaultProfile; StartupName = ''; StartupCommand = ''; Running = $false; Explicit = $true })
        }
        foreach ($source in $sources) {
            if ([IO.Path]::GetFileName($source.Executable) -ne 'RepoTracker.Desktop.exe') { continue }
            $root = Split-Path -Parent $source.Executable
            if ($root -eq $target) {
                if ($source.Explicit) { throw 'The selected portable folder must differ from the installation directory.' }
                continue
            }
            try { $package = Get-Package $root }
            catch {
                if ($source.Explicit) { throw }
                $messages.Add("Skipped unrecognized directory: $root ($($_.Exception.Message))")
                continue
            }
            if (!$candidates.ContainsKey($root)) {
                $candidates[$root] = [pscustomobject]@{ Root = $root; Executable = $package.Executable;
                    ManifestHash = $package.ManifestHash; Profiles = @(); ResumeProfiles = @(); Startup = @() }
            }
            $candidate = $candidates[$root]
            $candidate.Profiles = @(@($candidate.Profiles) + $source.Profile | Select-Object -Unique)
            if ($source.Running) { $candidate.ResumeProfiles = @(@($candidate.ResumeProfiles) + $source.Profile | Select-Object -Unique) }
            if ($source.StartupName) { $candidate.Startup += [pscustomobject]@{ Name = $source.StartupName;
                Before = $source.StartupCommand; Profile = $source.Profile } }
        }
        $plan = [pscustomobject]@{ FormatVersion = 1; Target = $target; UserSid = $currentSid; SessionId = $sessionId;
            ProductName = $ProductName; StartupPrefix = $StartupPrefix; ReleaseVersion = $ReleaseVersion; Candidates = @($candidates.Values) }
        Assert-OnlyCurrentSession $plan.Candidates
        $plan | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $PlanPath -Encoding UTF8
        [IO.File]::WriteAllLines($ResourcePath, [string[]]@($plan.Candidates | ForEach-Object Executable), [Text.Encoding]::UTF8)
        foreach ($candidate in $plan.Candidates) { $messages.Add("Migrate portable package: $($candidate.Root)") }
    } else {
        $plan = Read-Json $PlanPath
        if ($plan.FormatVersion -ne 1 -or $plan.Target -ne $target -or $plan.UserSid -ne $currentSid -or
            $plan.SessionId -ne $sessionId -or $plan.ProductName -ne $ProductName -or $plan.StartupPrefix -ne $StartupPrefix -or
            $plan.ReleaseVersion -ne $ReleaseVersion) {
            throw 'Migration plan does not belong to this installation.'
        }
        foreach ($candidate in $plan.Candidates) {
            $root = Full-Path $candidate.Root
            if ($candidate.Executable -ne (Join-Path $root 'RepoTracker.Desktop.exe') -or
                $candidate.ManifestHash -notmatch '^[a-fA-F0-9]{64}$' -or
                (Is-Inside $root $target) -or (Is-Inside $target $root)) { throw 'Invalid migration candidate.' }
            foreach ($profile in @($candidate.Profiles) + @($candidate.ResumeProfiles)) { $null = Full-Path $profile }
        }
        Assert-Stopped $plan.Candidates
        if ($Phase -eq 'Complete' -and @($plan.Candidates).Count) {
            $newExe = Join-Path $target 'RepoTracker.Desktop.exe'
            # Setup writes the inventory after the payload. Verify every file, including runtime DLLs.
            Assert-NewInstallation
            $resume = @()
            $packages = @()
            $protected = @()
            $startupChanges = @()
            $startupNames = @{}
            $startupValues = & $Platform.GetStartup
            # Preflight ALL candidates before modifying any startup entry or deleting any payload.
            foreach ($candidate in $plan.Candidates) {
                $package = Get-Package $candidate.Root
                if ($package.ManifestHash -ne $candidate.ManifestHash) { throw 'Old package changed during installation; files were preserved.' }
                if ($candidate.Executable -ne $package.Executable) { throw 'Unexpected planned executable.' }
                $packages += $package
                foreach ($profile in $candidate.Profiles) {
                    $profile = Full-Path $profile
                    $protected += $profile
                    foreach ($name in @('state.json', 'state.json.bak')) {
                        $statePath = Join-Path $profile $name
                        if (Test-Path -LiteralPath $statePath) {
                            # If a profile cannot be read, do not guess which paths are user data.
                            $state = Read-Json $statePath
                            foreach ($repository in $state.repositories) {
                                foreach ($field in @('worktreeRoot','gitDir','commonDir')) {
                                    if ($repository.$field) {
                                        $repositoryPath = Full-Path $repository.$field
                                        $protected += $repositoryPath
                                    }
                                }
                            }
                        }
                    }
                }
                foreach ($startup in $candidate.Startup) {
                    if (!$startup.Name.StartsWith($StartupPrefix, [StringComparison]::Ordinal) -or $startupNames.ContainsKey($startup.Name)) {
                        throw 'Unexpected or duplicate startup identity.'
                    }
                    $startupNames[$startup.Name] = $true
                    if ($startupValues[$startup.Name] -ne $startup.Before) { throw 'Startup preference changed during installation; old files were preserved.' }
                    $command = New-StartupCommand $newExe $startup.Profile
                    if ($command.Length -gt 260) { throw 'New startup command is too long; old files were preserved.' }
                    $startupChanges += [pscustomobject]@{ Name = $startup.Name; Before = $startup.Before; After = $command }
                }
                foreach ($profile in $candidate.ResumeProfiles) { $resume += Full-Path $profile }
            }
            Assert-Stopped $plan.Candidates
            $applied = New-Object 'Collections.Generic.List[object]'
            try {
                foreach ($change in $startupChanges) {
                    if ((& $Platform.GetStartup)[$change.Name] -ne $change.Before) { throw 'Startup preference changed before write.' }
                    # Record before invoking: a provider can write successfully then report an error.
                    $applied.Add($change)
                    & $Platform.SetStartup $change.Name $change.After
                    if ((& $Platform.GetStartup)[$change.Name] -ne $change.After) { throw 'Startup migration could not be verified.' }
                }
                # A failed launch must not delete the old package. No force-stop is ever requested.
                foreach ($profile in ($resume | Select-Object -Unique)) {
                    & $Platform.StartApplication $newExe $profile
                    [IO.File]::WriteAllText($PlanPath + '.resumed', 'yes')
                    $messages.Add("Started installed application with original profile: $profile")
                }
                Assert-Stopped $plan.Candidates
            } catch {
                $failure = $_
                for ($index = $applied.Count - 1; $index -ge 0; $index--) {
                    $change = $applied[$index]
                    try {
                        $value = (& $Platform.GetStartup)[$change.Name]
                        if ($value -eq $change.After) {
                            & $Platform.SetStartup $change.Name $change.Before
                            if ((& $Platform.GetStartup)[$change.Name] -ne $change.Before) { throw 'Restored value could not be verified.' }
                        } elseif ($value -ne $change.Before) {
                            throw 'Entry was changed by another writer; preserving that value.'
                        }
                    } catch { $messages.Add("Startup rollback needs attention: $($change.Name): $($_.Exception.Message)") }
                }
                throw $failure
            }
            foreach ($package in $packages) {
                Assert-Stopped $plan.Candidates
                $preserved = 0
                # Leave the executable until last so a failed cleanup is easier to inspect/retry.
                foreach ($entry in ($package.Manifest.Files | Sort-Object { $_.Path -eq 'RepoTracker.Desktop.exe' })) {
                    $path = Resolve-PayloadPath $package.Root $entry.Path
                    if (!(Test-Path -LiteralPath $path)) { continue }
                    Assert-NoLinks $path
                    $protectedPath = @($protected | Where-Object { Is-Inside $path $_ }).Count -gt 0
                    $parts = $entry.Path -split '[/\\]'
                    $userData = @($parts | Where-Object { $_ -eq '.git' -or $_ -eq 'logs' -or $_ -like 'state.*' }).Count -gt 0
                    if ($protectedPath -or $userData -or (Get-Item -LiteralPath $path).PSIsContainer -or
                        (Get-Item -LiteralPath $path).Length -ne $entry.Bytes -or
                        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Sha256) {
                        $preserved++; continue
                    }
                    # Never recursively delete a portable directory: only individually verified package files.
                    Remove-Item -LiteralPath $path -Force
                }
                if ($preserved -eq 0) {
                    $manifestPath = Join-Path $package.Root 'package-manifest.json'
                    if ((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -eq $package.ManifestHash) {
                        Remove-Item -LiteralPath $manifestPath
                    }
                }
                # Only remove empty parents of known payload files; never traverse unlisted user directories.
                $directories = @($package.Manifest.Files | ForEach-Object { Split-Path -Parent (Join-Path $package.Root $_.Path) }) + $package.Root
                foreach ($directory in ($directories | Sort-Object @{Expression={$_.Length}}, @{Expression={$_}} -Descending -Unique)) {
                    if ((Is-Inside $directory $package.Root) -and (Test-Path -LiteralPath $directory) -and
                        @($protected | Where-Object { Is-Inside $directory $_ }).Count -eq 0 -and
                        !(Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 1)) {
                        Assert-NoLinks $directory
                        [IO.Directory]::Delete($directory, $false)
                    }
                }
                $messages.Add("Portable package files removed; preserved modified/data files: $preserved; directory: $($package.Root)")
            }
        }
    }
    Write-Report
    return [pscustomobject]@{ ExitCode = 0; Messages = $messages.ToArray() }
} catch {
    $messages.Add($_.Exception.Message)
    Write-Report
    return [pscustomobject]@{ ExitCode = 1; Messages = $messages.ToArray() }
}
}
