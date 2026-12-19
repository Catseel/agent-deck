$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$desktop = Join-Path $root 'src\artifacts\desktop\AgentProducer.exe'
$tmp = Join-Path $root ('tests\artifacts\desktop-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -Path $tmp -ItemType Directory -Force | Out-Null
$runner = Join-Path $tmp 'DesktopSmoke.exe'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /platform:x64 /target:exe /r:Microsoft.CSharp.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$runner" "$PSScriptRoot\DesktopSmoke.cs"
if ($LASTEXITCODE -ne 0) { throw "Smoke build failed" }
$project=$root

& $runner $desktop $tmp "$root\docs\screenshots\agent-console" $project
if ($LASTEXITCODE -ne 0) { throw "Desktop test failed ($LASTEXITCODE)" }
# Exercise real form submission with a separate test CLI and a throwaway Git project.
$fixture = Join-Path $tmp 'fixture'
$sample = Join-Path $fixture 'sample'
New-Item -ItemType Directory -Path $sample -Force | Out-Null
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /r:System.Web.Extensions.dll "/out:$fixture\codex.exe" "$PSScriptRoot\FakeCodex.cs"
if ($LASTEXITCODE -ne 0) { throw "Fixture build failed" }
git -C $sample init -q -b main
if ($LASTEXITCODE -ne 0) { throw "Fixture init failed" }
Set-Content -LiteralPath "$sample\package.json" -Encoding ASCII -Value '{"name":"sample","engines":{"node":">=20"},"devDependencies":{"example":"1.0.0"}}'
git -C $sample add -- package.json
git -C $sample -c user.name=Test -c user.email=test@example.invalid commit -q -m sample
if ($LASTEXITCODE -ne 0) { throw "Fixture commit failed" }
$previousPath = $env:PATH
try {
    $env:PATH = "$fixture;$previousPath"
    & $runner $desktop "$fixture\data" "$root\docs\screenshots\agent-console" $sample fixture
    if ($LASTEXITCODE -ne 0) { throw "Fixture UI test failed ($LASTEXITCODE)" }
    # A sandboxed file round trip through the same bridge as a business plugin.
    $probe = @{
        kind='agent-producer.plugin'; version=1; id='bridge-check'; name='Bridge check'; description='Offline test'
        capabilities=@('storage','attachments'); html='<main></main>'; css=''
        script=@'
(async()=>{
  const prior=await AP.load()
  const file=prior.file || await AP.attach(new File(['sample'], 'sample.txt'))
  if(await AP.extract(file.id)!=='sample')throw Error('Unexpected attachment')
  await AP.save({file})
})()
'@
    }
    $probe | ConvertTo-Json -Compress | Set-Content -LiteralPath "$fixture\check.json" -Encoding UTF8
    & $runner $desktop "$fixture\probe\data" "$fixture\shots" $sample plugin "$fixture\check.json"
    if ($LASTEXITCODE -ne 0) { throw "Plugin attachment round trip failed ($LASTEXITCODE)" }
} finally { $env:PATH = $previousPath }
