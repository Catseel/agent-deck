[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Project, [switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'tools\artifacts'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$exe = Join-Path $out 'ImportDesktopHistory.exe'
$files = (Get-ChildItem -Path "$root\src\*.cs").FullName
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.IO.Compression.FileSystem.dll /r:System.IO.Compression.dll /r:System.Net.Http.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /main:AgentDeck.ImportDesktopHistory "/out:$exe" "$PSScriptRoot\ImportDesktopHistory.cs" "$root\src\desktop\Profiles.cs" $files
if ($LASTEXITCODE) { throw 'History importer build failed.' }
if ($Apply) { & $exe $Project --apply } else { & $exe $Project }
if ($LASTEXITCODE) { throw 'History import check failed.' }
