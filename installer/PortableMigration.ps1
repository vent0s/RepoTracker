#Requires -Version 5.1
# Production entry point embedded in Setup. Test adapters are deliberately not exposed on this CLI.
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
    [string]$LegacyDirectory = ''
)
$ErrorActionPreference = 'Stop'
try {
    # Setup can inherit PowerShell 7's module search path; use the Windows inbox modules.
    $env:PSModulePath = Join-Path $PSHOME 'Modules'
    Import-Module Microsoft.PowerShell.Management, Microsoft.PowerShell.Utility, CimCmdlets -ErrorAction Stop
    . (Join-Path $PSScriptRoot 'PortableMigration.Core.ps1')
    $platform = @{
        GetProcesses = {
            foreach ($process in Get-CimInstance Win32_Process -Filter "Name = 'RepoTracker.Desktop.exe'") {
                $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwnerSid
                [pscustomobject]@{
                    ExecutablePath = $process.ExecutablePath; CommandLine = $process.CommandLine
                    SessionId = $process.SessionId
                    OwnerSid = if ($owner.ReturnValue -eq 0) { $owner.Sid } else { '' }
                }
            }
        }
        GetStartup = {
            $values = @{}
            $path = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
            if (Test-Path -LiteralPath $path) {
                $key = Get-Item -LiteralPath $path
                foreach ($name in $key.GetValueNames()) { $values[$name] = $key.GetValue($name) }
            }
            return $values
        }
        SetStartup = {
            param($Name, $Command)
            Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name $Name -Value $Command -Type String
        }
        StartApplication = {
            param($Executable, $Profile)
            if ($Profile.EndsWith('\')) { $Profile += '\' }
            Start-Process -FilePath $Executable -ArgumentList @('--profile', ('"' + $Profile + '"'), '--minimized') -WindowStyle Hidden
        }
    }
    $result = Invoke-PortableMigration @PSBoundParameters -Platform $platform `
        -CurrentSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) `
        -SessionId (Get-Process -Id $PID).SessionId -DefaultProfile (Join-Path $env:LOCALAPPDATA 'RepoTracker')
    exit $result.ExitCode
} catch {
    [IO.File]::WriteAllText($ReportPath, $_.Exception.Message, [Text.Encoding]::UTF8)
    exit 1
}
