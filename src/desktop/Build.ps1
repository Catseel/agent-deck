param([string]$SdkDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$version = "1.0.2365.46"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "artifacts\desktop"
$cache = Join-Path $root "artifacts\sdk"
$exe = Join-Path $out 'AgentProducer.exe'
New-Item -Path $out,$cache -ItemType Directory -Force | Out-Null
$files = [ordered]@{
    "Microsoft.Web.WebView2.Core.dll" = "lib/net462/Microsoft.Web.WebView2.Core.dll"
    "Microsoft.Web.WebView2.WinForms.dll" = "lib/net462/Microsoft.Web.WebView2.WinForms.dll"
    "WebView2Loader.dll" = "runtimes/win-x64/native/WebView2Loader.dll"
}

if (!$SdkDirectory -and (Test-Path -LiteralPath "$cache\$version\WebView2Loader.dll")) { $SdkDirectory = "$cache\$version" }
if (!$SdkDirectory) {
    $SdkDirectory = Join-Path $cache $version
    New-Item -Path $SdkDirectory -ItemType Directory -Force | Out-Null
    $package = "microsoft.web.webview2.$version.nupkg"
    $source = Join-Path $cache $package
    if (!(Test-Path -LiteralPath $source)) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/$package" -OutFile "$source.download"
        Move-Item -LiteralPath "$source.download" -Destination $source
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($source)
    try {
        foreach ($name in $files.Keys) {
            $entry = $zip.GetEntry($files[$name])
            if (!$entry) { throw "Missing SDK file: $name" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,(Join-Path $SdkDirectory $name),$true)
        }
    } finally { $zip.Dispose() }
}

$options = @('/nologo','/codepage:65001','/optimize+','/target:winexe','/platform:x64',"/out:$exe",
    '/main:AgentDeck.DesktopApp',"/win32manifest:$PSScriptRoot\Desktop.manifest",
    '/r:System.Web.Extensions.dll','/r:System.Security.dll','/r:System.IO.Compression.FileSystem.dll','/r:System.IO.Compression.dll','/r:System.Net.Http.dll',
    '/r:System.Windows.Forms.dll','/r:System.Drawing.dll')
foreach ($name in $files.Keys) {
    $path = (Get-Item -LiteralPath (Join-Path $SdkDirectory $name)).FullName
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne "Valid" -or $signature.SignerCertificate.Subject -notmatch '^CN=Microsoft Corporation,') {
        throw "Expected a Microsoft-signed SDK file: $name"
    }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion -ne $version) { throw "Expected version $version of $name" }
    if ($name -eq 'WebView2Loader.dll') {
        $pe = [IO.File]::ReadAllBytes($path)
        if ([BitConverter]::ToUInt16($pe,([BitConverter]::ToInt32($pe,60)+4)) -ne 0x8664) {throw 'Expected the x64 loader'}
    } else { $options += "/r:$path" }
    $options += "/resource:$path,$name"
}
foreach ($name in 'index.html','app.js','models.js','deck.js','style.css','local.css','deck.css','replies.css','replies.js','plugins.js','plugin-api.js') {
    $options += "/resource:$root\ui\$name,$name"
}
$options += "/resource:$PSScriptRoot\desktop.css,desktop.css"

# Draw the same three-layer mark used by the sidebar, at the sizes Windows needs.
Add-Type -AssemblyName System.Drawing
$icon = Join-Path $out "AgentProducer.ico"
$frames = @()
foreach ($size in 16,24,32,48,64,128,256) {
    $bmp = [Drawing.Bitmap]::new($size,$size)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.ScaleTransform(($size / 64),($size / 64))
    $shape = [Drawing.Drawing2D.GraphicsPath]::new()
    foreach ($arc in @(@(1,1,180),@(33,1,270),@(33,33,0),@(1,33,90))) {
        $shape.AddArc($arc[0],$arc[1],30,30,$arc[2],90)
    }
    $shape.CloseFigure()
    $brush = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(4,2),[Drawing.Point]::new(52,60),
        [Drawing.ColorTranslator]::FromHtml('#806BFF'),[Drawing.ColorTranslator]::FromHtml('#4932C9'))
    $g.FillPath($brush,$shape)
    $pen = [Drawing.Pen]::new([Drawing.Color]::White,3.8)
    $pen.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
    $pen.StartCap = $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
    $g.DrawPolygon($pen,[Drawing.Point[]]@([Drawing.Point]::new(32,12),[Drawing.Point]::new(53,23),[Drawing.Point]::new(32,34),[Drawing.Point]::new(11,23)))
    foreach ($y in 32,41) {
        $g.DrawLines($pen,[Drawing.Point[]]@([Drawing.Point]::new(11,$y),[Drawing.Point]::new(32,($y+11)),[Drawing.Point]::new(53,$y)))
    }
    $buffer = [IO.MemoryStream]::new()
    $bmp.Save($buffer,[Drawing.Imaging.ImageFormat]::Png)
    $frames += [PSCustomObject]@{Size=$size%256;Bytes=$buffer.ToArray()}
    foreach ($resource in @($buffer,$pen,$brush,$shape,$g,$bmp)) { $resource.Dispose() }
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create($icon))
try {
    $writer.Write([int]65536)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $writer.Write([byte[]]@($frame.Size,$frame.Size,0,0,1,0,32,0))
        $writer.Write([int]$frame.Bytes.Length)
        $writer.Write([int]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
} finally { $writer.Dispose() }
$options += "/win32icon:$icon"
$options += Get-ChildItem $root -File -Filter "*.cs" | Where-Object Name -ne 'Program.cs' | Select-Object -ExpandProperty FullName
$options += Get-ChildItem $PSScriptRoot -File -Filter "*.cs" | Select-Object -ExpandProperty FullName
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" @options
if ($LASTEXITCODE -ne 0) { throw "Desktop build failed" }
Write-Output "Created $exe"
