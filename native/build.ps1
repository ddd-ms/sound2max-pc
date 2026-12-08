#Requires -Version 5.1
$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$sources = @(
    (Join-Path $root "native\Crypto.cs"),
    (Join-Path $root "native\BPlist.cs"),
    (Join-Path $root "native\MfAacEncoder.cs"),
    (Join-Path $root "native\AirPlay2.cs"),
    (Join-Path $root "native\WasapiBridge.cs"),
    (Join-Path $root "native\TrayApp.cs")
)
$outExe = Join-Path $root "Sound2Max.exe"
$ico = Join-Path $root "sound2max.ico"

& $csc /nologo /target:winexe /platform:x64 /optimize+ /utf8output `
    /r:System.dll /r:System.Core.dll /r:System.Numerics.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Xaml.dll `
    /r:"$wpf\WindowsBase.dll" /r:"$wpf\PresentationCore.dll" /r:"$wpf\PresentationFramework.dll" `
    /win32icon:"$ico" `
    /out:"$outExe" `
    @sources

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$fi = Get-Item $outExe
Write-Host ("Built {0} ({1:N1} KB)" -f $fi.FullName, ($fi.Length / 1KB))
