[CmdletBinding(DefaultParameterSetName='Build')]
param(
    [Parameter(ParameterSetName='Build')][ValidateNotNullOrEmpty()][string]$SdkDirectory,
    [Parameter(ParameterSetName='Reuse', Mandatory=$true)][switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'

if (!$SkipBuild) {
    $buildOptions = @()
    if ($PSBoundParameters.ContainsKey('SdkDirectory')) {
        $sdk = Get-Item -LiteralPath $SdkDirectory
        if ($sdk -isnot [IO.DirectoryInfo]) { throw 'Expected an offline WebView2 SDK directory.' }
        $buildOptions = @('-SdkDirectory', $sdk.FullName)
    }
    & (Join-Path $PSScriptRoot 'Build.cmd') @buildOptions
    if ($LASTEXITCODE -ne 0) { throw 'Desktop build failed. Package not updated.' }
}

# Keep the archive layout explicit. Never walk the project or shortcuts directory.
$names = @('AgentProducer.exe', 'README.md', 'tools/New-ProjectShortcut.ps1')
foreach ($name in @('tools') + $names) {
    $item = Get-Item -LiteralPath (Join-Path $PSScriptRoot $name)
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing linked input: $name" }
    if ($name -ne 'tools' -and ($item -isnot [IO.FileInfo] -or !$item.Length)) { throw "Invalid input: $name" }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$dist = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot 'dist'))
if ($dist.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing a linked dist directory.' }
$result = Join-Path $dist.FullName 'AgentProducer-win-x64.zip'
$temp = Join-Path $dist.FullName ([IO.Path]::GetRandomFileName())
try {
    $zip = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $names) {
            $source = Join-Path $PSScriptRoot $name
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $source, $name) | Out-Null
        }
    } finally { $zip.Dispose() }

    # Inspect the archived EXE without running it. A fresh .NET Framework process avoids
    # reusing a previously loaded assembly with the same name (including the test host).
    $winPS = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $winPS -NoProfile -NonInteractive -Command {
        param($Path)
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($Path)
        try {
            $entry = $archive.GetEntry('AgentProducer.exe')
            $reader = [IO.BinaryReader]::new($entry.Open())
            try { $app = [Reflection.Assembly]::ReflectionOnlyLoad($reader.ReadBytes($entry.Length)) }
            finally { $reader.Dispose() }
        } finally { $archive.Dispose() }
        if ($app.GetName().ProcessorArchitecture -ne 'Amd64') { exit 1 }
        foreach ($name in 'desktop.css', 'WebView2Loader.dll', 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll') {
            $info = $app.GetManifestResourceInfo($name)
            if (!($info.ResourceLocation -band [Reflection.ResourceLocation]::Embedded)) { exit 1 }
        }
    } -Args $temp
    if ($LASTEXITCODE -ne 0) { throw 'Expected the x64 desktop AgentProducer.exe with embedded WebView2 resources. Run .\Build.cmd.' }

    # Publish only a completed archive and preserve the last good ZIP on errors.
    if ([IO.File]::Exists($result)) {
        if ([IO.File]::GetAttributes($result) -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing a linked package.' }
        [IO.File]::Replace($temp, $result, [NullString]::Value)
    } else {
        [IO.File]::Move($temp, $result)
    }
} finally { [IO.File]::Delete($temp) }
Write-Output "Created $result"
Write-Output "SHA256 $((Get-FileHash -Algorithm SHA256 -LiteralPath $result).Hash)"
