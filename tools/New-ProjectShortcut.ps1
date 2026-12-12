[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Project,
    [string]$Name,
    [string]$Exe = (Join-Path (Split-Path -Parent $PSScriptRoot) 'AgentDeck.exe')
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
$destination = Join-Path $dir ("Agent Deck - " + $Name + ".lnk")
$arguments = '--project "' + $path + '" --name "' + $Name + '"'
if ($arguments.Length -gt 255 -or $destination.Length -ge 260) { throw 'Path or shortcut name is too long.' }
[IO.Directory]::CreateDirectory($dir) | Out-Null
if ((Get-Item -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'The shortcuts directory must not be a link.'
}
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($destination)
if (Test-Path -LiteralPath $destination) {
    if ($link.TargetPath -ne $app.FullName -or $link.Arguments -ne $arguments) {
        throw "A different shortcut exists. Choose another name: $destination"
    }
} else {
    $link.TargetPath = $app.FullName
    $link.Arguments = $arguments
    $link.WorkingDirectory = $app.DirectoryName
    $link.Description = "Agent Deck - " + $Name
    $link.Save()
}
$saved = $shell.CreateShortcut($destination)
if ($saved.TargetPath -ne $app.FullName -or $saved.Arguments -cne $arguments) {
    throw "Failed to verify shortcut: $destination"
}
Get-Item -LiteralPath $destination
