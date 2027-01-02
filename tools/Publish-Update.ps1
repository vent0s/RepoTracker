#Requires -Version 7.4
[CmdletBinding(DefaultParameterSetName='Publish')]
param(
    [Parameter(ParameterSetName='Initialize', Mandatory)][switch]$InitializeKey,
    [Parameter(ParameterSetName='Publish', Mandatory)][string]$PackageDirectory,
    [Parameter(ParameterSetName='Publish')][string]$FeedDirectory,
    [Parameter(ParameterSetName='Publish')][switch]$Bundle,
    [string]$KeyFile = (Join-Path $env:LOCALAPPDATA 'RepoTracker.Publisher/signing-key.dpapi')
)

# Local release tooling only. Neither the signing key nor this script ships with the app.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows) { throw 'The release key uses Windows DPAPI.' }
$scope = [Security.Cryptography.DataProtectionScope]::CurrentUser
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    if ($InitializeKey) {
        $keyPath = [IO.Path]::GetFullPath($KeyFile)
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($keyPath)) | Out-Null
        $secret = $key.ExportPkcs8PrivateKey()
        try { $sealed = [Security.Cryptography.ProtectedData]::Protect($secret, $null, $scope) }
        finally { [Array]::Clear($secret,0,$secret.Length) }
        $file = [IO.File]::Open($keyPath, 'CreateNew', 'Write', 'None')
        try { $file.Write($sealed,0,$sealed.Length); $file.Flush($true) } finally { $file.Dispose() }
        Write-Output "Public SPKI: $([Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()))"
        return
    }
    $secret = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($KeyFile), $null, $scope)
    try {
        $consumed = 0
        $key.ImportPkcs8PrivateKey($secret,[ref]$consumed)
        if ($consumed -ne $secret.Length) { throw 'Unexpected key format.' }
    } finally { [Array]::Clear($secret,0,$secret.Length) }
    $pin = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/RepoTracker.Infrastructure/Updates/release.pub') -Raw).Trim()
    if ($pin -cne [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())) { throw 'Signing key does not match the pinned publisher.' }
    $root = (Resolve-Path -LiteralPath $PackageDirectory).Path
    if (!$FeedDirectory) { $FeedDirectory = Join-Path (Split-Path $root -Parent) 'updates' }
    $dest = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($FeedDirectory))
    if ($dest -eq $root -or $dest.StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Keep the update feed outside the package.' }
    $bytes = [IO.File]::ReadAllBytes((Join-Path $root 'package-manifest.json'))
    $package = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    if ($package.FormatVersion -ne 1 -or $package.Product -cne 'RepoTracker' -or $package.RuntimeIdentifier -cne 'win-x64' -or
        $package.Version -notmatch '^\d+\.\d+\.\d+$' -or $package.Files.Count -lt 1) { throw 'Invalid release package.' }
    $contents = @(Get-ChildItem -LiteralPath $root -Recurse -Force)
    if (@($contents | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -or
        @($contents | Where-Object { !$_.PSIsContainer }).Count -ne $package.Files.Count + 1) { throw 'Unexpected files or links in package.' }
    $seen = @{}
    $lengths = [Collections.Generic.List[long]]::new()
    [IO.Directory]::CreateDirectory($dest) | Out-Null
    $index = Join-Path $dest 'RepoTracker-win-x64.update.json'
    $temp = Join-Path $dest ([guid]::NewGuid().ToString('N')+'.tmp')
    $packed = $null
    try {
        if ($Bundle) { $packed = [IO.File]::Open($temp,'CreateNew','Write','None') }
        foreach ($entry in $package.Files) {
            $path = [IO.Path]::GetFullPath((Join-Path $root $entry.Path))
            if (!$path.StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase) -or $seen.ContainsKey($path) -or
                $entry.Sha256 -cnotmatch '^[A-F0-9]{64}$' -or $entry.Bytes -gt 134217728) { throw 'Invalid package entry.' }
            $seen[$path] = $true
            $data = [IO.File]::ReadAllBytes($path)
            if ($data.Length -ne $entry.Bytes -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($data)) -cne $entry.Sha256) {
                throw "Package verification failed: $($entry.Path)"
            }
            $blob = Join-Path $dest ($entry.Sha256 + '.br')
            $file = if ($Bundle) { $packed } else { [IO.File]::Open($temp,'CreateNew','Write','None') }
            try {
                $start = $file.Position
                $writer = [IO.Compression.BrotliStream]::new($file,[IO.Compression.CompressionLevel]::Optimal,$true)
                try { $writer.Write($data,0,$data.Length) } finally { $writer.Dispose() }
                $lengths.Add($file.Position - $start)
            } finally { if (!$Bundle) { $file.Dispose() } }
            if (!$Bundle) { [IO.File]::Move($temp,$blob,$true) }
        }
        if ($Bundle) {
            $packed.Dispose()
            [IO.File]::Move($temp,(Join-Path $dest 'RepoTracker-win-x64.update.bin'),$true)
        }
        # Sign the original manifest bytes and each transfer length. Publish the index last.
        $payload = [Text.Encoding]::UTF8.GetBytes((@{ Format=1; Package=[Convert]::ToBase64String($bytes); DownloadBytes=$lengths.ToArray(); Bundled=$Bundle.IsPresent } | ConvertTo-Json -Depth 4 -Compress))
        $signature = $key.SignData($payload,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
        $envelope = @{ Payload=[Convert]::ToBase64String($payload); Signature=[Convert]::ToBase64String($signature) } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText($temp,$envelope,[Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temp,$index,$true)
        Write-Output "Signed update index for $($package.Version) with $($lengths.Count) files: $index"
    } finally {
        if ($packed) { $packed.Dispose() }
        if (Test-Path -LiteralPath $temp -PathType Leaf) { Remove-Item -LiteralPath $temp -Force }
    }
} finally { $key.Dispose() }
