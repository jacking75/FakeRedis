<#
.SYNOPSIS
    Microsoft Store 제출용 MSIX(서명 없음, Store 가 서명)를 만든다: artifacts/store/<이름>-<버전>.0-x64.msix
#>
param([string]$Name = 'DevKV')

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$out = Join-Path $repo 'artifacts\store'
$payload = Join-Path $out 'payload'
if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $payload 'Assets') | Out-Null

$csproj = Join-Path $repo 'src\FakeRedis\FakeRedis.csproj'
$version = ([xml](Get-Content $csproj -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
& dotnet publish $csproj -c Release -r win-x64 -o $payload
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 실패' }
if ($Name -ne 'FakeRedis') { Rename-Item (Join-Path $payload 'FakeRedis.exe') "$Name.exe" }
Copy-Item (Join-Path $repo 'LICENSE') (Join-Path $payload 'LICENSE.txt')

$manifest = Get-Content (Join-Path $repo 'packaging\store\AppxManifest.xml') -Raw -Encoding UTF8
$manifest = $manifest.Replace('{{Name}}', $Name).Replace('{{Version}}', "$version.0")
[IO.File]::WriteAllText((Join-Path $payload 'AppxManifest.xml'), $manifest)

Add-Type -AssemblyName System.Drawing
$icon = [Drawing.Image]::FromFile((Join-Path $repo 'packaging\store\icon.png'))
foreach ($a in @(@('payload\Assets\StoreLogo.png', 50, 50), @('payload\Assets\Square44x44Logo.png', 44, 44),
                 @('payload\Assets\Square150x150Logo.png', 150, 100), @('StoreTile-300.png', 300, 300))) {
    $bmp = New-Object Drawing.Bitmap $a[1], $a[1]
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.DrawImage($icon, [int](($a[1] - $a[2]) / 2), [int](($a[1] - $a[2]) / 2), $a[2], $a[2])
    $g.Dispose()
    $bmp.Save((Join-Path $out $a[0]), [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}
$icon.Dispose()

$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" | Sort-Object FullName | Select-Object -Last 1
$package = Join-Path $out "$Name-$version.0-x64.msix"
& $makeappx.FullName pack /d $payload /p $package /o
if ($LASTEXITCODE -ne 0) { throw 'MakeAppx 포장 실패' }
Write-Host "패키지: $package"
