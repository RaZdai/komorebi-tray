# Builds tools\convert-test.cs against the tray's sources and runs it on generated sample pictures.
#   .\tools\convert-test.ps1                 every format
#   .\tools\convert-test.ps1 PNG,JPG,ICO     only these targets (WEBP and AVIF run the bundled encoders)
param([string]$Formats = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$csc  = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf  = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\WPF"
$exe  = Join-Path $root 'build\convert-test.exe'
& $csc /nologo /optimize+ /target:exe /platform:anycpu "/out:$exe" /main:KomorebiTray.ConvertTest `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    "/r:$wpf\PresentationCore.dll" "/r:$wpf\WindowsBase.dll" /r:System.Xaml.dll `
    (Join-Path $root 'src\tray.cs') (Join-Path $root 'src\mixer.cs') (Join-Path $root 'src\convert.cs') (Join-Path $root 'tools\convert-test.cs') 2>&1 |
    Where-Object { $_ -notmatch 'warning CS0108|Location of symbol' }
if ($LASTEXITCODE -ne 0) { throw 'test build failed' }

$work = Join-Path $env:TEMP 'komorebi-tray-convert-test'
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$work\in", "$work\out" | Out-Null

Add-Type -AssemblyName PresentationCore, WindowsBase, System.Drawing
# 1. PNG with transparency: a colour gradient fading out towards the right
$w = 640; $h = 400
$px = New-Object byte[] ($w * $h * 4)
for ($y = 0; $y -lt $h; $y++) { for ($x = 0; $x -lt $w; $x++) {
    $i = ($y * $w + $x) * 4
    $px[$i] = [byte](255 * $x / $w); $px[$i + 1] = [byte](255 * $y / $h); $px[$i + 2] = [byte](128 + 127 * [math]::Sin($x / 23.0))
    $px[$i + 3] = [byte](255 - 200 * $x / $w) } }
$bmp = [System.Windows.Media.Imaging.BitmapSource]::Create($w, $h, 96, 96, [System.Windows.Media.PixelFormats]::Bgra32, $null, $px, $w * 4)
$enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
$enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
$fs = [IO.File]::Create("$work\in\alpha.png"); $enc.Save($fs); $fs.Dispose()

# 2. JPEG photo tagged "rotate 90° clockwise" (EXIF orientation 6)
$w2 = 800; $h2 = 500
$px2 = New-Object byte[] ($w2 * $h2 * 4)
for ($y = 0; $y -lt $h2; $y++) { for ($x = 0; $x -lt $w2; $x++) {
    $i = ($y * $w2 + $x) * 4
    $px2[$i] = [byte](($x * 3 + $y) % 256); $px2[$i + 1] = [byte](($y * 2) % 256); $px2[$i + 2] = [byte]((255 - $x / 4) % 256); $px2[$i + 3] = 255 } }
$photo = [System.Windows.Media.Imaging.BitmapSource]::Create($w2, $h2, 96, 96, [System.Windows.Media.PixelFormats]::Bgra32, $null, $px2, $w2 * 4)
$md = New-Object System.Windows.Media.Imaging.BitmapMetadata 'jpg'
$md.SetQuery('/app1/ifd/{ushort=274}', [uint16]6)
$jenc = New-Object System.Windows.Media.Imaging.JpegBitmapEncoder
$jenc.QualityLevel = 92
$jenc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($photo, $null, $md, $null))
$fs = [IO.File]::Create("$work\in\photo-rotated.jpg"); $jenc.Save($fs); $fs.Dispose()

# 3. A WebP (decoded by Windows' WebP extension), if the encoder cache has libwebp's sample
$webp = Get-ChildItem (Join-Path $root '.cache') -Recurse -Filter test.webp -ErrorAction SilentlyContinue | Select-Object -First 1
if ($webp) { Copy-Item $webp.FullName "$work\in\sample.webp" }

$args2 = @($work); if ($Formats) { $args2 += $Formats }
& $exe @args2
"exit code: $LASTEXITCODE  (outputs in $work\out)"
