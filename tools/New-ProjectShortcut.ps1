[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Project,
    [string]$Name,
    [string]$Exe = (Join-Path (Split-Path -Parent $PSScriptRoot) 'AgentProducer.exe'),
    [string]$ProjectApp
)
$ErrorActionPreference = 'Stop'
$app = Get-Item -LiteralPath $Exe
$folder = Get-Item -LiteralPath $Project
if ($app -isnot [IO.FileInfo] -or $app.Extension -ne '.exe') { throw 'Expected an EXE file.' }
if ($folder -isnot [IO.DirectoryInfo] -or !$folder.Parent -or $folder.FullName -notmatch '^[a-zA-Z]:\\') {
    throw 'Select a local project directory, not a drive root.'
}
$path = $folder.FullName.TrimEnd('\')
if (!$PSBoundParameters.ContainsKey('Name')) { $Name = $folder.Name }
$Name = $Name.Trim()
if (!$Name -or $Name.Length -gt 80 -or $Name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $Name.EndsWith('.')) {
    throw 'Choose a valid shortcut name of 1 to 80 characters.'
}
$dir = Join-Path $app.DirectoryName 'shortcuts'
$fileName = "Agent Producer - " + $Name + ".lnk"
$destination = Join-Path $dir $fileName
$arguments = '--project "' + $path + '" --name "' + $Name + '"'
if ($arguments.Length -gt 255 -or $destination.Length -ge 260) { throw 'Path or shortcut name is too long.' }
function Initialize-DeckLinkDirectory([string]$FolderPath) {
    [IO.Directory]::CreateDirectory($FolderPath) | Out-Null
    if ((Get-Item -LiteralPath $FolderPath).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "The shortcuts directory must not be a link: $FolderPath"
    }
}
$shell = New-Object -ComObject WScript.Shell
function Set-DeckLink([string]$LinkPath, [IO.FileInfo]$Target, [string]$Options, [string]$Label, [switch]$ReplaceDeck) {
    $exists = Test-Path -LiteralPath $LinkPath
    if ($exists -and ((Get-Item -LiteralPath $LinkPath).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to update a redirected link: $LinkPath"
    }
    $link = $shell.CreateShortcut($LinkPath)
    if ($exists) {
        if ($link.TargetPath -eq $Target.FullName -and $link.Arguments -ceq $Options -and
            $link.WorkingDirectory -eq $Target.DirectoryName) { return }
        # Migrate only a stock Agent Producer link after verifying the alternate entry.
        if (!$ReplaceDeck -or $link.TargetPath -ne $app.FullName -or $link.Arguments -cne $arguments -or
            $link.WorkingDirectory -ne $app.DirectoryName -or $link.Description -cne "Agent Producer - $Name" -or
            $link.Hotkey -or $link.WindowStyle -ne 1 -or $link.IconLocation -notin @('',',0')) {
            throw "A different shortcut exists. Choose another name: $LinkPath"
        }
    }
    $link.TargetPath = $Target.FullName
    $link.Arguments = $Options
    $link.WorkingDirectory = $Target.DirectoryName
    $link.Description = $Label
    $link.Save()
    $saved = $shell.CreateShortcut($LinkPath)
    if ($saved.TargetPath -ne $Target.FullName -or $saved.Arguments -cne $Options -or
        $saved.WorkingDirectory -ne $Target.DirectoryName) {
        throw "Failed to verify shortcut: $LinkPath"
    }
}
Initialize-DeckLinkDirectory $dir
if ($PSBoundParameters.ContainsKey('ProjectApp')) {
    $native = Get-Item -LiteralPath $ProjectApp
    if ($native -isnot [IO.FileInfo] -or $native.Extension -ne '.exe' -or $native.FullName -eq $app.FullName) {
        throw 'Select a separate project executable.'
    }
    $alternate = Join-Path $dir '通用版'
    $deckLink = Join-Path $alternate $fileName
    if ($deckLink.Length -ge 260) { throw 'Shortcut path is too long.' }
    Initialize-DeckLinkDirectory $alternate
    Set-DeckLink $deckLink $app $arguments "Agent Producer - $Name"
    # Native apps own their startup arguments and data directories.
    Set-DeckLink $destination $native '' "$Name · $($native.BaseName)" -ReplaceDeck
} else {
    Set-DeckLink $destination $app $arguments "Agent Producer - $Name"
}
Get-Item -LiteralPath $destination
