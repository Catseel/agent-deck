@echo off
setlocal
pushd "%~dp0"
if not exist artifacts\win-x64 mkdir artifacts\win-x64
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /optimize+ /target:winexe /platform:x64 /out:artifacts\win-x64\AgentProducer.exe /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.IO.Compression.FileSystem.dll /r:System.IO.Compression.dll /r:System.Net.Http.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:ui\index.html,index.html /resource:ui\app.js,app.js /resource:ui\plugins.js,plugins.js /resource:ui\models.js,models.js /resource:ui\style.css,style.css /resource:ui\replies.js,replies.js /resource:ui\replies.css,replies.css /resource:ui\local.css,local.css /resource:ui\deck.js,deck.js /resource:ui\deck.css,deck.css *.cs
set "result=%errorlevel%"
if "%result%"=="0" echo Created %CD%\artifacts\win-x64\AgentProducer.exe
popd
exit /b %result%
