@echo off
setlocal EnableExtensions DisableDelayedExpansion

rem Prefer PowerShell on PATH, then standard installs, then the local Codex runtime.
set "RepoTrackerPowerShell="
for %%P in (pwsh.exe) do set "RepoTrackerPowerShell=%%~$PATH:P"
if defined RepoTrackerPowerShell goto publish
for %%P in (
    "%ProgramW6432%\PowerShell\7\pwsh.exe"
    "%ProgramFiles%\PowerShell\7\pwsh.exe"
    "%LOCALAPPDATA%\Microsoft\PowerShell\7\pwsh.exe"
    "%USERPROFILE%\.cache\codex-runtimes\codex-primary-runtime\dependencies\native\powershell\pwsh.exe"
) do if exist "%%~P" (
    set "RepoTrackerPowerShell=%%~P"
    goto publish
)

echo PowerShell 7 was not found. Windows PowerShell 5.1 cannot run this script.
echo Install PowerShell 7 and reopen your terminal, then run this batch file again.
set "RepoTrackerExitCode=1"
goto finish

:publish
echo Building RepoTracker. Default output: Setup installer and portable ZIP.
echo PowerShell: "%RepoTrackerPowerShell%"
"%RepoTrackerPowerShell%" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0publish-win-x64.ps1" %*
set "RepoTrackerExitCode=%ERRORLEVEL%"

:finish
if not "%RepoTrackerExitCode%"=="0" echo Packaging failed. See the error above.
if "%RepoTrackerExitCode%"=="0" echo Packaging succeeded. Output paths are listed above.
rem Keep a double-clicked window open. Calls with arguments return immediately.
if "%~1"=="" pause
exit /b %RepoTrackerExitCode%
