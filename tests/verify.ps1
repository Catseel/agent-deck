param([switch]$Browser)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $root
try {
    $csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    $out = Join-Path $root 'tests\artifacts\unit'
    New-Item -Path $out -ItemType Directory -Force | Out-Null
    & $csc /nologo /codepage:65001 /r:System.Web.Extensions.dll "/out:$out\ProjectScanTests.exe" src\ProjectScan.cs tests\ProjectScanTests.cs
    if ($LASTEXITCODE) { throw 'ProjectScanTests build failed' }
    & "$out\ProjectScanTests.exe"
    if ($LASTEXITCODE) { throw 'ProjectScanTests failed' }
    & $csc /nologo /codepage:65001 /r:System.Web.Extensions.dll "/out:$out\codex.exe" tests\FakeCodex.cs
    if ($LASTEXITCODE) { throw 'FakeCodex build failed' }
    $files = (Get-ChildItem -Path 'src\*.cs').FullName
    & $csc /nologo /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.IO.Compression.FileSystem.dll /r:System.IO.Compression.dll /r:System.Net.Http.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /main:AgentDeck.WorkspaceTests "/out:$out\WorkspaceTests.exe" tests\WorkspaceTests.cs $files
    if ($LASTEXITCODE) { throw 'Workspace tests build failed' }
    & "$out\WorkspaceTests.exe"
    if ($LASTEXITCODE) { throw 'Workspace tests failed' }
    & .\src\Build.cmd
    if ($LASTEXITCODE) { throw 'Test host build failed' }
    $suites = @('integration','protocol','local-models','providers')
    if ($Browser) { $suites += 'browser' }
    foreach ($suite in $suites) {
        node "tests\$suite.cjs"
        if ($LASTEXITCODE) { throw "$suite failed" }
    }
} finally { Pop-Location }
