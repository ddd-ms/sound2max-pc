#Requires -Version 5.1
$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`"" -Wait
    exit $LASTEXITCODE
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$setupExe = Join-Path $scriptDir "driver\vbcable\VBCABLE_Setup_x64.exe"

# Remove startup entries (HKCU Run + legacy Startup shortcut)
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "Sound2Max" -ErrorAction SilentlyContinue
$lnk = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup\Xiaomi Sound 2 Max Audio Bridge.lnk"
if (Test-Path $lnk) { Remove-Item -Force $lnk }

# Stop running Sound2Max / bridge processes
Get-CimInstance Win32_Process | Where-Object { $_.Name -ieq "Sound2Max.exe" -or $_.CommandLine -like "*sound2max*bridge.py*" } | ForEach-Object {
    Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
}

if (Test-Path $setupExe) {
    Write-Host "Uninstalling VB-Audio Virtual Cable..."
    Start-Process -FilePath $setupExe -ArgumentList "-u -h" -WorkingDirectory (Split-Path $setupExe) -Wait
    Write-Host "Uninstall finished. Reboot Windows to finalize driver removal if needed."
}
