param(
    [string]$DesktopExe = (Join-Path $PSScriptRoot '..\AgentProducer.exe'),
    [string]$ProtocolExe = (Join-Path $PSScriptRoot '..\src\artifacts\win-x64\AgentProducer.exe')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Split-Path -Parent $PSScriptRoot
$test = Join-Path $PSScriptRoot ('artifacts\package ' + [guid]::NewGuid().ToString('N'))
$folder = [IO.Directory]::CreateDirectory("$test\项目 目录").FullName
$sdk = [IO.Directory]::CreateDirectory("$test\离线 SDK").FullName
$script = Join-Path $folder 'Package.ps1'
$package = Join-Path $folder 'dist\AgentProducer-win-x64.zip'
[IO.Directory]::CreateDirectory("$folder\tools") | Out-Null
[IO.Directory]::CreateDirectory("$folder\shortcuts") | Out-Null
Copy-Item -LiteralPath "$root\Package.ps1","$root\README.md" -Destination $folder
Copy-Item -LiteralPath "$root\tools\New-ProjectShortcut.ps1" -Destination "$folder\tools"
Copy-Item -LiteralPath $DesktopExe -Destination "$folder\AgentProducer.exe"
foreach ($extra in 'shortcuts\test.lnk', 'tools\test.lnk', 'settings.json', '.env') {
    [IO.File]::WriteAllText((Join-Path $folder $extra), 'must not ship')
}
# Exercise build routing without invoking the real SDK, compiler or network.
@'
@echo off
if not "%~1"=="" (
    if not "%~1"=="-SdkDirectory" exit /b 3
    if not exist "%~2\fixture" exit /b 4
    echo offline>"%~dp0route"
) else (
    echo default>"%~dp0route"
)
exit /b 0
'@ | Set-Content -LiteralPath "$folder\Build.cmd" -Encoding Ascii
[IO.File]::WriteAllText("$sdk\fixture", 'test')

function Assert-DeckPackage {
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $expected = @('AgentProducer.exe','README.md','tools/New-ProjectShortcut.ps1')
        if ($archive.Entries.Count -ne $expected.Count) { throw 'Unexpected package contents.' }
        foreach ($name in $expected) {
            $entry = $archive.GetEntry($name)
            if (!$entry) { throw "Missing package entry: $name" }
            $stream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath (Join-Path $folder $name)).Hash) { throw "Mismatched entry: $name" }
        }
    } finally { $archive.Dispose() }
}
function Assert-DeckRejection([scriptblock]$Attempt, [string]$Expected) {
    $failed = $false
    try { & $Attempt | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        $failed = $true
    }
    if (!$failed -or (Get-FileHash -LiteralPath $package).Hash -ne $stamp) { throw "Failed rejection: $Expected" }
}

& $script -SkipBuild | Out-Null
if (Test-Path -LiteralPath "$folder\route") { throw 'SkipBuild invoked the build.' }
Assert-DeckPackage
# A new release must replace the old ZIP rather than update it in place.
[IO.File]::WriteAllText($package, 'old package')
& $script | Out-Null
if ((Get-Content -LiteralPath "$folder\route") -ne 'default') { throw 'Expected default build.' }
Assert-DeckPackage
& $script -SdkDirectory $sdk | Out-Null
if ((Get-Content -LiteralPath "$folder\route") -ne 'offline') { throw 'Expected offline build.' }
Assert-DeckPackage
$stamp = (Get-FileHash -LiteralPath $package).Hash
[IO.File]::WriteAllText("$folder\Build.cmd", '@exit /b 1')
Assert-DeckRejection { & $script } 'Desktop build failed'
Copy-Item -LiteralPath $ProtocolExe -Destination "$folder\AgentProducer.exe" -Force
Assert-DeckRejection { & $script -SkipBuild } 'Expected the x64 desktop'
if (@(Get-ChildItem -LiteralPath "$folder\dist" -Force).Count -ne 1) { throw 'Unexpected packaging leftovers.' }
# Confirm that a subsequent valid desktop package still succeeds.
Copy-Item -LiteralPath $DesktopExe -Destination "$folder\AgentProducer.exe" -Force
& $script -SkipBuild | Out-Null
Assert-DeckPackage
Write-Output 'PASS ZIP allowlist and hashes, offline SDK routing, SkipBuild, failed build and protocol host rejection'
