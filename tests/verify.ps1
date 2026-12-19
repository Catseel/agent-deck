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
    foreach ($suite in 'WorkspaceTests', 'IntegratedTestsTests', 'WorkflowTests', 'StorageTests', 'ProfileTests', 'PluginTests', 'PluginSourceTests', 'PluginCenterTests', 'PluginTextTests', 'PluginTasksTests', 'PublicationTests', 'PublishPolicyTests', 'PrCommentTests', 'ReplyStreamTests', 'ProjectConversationsTests', 'MemoryTests', 'PortableNodeTests', 'EnvironmentInstallTests') {
        $testFiles = $files
        $testOut = $out
        if ($suite -eq 'ProfileTests') {
            $testFiles += (Resolve-Path -LiteralPath 'src\desktop\Profiles.cs').Path
            $testFiles += (Resolve-Path -LiteralPath 'tools\ImportDesktopHistory.cs').Path
        }
        if ($suite -eq 'ProjectConversationsTests') {
            # This suite creates its own codex.exe on PATH. Keep the shared fixture out of its directory.
            $testOut = Join-Path $root 'tests\artifacts\project-conversations'
            New-Item -Path $testOut -ItemType Directory -Force | Out-Null
        }
        $runner = Join-Path $testOut "$suite.exe"
        & $csc /nologo /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.IO.Compression.FileSystem.dll /r:System.IO.Compression.dll /r:System.Net.Http.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/main:AgentDeck.$suite" "/out:$runner" "tests\$suite.cs" $testFiles
        if ($LASTEXITCODE) { throw "$suite build failed" }
        & $runner
        if ($LASTEXITCODE) { throw "$suite failed" }
    }
    & .\src\Build.cmd
    if ($LASTEXITCODE) { throw 'Test host build failed' }
    $suites = @('integration','protocol','local-models','providers')
    if ($Browser) { $suites += 'browser' }
    foreach ($suite in $suites) {
        node "tests\$suite.cjs"
        if ($LASTEXITCODE) { throw "$suite failed" }
    }
} finally { Pop-Location }
