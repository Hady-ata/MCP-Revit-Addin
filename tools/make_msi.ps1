# Builds dist\HadyMCPforRevit-<version>.msi from dist\HadyMCPforRevit.bundle (run tools\make_bundle.py first).
# Needs WiX 3: candle.exe, light.exe and heat.exe. They are looked for in -WixBin, on PATH, and in the
# NuGet cache (package wixsharp.wix.bin).
param(
    [string]$Version = '1.0.0',
    [string]$WixBin = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$bundle = Join-Path $dist 'HadyMCPforRevit.bundle'
if (-not (Test-Path (Join-Path $bundle 'PackageContents.xml'))) { throw "Bundle not found: $bundle. Run tools\make_bundle.py first." }

if (-not $WixBin) {
    $onPath = Get-Command candle.exe -ErrorAction SilentlyContinue
    if ($onPath) { $WixBin = Split-Path -Parent $onPath.Source }
    else {
        $cached = Get-ChildItem (Join-Path $env:USERPROFILE '.nuget\packages\wixsharp.wix.bin') -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1
        if ($cached) { $WixBin = Join-Path $cached.FullName 'tools\bin' }
    }
}
if (-not $WixBin -or -not (Test-Path (Join-Path $WixBin 'candle.exe'))) { throw 'WiX 3 (candle.exe) was not found. Pass -WixBin <folder>.' }

$work = Join-Path $dist 'msi-obj'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null

# Icon for "Installed apps": the 32 px PNG wrapped as an .ico.
$png = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'store\icon32.png'))
$ico = Join-Path $work 'app.ico'
$ms = New-Object IO.MemoryStream
$bw = New-Object IO.BinaryWriter $ms
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]1)          # header: one image
$bw.Write([byte]32); $bw.Write([byte]32); $bw.Write([byte]0); $bw.Write([byte]0)
$bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$png.Length); $bw.Write([uint32]22)
$bw.Write($png); $bw.Flush()
[IO.File]::WriteAllBytes($ico, $ms.ToArray())

function Run($exe, [string[]]$arguments) {
    & (Join-Path $WixBin $exe) @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe failed with exit code $LASTEXITCODE" }
}

$files = Join-Path $work 'Files.wxs'
Run 'heat.exe' @('dir', $bundle, '-nologo', '-cg', 'BundleFiles', '-dr', 'INSTALLFOLDER', '-gg', '-g1', '-sfrag', '-srd', '-sreg', '-scom',
    '-var', 'var.BundleDir', '-out', $files)

$defines = @("-dVersion=$Version", "-dBundleDir=$bundle", "-dIconFile=$ico", "-dArtDir=$(Join-Path $PSScriptRoot 'installer')")
Run 'candle.exe' (@('-nologo', '-arch', 'x64', '-ext', 'WixUtilExtension') + $defines + @('-out', "$work\", (Join-Path $PSScriptRoot 'installer\Product.wxs'), $files))

$msi = Join-Path $dist "HadyMCPforRevit-$Version.msi"
if (Test-Path $msi) { Remove-Item $msi -Force }
Run 'light.exe' @('-nologo', '-ext', 'WixUIExtension', '-ext', 'WixUtilExtension', '-cultures:en-us',
    '-loc', (Join-Path $PSScriptRoot 'installer\Text.wxl'),
    # Per-user install into the profile: the files are their own key paths, and the folder is removed by RemoveFolderEx.
    '-sice:ICE38', '-sice:ICE64', '-sice:ICE91', '-spdb', '-out', $msi, (Join-Path $work 'Product.wixobj'), (Join-Path $work 'Files.wixobj'))

Remove-Item $work -Recurse -Force
"{0}  {1:N1} MB" -f $msi, ((Get-Item $msi).Length / 1MB)
