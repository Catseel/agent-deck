param([string]$PreparedProfile)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$desktop = Join-Path $root 'tools\agent-console\artifacts\desktop\AgentDeckDesktop.exe'
$tmp = Join-Path $root ('tests\artifacts\desktop-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -Path $tmp -ItemType Directory -Force | Out-Null
$runner = Join-Path $tmp 'DesktopSmoke.exe'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /platform:x64 /target:exe /r:Microsoft.CSharp.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$runner" "$PSScriptRoot\DesktopSmoke.cs"
if ($LASTEXITCODE -ne 0) { throw "Smoke build failed" }
$project=$root
if ($PreparedProfile) {
    # Only read the prepared environment receipt. Do not copy credentials or user settings.
    $project=(Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PreparedProfile 'project.json') | ConvertFrom-Json).repo
    $sha=[Security.Cryptography.SHA256]::Create()
    try { $key=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($project.ToUpperInvariant()))).Replace('-','').Substring(0,16) }
    finally { $sha.Dispose() }
    $envDir=Join-Path $tmp "env\$key"
    New-Item -ItemType Directory -Path $envDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $PreparedProfile "env\$key\state.json") -Destination $envDir
}
& $runner $desktop $tmp "$root\docs\screenshots\agent-console" $project
if ($LASTEXITCODE -ne 0) { throw "Desktop test failed ($LASTEXITCODE)" }
