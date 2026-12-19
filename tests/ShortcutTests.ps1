$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '..\tools\New-ProjectShortcut.ps1'
$tmp = Join-Path $PSScriptRoot ('artifacts\links-' + [guid]::NewGuid().ToString('N'))
$folder = [IO.Directory]::CreateDirectory("$tmp\项目 示例").FullName
$app = "$tmp\AgentProducer.exe"
$native = "$folder\项目控制台.exe"
# Empty placeholders for WScript.Shell metadata tests. No application is executed.
[IO.File]::WriteAllBytes($app, [byte[]]@())
[IO.File]::WriteAllBytes($native, [byte[]]@())
$config = @{Project=$folder; Name='入口示例'; Exe=$app}
$shell = New-Object -ComObject WScript.Shell
$primary = "$tmp\shortcuts\Agent Producer - 入口示例.lnk"
$other = "$tmp\shortcuts\通用版\Agent Producer - 入口示例.lnk"
$expected = '--project "' + $folder + '" --name "入口示例"'
function Assert-Shortcut([string]$Path, [string]$Target, [string]$Parameters) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing $Path" }
    $link = $shell.CreateShortcut($Path)
    if ($link.TargetPath -ne $Target -or $link.Arguments -cne $Parameters -or
        $link.WorkingDirectory -ne [IO.Path]::GetDirectoryName($Target)) { throw "Mismatched shortcut $Path" }
}
& $script @config | Out-Null
Assert-Shortcut $primary $app $expected
& $script @config -ProjectApp $native | Out-Null
Assert-Shortcut $primary $native ''
Assert-Shortcut $other $app $expected
$stamp = (Get-FileHash -LiteralPath $primary).Hash
& $script @config -ProjectApp $native | Out-Null
if ($stamp -ne (Get-FileHash -LiteralPath $primary).Hash) { throw 'Rewrote a matching shortcut.' }
$rejected = $false
try { & $script @config | Out-Null } catch { $rejected = $true }
if (!$rejected) { throw 'A regular link replaced a project application.' }
Assert-Shortcut $primary $native ''
$config.Name='自定义'
$custom=(& $script @config).FullName
$entry=$shell.CreateShortcut($custom)
$entry.Description='用户自定义'
$entry.Save()
$before=(Get-FileHash -LiteralPath $custom).Hash
$rejected=$false
try { & $script @config -ProjectApp $native | Out-Null } catch { $rejected = $true }
if (!$rejected -or $before -ne (Get-FileHash -LiteralPath $custom).Hash) { throw 'Custom link protection failed.' }
Write-Output 'PASS native entry, alternate profile, Unicode, repeat operation and customized link protection'
