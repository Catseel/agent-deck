@echo off
setlocal
pushd "%~dp0"
call src\desktop\Build.cmd %*
if errorlevel 1 (popd & exit /b 1)
copy /y "src\artifacts\desktop\AgentProducer.exe" "AgentProducer.exe" >nul
if errorlevel 1 (popd & exit /b 1)
echo Created %CD%\AgentProducer.exe
popd
exit /b 0
