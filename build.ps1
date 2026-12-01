# Builds the tray and the installer with the C# compiler that ships with Windows (.NET Framework 4.8). No SDK needed.
#   build\komorebi-tray.exe          the tray on its own (build\encoders holds the image encoders it runs)
#   dist\komorebi-tray-setup.exe     the installer (the tray, icon, default config and encoders are embedded in it)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root  = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc   = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf   = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\WPF"
$build = Join-Path $root 'build'
$dist  = Join-Path $root 'dist'
$cache = Join-Path $root '.cache'
$icon  = Join-Path $root 'assets\komorebi-tray.ico'
$manifest = Join-Path $root 'src\app.manifest'
New-Item -ItemType Directory -Force $build, $dist, $cache | Out-Null

# ---- the image converter's encoders: official release builds, downloaded once and checked against pinned hashes
$encoders = @(
    @{ Zip = 'libwebp-1.6.0-windows-x64.zip'; Sha = '48886F506B21F62E4661F0F4CBFCA19800897C385128E8902542D29A950C93F1'
       Url = 'https://storage.googleapis.com/downloads.webmproject.org/releases/webp/libwebp-1.6.0-windows-x64.zip'
       Files = @{ 'cwebp.exe' = 'libwebp-1.6.0-windows-x64\bin\cwebp.exe'; 'gif2webp.exe' = 'libwebp-1.6.0-windows-x64\bin\gif2webp.exe' } },
    @{ Zip = 'libavif-1.4.2-windows-artifacts.zip'; Sha = 'CB2D9FEA43DCBAB1D0707E3B37EB7B08070AD2FB60A2C188C39EC12382C0484A'
       Url = 'https://github.com/AOMediaCodec/libavif/releases/download/v1.4.2/windows-artifacts.zip'
       Files = @{ 'avifenc.exe' = 'avifenc.exe' } }
)
$encDir = Join-Path $build 'encoders'
$gzDir  = Join-Path $cache 'gz'
New-Item -ItemType Directory -Force $encDir, $gzDir | Out-Null
foreach ($e in $encoders) {
    $zip = Join-Path $cache $e.Zip
    if (-not (Test-Path $zip)) { Write-Host "Downloading $($e.Zip)…"; Invoke-WebRequest -UseBasicParsing $e.Url -OutFile $zip }
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $e.Sha) { Remove-Item $zip; throw "$($e.Zip): checksum mismatch, download removed" }
    $x = Join-Path $cache ([IO.Path]::GetFileNameWithoutExtension($e.Zip))
    if (-not (Test-Path $x)) { Expand-Archive $zip $x }
    foreach ($name in $e.Files.Keys) {
        $src = Join-Path $x $e.Files[$name]
        Copy-Item $src (Join-Path $encDir $name) -Force
        $gz = Join-Path $gzDir "$name.gz"
        if (-not (Test-Path $gz) -or (Get-Item $gz).LastWriteTime -lt (Get-Item $src).LastWriteTime) {
            $in = [IO.File]::OpenRead($src); $out = [IO.File]::Create($gz)
            $z = New-Object IO.Compression.GZipStream($out, [IO.Compression.CompressionLevel]::Optimal)
            $in.CopyTo($z); $z.Dispose(); $out.Dispose(); $in.Dispose()
        }
    }
}

$tray = Join-Path $build 'komorebi-tray.exe'
& $csc /nologo /optimize+ /target:winexe /platform:anycpu "/out:$tray" "/win32icon:$icon" "/win32manifest:$manifest" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    "/r:$wpf\PresentationCore.dll" "/r:$wpf\WindowsBase.dll" /r:System.Xaml.dll `
    (Join-Path $root 'src\tray.cs') (Join-Path $root 'src\mixer.cs') (Join-Path $root 'src\convert.cs')
if ($LASTEXITCODE -ne 0) { throw 'tray build failed' }

# Workstation GC without the background thread: less memory for an app that is idle 99% of the time
@'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <startup><supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.8"/></startup>
  <runtime><gcConcurrent enabled="false"/></runtime>
</configuration>
'@ | Set-Content "$tray.config" -Encoding UTF8

$setup = Join-Path $dist 'komorebi-tray-setup.exe'
& $csc /nologo /optimize+ /target:winexe /platform:anycpu "/out:$setup" "/win32icon:$icon" "/win32manifest:$manifest" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    "/resource:$tray,komorebi-tray.exe" "/resource:$tray.config,komorebi-tray.exe.config" "/resource:$icon,komorebi-tray.ico" `
    "/resource:$(Join-Path $root 'config\komorebi.json'),komorebi.json" "/resource:$(Join-Path $root 'config\whkdrc'),whkdrc" `
    "/resource:$(Join-Path $root 'THIRD_PARTY_NOTICES.txt'),THIRD_PARTY_NOTICES.txt" `
    "/resource:$gzDir\cwebp.exe.gz,enc.cwebp.exe.gz" "/resource:$gzDir\gif2webp.exe.gz,enc.gif2webp.exe.gz" "/resource:$gzDir\avifenc.exe.gz,enc.avifenc.exe.gz" `
    (Join-Path $root 'installer\Setup.cs')
if ($LASTEXITCODE -ne 0) { throw 'setup build failed' }

Write-Host "Built $tray" -ForegroundColor Cyan
Write-Host "Built $setup ($([math]::Round((Get-Item $setup).Length / 1KB)) KB)" -ForegroundColor Cyan
