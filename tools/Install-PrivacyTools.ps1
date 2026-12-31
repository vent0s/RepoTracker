#Requires -Version 7.0
[CmdletBinding()]
param([switch]$EnableHooks)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath (Split-Path $PSScriptRoot)
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'This installer supports Windows x64. Install Gitleaks 8.30.1 on PATH for other platforms.'
}
$null = Get-Command node, git
$dir = New-Item -ItemType Directory -Force -Path '.local/privacy-tools'
$zip = Join-Path $dir.FullName 'gitleaks.zip'
$exe = Join-Path $dir.FullName 'gitleaks.exe'
$hash = 'd29144deff3a68aa93ced33dddf84b7fdc26070add4aa0f4513094c8332afc4e'
if (!(Test-Path -LiteralPath $zip) -or (Get-FileHash -LiteralPath $zip).Hash -ne $hash) {
    Invoke-WebRequest -Uri 'https://github.com/gitleaks/gitleaks/releases/download/v8.30.1/gitleaks_8.30.1_windows_x64.zip' -OutFile $zip -MaximumRetryCount 3
}
if ((Get-FileHash -LiteralPath $zip).Hash -ne $hash) { throw 'Gitleaks archive checksum mismatch.' }
Expand-Archive -LiteralPath $zip -DestinationPath $dir.FullName -Force
if ((Get-FileHash -LiteralPath $exe).Hash -ne '17157e2ee8b76fc8b1d8bee607a250e34b8a8023c8bc81822d4b5ee4d78fcb7c') {
    throw 'Gitleaks executable checksum mismatch.'
}
if ($EnableHooks) {
    $hooks = git config --get core.hooksPath
    if (($hooks -and $hooks -ne '.githooks') -or
        (!$hooks -and (Get-ChildItem -LiteralPath (git rev-parse --git-path hooks) -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notlike '*.sample' }))) {
        throw 'Existing Git hooks found. Integrate the privacy hooks manually.'
    }
    git config --local core.hooksPath .githooks
    if ($LASTEXITCODE) { throw 'Cannot enable repository hooks.' }
}
