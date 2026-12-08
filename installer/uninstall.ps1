#Requires -Version 5.1
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Sound2Max")
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argsList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -InstallDir `"$InstallDir`""
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList -PassThru -Wait
    exit $p.ExitCode
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$pkgRoot = Split-Path -Parent $scriptDir
$setupExe = Join-Path $pkgRoot "driver\vbcable\VBCABLE_Setup_x64.exe"
if (-not (Test-Path $setupExe)) {
    $setupExe = Join-Path $InstallDir "driver\vbcable\VBCABLE_Setup_x64.exe"
}

Write-Host "正在停止 Xiaomi Sound 2 Max 托盘程序..."
foreach ($proc in (Get-Process -Name "Sound2Max" -ErrorAction SilentlyContinue)) {
    try { $proc.Kill(); $proc.WaitForExit(3000) | Out-Null } catch {}
}
Start-Sleep -Milliseconds 400

$smLnk = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Xiaomi Sound 2 Max.lnk"
$stLnk = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup\Xiaomi Sound 2 Max Audio Bridge.lnk"
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "Sound2Max" -ErrorAction SilentlyContinue
Remove-Item -Force -ErrorAction SilentlyContinue $smLnk, $stLnk

if (Test-Path $setupExe) {
    Write-Host "正在卸载虚拟声卡驱动 (VB-Audio Virtual Cable)..."
    Start-Process -FilePath $setupExe -ArgumentList "-u -h" -WorkingDirectory (Split-Path $setupExe) -Wait
}

if (Test-Path $InstallDir) {
    Write-Host "正在清理安装目录 $InstallDir ..."
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $InstallDir
}

Write-Host "卸载完成！如需彻底清除驱动残留，重启电脑即可。" -ForegroundColor Green
