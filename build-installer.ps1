param(
    [string]$Version = "1.0.0-beta.10.1",
    [string]$OutputDir = "dist",
    [string]$RuntimeDir = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$csc = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
)
$isccCmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($isccCmd) { $isccCandidates = @($isccCmd.Source) + $isccCandidates }
$iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found. Install it via: winget install JRSoftware.InnoSetup" }

$runtimeCandidates = @()
if ($RuntimeDir) { $runtimeCandidates += $RuntimeDir }
$runtimeCandidates += (Join-Path $root 'runtime')
$runtimeCandidates += (Join-Path $root 'Relay Preview')
$source = $runtimeCandidates | Where-Object { Test-Path (Join-Path $_ 'WebView2Loader.dll') } | Select-Object -First 1
if (-not $source) { throw "Runtime DLLs and cores not found. Provide -RuntimeDir or place WebView2 DLLs + cores/ in .\runtime\" }
$uiSource = Join-Path $root 'ui'
$dist = Join-Path $root $OutputDir
$stage = Join-Path $dist 'stage'

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'ui') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'cores\xray') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'cores\qwdtt') | Out-Null

Write-Host "1/3 Compiling V2CrackPC.exe into clean release stage..."
& $csc /nologo /target:winexe /platform:x64 /codepage:65001 /win32icon:V2CrackPC.ico `
    "/out:$(Join-Path $stage 'V2CrackPC.exe')" `
    /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    /reference:System.Web.dll /reference:System.Web.Extensions.dll `
    "/reference:$(Join-Path $source 'Microsoft.Web.WebView2.Core.dll')" `
    "/reference:$(Join-Path $source 'Microsoft.Web.WebView2.WinForms.dll')" `
    V2CrackPC.cs ConnectionController.cs ProfileImporter.cs CoreTrafficMonitor.cs
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed with exit code $LASTEXITCODE" }

Write-Host "2/3 Copying release runtime files (excluding user profiles, sing-box, and legacy EXEs)..."
foreach ($dll in @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll', 'WebView2Loader.dll')) {
    Copy-Item (Join-Path $source $dll) $stage
}
foreach ($uiFile in @('index.html', 'lucide.min.js', 'qr.js', 'LICENSE-lucide.txt')) {
    Copy-Item (Join-Path $uiSource $uiFile) (Join-Path $stage 'ui')
}
foreach ($xrayFile in @('xray.exe', 'wintun.dll', 'geoip.dat', 'geosite.dat', 'geoip-countries.dat', 'LICENSE', 'LICENSE-Wintun', 'README.md')) {
    Copy-Item (Join-Path $source "cores\xray\$xrayFile") (Join-Path $stage 'cores\xray')
}
foreach ($qwdttFile in @('qwdtt.exe', 'LICENSE')) {
    Copy-Item (Join-Path $source "cores\qwdtt\$qwdttFile") (Join-Path $stage 'cores\qwdtt')
}

Write-Host "3/4 Building Inno Setup installer with LZMA2 compression..."
& $iscc "/DSourceDir=$stage" "/DOutputDir=$dist" "/DMyAppVersion=$Version" (Join-Path $root 'V2CrackPC.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

Write-Host "4/4 Building portable ZIP archive (with portable.flag for self-contained data/)..."
$portableZip = Join-Path $dist 'v2crackPC-Portable-x64.zip'
if (Test-Path $portableZip) { Remove-Item -Force $portableZip }
Set-Content -Path (Join-Path $stage 'portable.flag') -Value "V2CrackPC portable mode: profiles and settings are stored in .\data\" -Encoding UTF8
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $portableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Remove-Item -Recurse -Force $stage
$setupInfo = Get-Item (Join-Path $dist 'v2crackPC-Setup.exe')
$zipInfo = Get-Item $portableZip
Write-Host ("Done: {0} ({1:N2} MB)" -f $setupInfo.FullName, ($setupInfo.Length / 1MB))
Write-Host ("Done: {0} ({1:N2} MB)" -f $zipInfo.FullName, ($zipInfo.Length / 1MB))
