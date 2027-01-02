#Requires -Version 7.6
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Previous,
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Feed,
    [switch]$UiOnly
)
# Exercise the real signed helper in a reserved portable copy. No installer or current-user Run writes.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$old = (Resolve-Path -LiteralPath $Previous).Path
$new = (Resolve-Path -LiteralPath $Package).Path
if ($UiOnly) { $old = $new }
$source = (Resolve-Path -LiteralPath $Feed).Path
$runtime = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts/update-runtime'))
$root = Join-Path $runtime 'app'
$exe = Join-Path $root 'RepoTracker.Desktop.exe'
$evidence = Join-Path $PSScriptRoot ('artifacts/updates-' + [guid]::NewGuid().ToString('N'))
$profile = Join-Path $evidence 'profile 中文'
$state = Join-Path $profile 'state.json'
$null = [Reflection.Assembly]::LoadFrom((Join-Path $new 'RepoTracker.Infrastructure.dll'))
$manifest = Get-Content -LiteralPath (Join-Path $old 'package-manifest.json') -Raw | ConvertFrom-Json
$next = Get-Content -LiteralPath (Join-Path $new 'package-manifest.json') -Raw | ConvertFrom-Json
if (Test-Path -LiteralPath $runtime) { throw 'Reserved update runtime is occupied.' }
New-Item -ItemType Directory -Path $runtime -ErrorAction Stop | Out-Null
New-Item -ItemType Directory -Path $root,$profile -ErrorAction Stop | Out-Null
Write-Output "Evidence: $evidence"
$null = Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class UpdateTestWindow {
    private delegate bool Callback(IntPtr h, IntPtr ignored);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback handler, IntPtr arg);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int id);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, System.Text.StringBuilder title, int capacity);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    public static bool Close(int expected) {
        bool posted=false;
        EnumWindows((h, _) => {
            int pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid != expected) return true;
            var title = new System.Text.StringBuilder(128);
            GetWindowText(h, title, 128);
            if (title.ToString() == "RepoTracker") posted=PostMessage(h,0x10,IntPtr.Zero,IntPtr.Zero);
            return !posted;
        }, IntPtr.Zero);
        return posted;
    }
}
'@
function Get-FixtureProcess {
    Get-Process -Name RepoTracker.Desktop -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
}
function Stop-Fixture {
    foreach ($item in @(Get-FixtureProcess)) {
        if ($item.Path -ne $exe -or ![UpdateTestWindow]::Close($item.Id) -or !$item.WaitForExit(20000)) { throw 'Test window did not close.' }
    }
}
function Test-ReleaseFiles($expected) {
    foreach ($entry in $expected.Files) {
        if ((Get-FileHash -LiteralPath (Join-Path $root $entry.Path)).Hash -ne $entry.Sha256) { throw "Unexpected file $($entry.Path)" }
    }
    if ((Get-Content -LiteralPath (Join-Path $root 'package-manifest.json') -Raw | ConvertFrom-Json).Version -ne $expected.Version) { throw 'Manifest version mismatch.' }
}
function Invoke-FixtureUpdate([bool]$failHealth) {
    $schema = if ($failHealth) { 999 } else { 4 }
    [IO.File]::WriteAllText($state, (@{schemaVersion=$schema;repositories=@();preferences=@{language='zh-Hans';keepExpanded=$true}} | ConvertTo-Json -Depth 4))
    $before = (Get-FileHash -LiteralPath $state).Hash
    $client = [RepoTracker.Infrastructure.Updates.UpdateClient]::new($root,$source)
    $plan = $client.CheckAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if (!$plan.Available -or $plan.NewVersion -ne $next.Version -or $plan.CurrentVersion -ne $manifest.Version) { throw 'Update plan mismatch.' }
    $stage = $plan.PrepareAsync($null,[Threading.CancellationToken]::None).GetAwaiter().GetResult()
    try {
        $helper = $stage.StartAsync($profile,$true,$false).GetAwaiter().GetResult()
        try {
            if (!$helper.WaitForExit(110000)) { throw 'Update helper did not finish.' }
            $expectedExit = if ($failHealth) { 3 } else { 0 }
            if ($helper.ExitCode -ne $expectedExit) { throw "Helper exit $($helper.ExitCode), expected $expectedExit" }
        } finally { $helper.Dispose() }
    } finally { $stage.Dispose() }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 150
        $apps = @(Get-FixtureProcess)
        if ($apps.Count -eq 1) {
            $log = @(Get-ChildItem -LiteralPath (Join-Path $profile 'logs') -Filter "*-$($apps[0].Id).log")
            if ($log.Count -eq 1 -and (Get-Content -LiteralPath $log[0].FullName -Raw) -match 'application.started') { break }
        }
        if ($clock.Elapsed.TotalSeconds -gt 30) { throw 'No healthy application after update or recovery.' }
    } while ($true)
    if ((Get-FileHash -LiteralPath $state).Hash -ne $before) { throw 'Updated profile modified.' }
    if ($failHealth) { Test-ReleaseFiles $manifest } else { Test-ReleaseFiles $next }
    Stop-Fixture
    Write-Output "PASS: startup rejection = $failHealth, $($plan.Count) changed files / $($plan.DownloadBytes) bytes, process and file hashes verified."
}
try {
    foreach ($entry in $manifest.Files) {
        $from = [IO.Path]::GetFullPath((Join-Path $old $entry.Path))
        $to = [IO.Path]::GetFullPath((Join-Path $root $entry.Path))
        if (!$from.StartsWith($old + '\',[StringComparison]::OrdinalIgnoreCase) -or !$to.StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe path.' }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to)) | Out-Null
        [IO.File]::Copy($from,$to)
    }
    [IO.File]::Copy((Join-Path $old 'package-manifest.json'),(Join-Path $root 'package-manifest.json'))
    Test-ReleaseFiles $manifest
    if (!$UiOnly) {
        Invoke-FixtureUpdate $true
        Invoke-FixtureUpdate $false
    }
    $client = [RepoTracker.Infrastructure.Updates.UpdateClient]::new($root,$source)
    if ($client.CheckAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult().Available) { throw 'The same version was offered again.' }
    Write-Output 'PASS: same-version check.'

    # A pre-updater release has no update tab. Keep the new UI and simulate an older
    # manifest with one changed document, without signing or publishing a mock release.
    $local = Get-Content -LiteralPath (Join-Path $root 'package-manifest.json') -Raw | ConvertFrom-Json -DateKind String
    $local.Version = '0.0.1'
    $readme = Join-Path $root 'README.md'
    [IO.File]::WriteAllText($readme,'One-file delta fixture')
    $entry = $local.Files | Where-Object Path -eq 'README.md'
    $entry.Bytes = (Get-Item -LiteralPath $readme).Length
    $entry.Sha256 = (Get-FileHash -LiteralPath $readme).Hash
    $local | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'package-manifest.json') -Encoding utf8
    [IO.File]::WriteAllText($state, (@{schemaVersion=4;repositories=@();preferences=@{language='zh-Hans';keepExpanded=$true}} | ConvertTo-Json -Depth 4))
    $hostPath = Join-Path $PSScriptRoot 'RepoTracker.Desktop.TestHost/bin/Release/net10.0-windows/RepoTracker.Desktop.TestHost.exe'
    $start = [Diagnostics.ProcessStartInfo]::new($hostPath)
    $start.UseShellExecute = $false
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.CreateNoWindow = $true
    foreach ($argument in @('--update-ui-probe', $exe, $profile, $source)) { $start.ArgumentList.Add($argument) }
    $probe = [Diagnostics.Process]::Start($start)
    try {
        if (!$probe.WaitForExit(280000)) { $probe.Kill($true); throw 'Update UI test timed out.' }
        if ($probe.ExitCode -ne 0) { throw (Get-Content -LiteralPath (Join-Path $evidence 'update-error.txt') -Raw) }
    } finally { $probe.Dispose() }
    Test-ReleaseFiles $next
    Get-Content -LiteralPath (Join-Path $evidence 'update-phase.txt')
} finally {
    Stop-Fixture
    $resolved = (Resolve-Path -LiteralPath $runtime).Path
    if ($resolved -ne [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts/update-runtime'))) { throw 'Unexpected test runtime.' }
    $items = @(Get-Item -LiteralPath $resolved -Force) + @(Get-ChildItem -LiteralPath $resolved -Recurse -Force)
    if (@($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0) { throw 'Test runtime contains links.' }
    Remove-Item -LiteralPath $resolved -Force -Recurse
}
