@echo off
setlocal
pushd "%~dp0"
call src\desktop\Build.cmd %*
if errorlevel 1 (popd & exit /b 1)
copy /y "src\artifacts\desktop\AgentDeck.exe" "AgentDeck.exe" >nul
if errorlevel 1 (popd & exit /b 1)
echo Created %CD%\AgentDeck.exe
popd
exit /b 0
