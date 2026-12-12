@echo off
setlocal
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
powershell.exe -NoLogo -NoProfile -NonInteractive -File "%~dp0Build.ps1" %*
exit /b %errorlevel%
