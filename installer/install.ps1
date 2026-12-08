#Requires -Version 5.1
<#
.SYNOPSIS
    Install or seamlessly upgrade Xiaomi Sound 2 Max (AirPlay 2) virtual audio output bridge.
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Sound2Max"),
    [switch]$SkipStopRunning
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$pkgRoot = Split-Path -Parent $scriptDir
$srcExe = Join-Path $pkgRoot "Sound2Max.exe"
$srcDriverDir = Join-Path $pkgRoot "driver\vbcable"
$setupExe = Join-Path $srcDriverDir "VBCABLE_Setup_x64.exe"
$renderBase = "SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render"

if (-not (Test-Path $srcExe)) {
    Write-Host "错误: 找不到主程序 $srcExe" -ForegroundColor Red
    exit 1
}

# Detect if VB-Cable driver is already installed and renamed -> enables fast no-UAC upgrade
$driverPresent = $null -ne (Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -match 'VB-Audio Virtual Cable|CABLE Input|Xiaomi Sound 2 Max' })

$alreadyRenamed = $false
$rkCheck = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($renderBase)
if ($rkCheck) {
    foreach ($guid in $rkCheck.GetSubKeyNames()) {
        $p = $rkCheck.OpenSubKey("$guid\Properties")
        if ($p) {
            $desc = $p.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2")
            $p.Close()
            if ($desc -and ($desc -match "Xiaomi Sound 2 Max")) {
                $alreadyRenamed = $true
                break
            }
        }
    }
    $rkCheck.Close()
}

$isUpgrade = ($driverPresent -and $alreadyRenamed)
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

# Only elevate via UAC when driver install or HKLM endpoint rename is actually required
if ((-not $isUpgrade) -and (-not $isAdmin)) {
    $argsList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -InstallDir `"$InstallDir`""
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList -PassThru -Wait
    exit $p.ExitCode
}

Write-Host "=================================================" -ForegroundColor Cyan
if ($isUpgrade) {
    Write-Host "  Xiaomi Sound 2 Max (AirPlay 2) 快速升级程序" -ForegroundColor Cyan
} else {
    Write-Host "  Xiaomi Sound 2 Max (AirPlay 2) 虚拟声卡安装程序" -ForegroundColor Cyan
}
Write-Host "=================================================" -ForegroundColor Cyan

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class AudioDefaultHelper {
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject {}

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice {
        int NotImpl1();
        int NotImpl2();
        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient {}

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig {
        int GetMixFormat(); int GetDeviceFormat(); int ResetDeviceFormat(); int SetDeviceFormat();
        int GetProcessingPeriod(); int SetProcessingPeriod(); int GetShareMode(); int SetShareMode();
        int GetPropertyValue(); int SetPropertyValue();
        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int role);
        [PreserveSig]
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
    }

    public static void HideEndpoint(string id) {
        if (string.IsNullOrEmpty(id)) return;
        try {
            var pc = (IPolicyConfig)(new PolicyConfigClient());
            pc.SetEndpointVisibility(id, 0);
        } catch {}
    }

    public static string GetDefaultId(int dataFlow) {
        try {
            var en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
            IMMDevice dev;
            if (en.GetDefaultAudioEndpoint(dataFlow, 0, out dev) == 0 && dev != null) {
                string id;
                if (dev.GetId(out id) == 0) return id;
            }
        } catch {}
        return null;
    }

    public static void SetDefaultId(string id) {
        if (string.IsNullOrEmpty(id)) return;
        try {
            var pc = (IPolicyConfig)(new PolicyConfigClient());
            pc.SetDefaultEndpoint(id, 0);
            pc.SetDefaultEndpoint(id, 1);
            pc.SetDefaultEndpoint(id, 2);
        } catch {}
    }
}
"@

function Hide-RedundantCable16 {
    $rk16 = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($renderBase)
    if ($rk16) {
        foreach ($guid in $rk16.GetSubKeyNames()) {
            $p16 = $rk16.OpenSubKey("$guid\Properties")
            if ($p16) {
                $d16 = $p16.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2")
                $p16.Close()
                if ($d16 -and ($d16 -match "CABLE In 16")) {
                    $epId = "{0.0.0.00000000}." + $guid.ToLowerInvariant()
                    [AudioDefaultHelper]::HideEndpoint($epId)
                }
            }
        }
        $rk16.Close()
    }
}

# 1. Stop any running old Sound2Max.exe so the binary can be overwritten cleanly
if (-not $SkipStopRunning) {
    $stoppedAny = $false
    foreach ($proc in (Get-Process -Name "Sound2Max" -ErrorAction SilentlyContinue)) {
        Write-Host "[1/4] 停止正在运行的旧版本 (PID $($proc.Id))..."
        try { $proc.Kill(); $proc.WaitForExit(3000) | Out-Null } catch {}
        $stoppedAny = $true
    }
    if ($stoppedAny) { Start-Sleep -Milliseconds 400 }
}

# 2. Copy updated executable & uninstall helper (preserves existing config.json!)
Write-Host "[1/4] 更新程序文件到 $InstallDir ..."
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Force $srcExe (Join-Path $InstallDir "Sound2Max.exe")
if (Test-Path (Join-Path $pkgRoot "scripts\uninstall.ps1")) {
    New-Item -ItemType Directory -Force -Path (Join-Path $InstallDir "scripts") | Out-Null
    Copy-Item -Force (Join-Path $pkgRoot "scripts\uninstall.ps1") (Join-Path $InstallDir "scripts\uninstall.ps1")
}
if ((-not $isUpgrade) -and (Test-Path $srcDriverDir)) {
    $dstDriver = Join-Path $InstallDir "driver\vbcable"
    New-Item -ItemType Directory -Force -Path (Join-Path $InstallDir "driver") | Out-Null
    Copy-Item -Recurse -Force $srcDriverDir $dstDriver
}

if (-not $isUpgrade) {
    $prevRenderId = [AudioDefaultHelper]::GetDefaultId(0)
    $prevCaptureId = [AudioDefaultHelper]::GetDefaultId(1)

    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class PrivHelper {
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr h, int acc, out IntPtr phtok);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string host, string name, out long pluid);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr htok, bool disall, ref TokPriv1Luid newst, int len, IntPtr prev, IntPtr relen);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TokPriv1Luid { public int Count; public long Luid; public int Attr; }

    public static void Enable(string priv) {
        IntPtr htok;
        if (!OpenProcessToken(GetCurrentProcess(), 0x20 | 0x08, out htok)) return;
        TokPriv1Luid tp = new TokPriv1Luid { Count = 1, Attr = 2 };
        if (LookupPrivilegeValue(null, priv, out tp.Luid)) {
            AdjustTokenPrivileges(htok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
"@

    if (-not $driverPresent) {
        if (-not (Test-Path $setupExe)) {
            Write-Host "错误: 找不到虚拟声卡驱动安装包 $setupExe" -ForegroundColor Red
            exit 1
        }
        Write-Host "[2/4] 正在安装虚拟声卡驱动 (VB-Audio Virtual Cable, WHQL 签名)..."
        $proc = Start-Process -FilePath $setupExe -ArgumentList "-i -h" -WorkingDirectory $srcDriverDir -PassThru -Wait
        Write-Host "      驱动安装程序已返回 (ExitCode=$($proc.ExitCode))"
    } else {
        Write-Host "[2/4] 检测到虚拟声卡驱动已安装，跳过重复安装。"
    }

    Write-Host "[3/4] 正在配置输出设备名称为 Xiaomi Sound 2 Max (AirPlay 2)..."
    $targetSubKey = $null
    for ($i = 0; $i -lt 40; $i++) {
        $renderKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($renderBase)
        if ($renderKey) {
            foreach ($guid in $renderKey.GetSubKeyNames()) {
                $props = $renderKey.OpenSubKey("$guid\Properties")
                if ($props) {
                    $iface = $props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6")
                    $desc  = $props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2")
                    $props.Close()
                    if (($iface -and ($iface -match "VB-Audio Virtual Cable|AirPlay 2")) -and ($desc -and ($desc -match "CABLE Input|Xiaomi Sound 2 Max"))) {
                        $targetSubKey = "$renderBase\$guid\Properties"
                        break
                    }
                }
            }
            $renderKey.Close()
        }
        if ($targetSubKey) { break }
        Start-Sleep -Milliseconds 500
    }

    if ($targetSubKey) {
        try {
            [PrivHelper]::Enable("SeTakeOwnershipPrivilege")
            [PrivHelper]::Enable("SeRestorePrivilege")
            [PrivHelper]::Enable("SeBackupPrivilege")

            $adminSid = New-Object System.Security.Principal.SecurityIdentifier("S-1-5-32-544")
            $rkOwner = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey(
                $targetSubKey,
                [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
                [System.Security.AccessControl.RegistryRights]::TakeOwnership
            )
            $acl = $rkOwner.GetAccessControl([System.Security.AccessControl.AccessControlSections]::None)
            $acl.SetOwner($adminSid)
            $rkOwner.SetAccessControl($acl)
            $rkOwner.Close()

            $rkAcl = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey(
                $targetSubKey,
                [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
                [System.Security.AccessControl.RegistryRights]::ChangePermissions
            )
            $acl2 = $rkAcl.GetAccessControl()
            $rule = New-Object System.Security.AccessControl.RegistryAccessRule(
                $adminSid,
                [System.Security.AccessControl.RegistryRights]::FullControl,
                [System.Security.AccessControl.InheritanceFlags]::ContainerInherit,
                [System.Security.AccessControl.PropagationFlags]::None,
                [System.Security.AccessControl.AccessControlType]::Allow
            )
            $acl2.SetAccessRule($rule)
            $rkAcl.SetAccessControl($acl2)
            $rkAcl.Close()

            $rkWrite = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($targetSubKey, $true)
            $rkWrite.SetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2", "Xiaomi Sound 2 Max", [Microsoft.Win32.RegistryValueKind]::String)
            $rkWrite.SetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6", "AirPlay 2", [Microsoft.Win32.RegistryValueKind]::String)
            $rkWrite.Close()
            Write-Host "      已重命名为: Xiaomi Sound 2 Max (AirPlay 2)" -ForegroundColor Green
        } catch {
            Write-Host "      提示: 未能自动重命名设备（仍可直接使用 CABLE Input）: $_" -ForegroundColor Yellow
        }
    }

    Hide-RedundantCable16

    Start-Sleep -Milliseconds 600
    if ($prevCaptureId) { [AudioDefaultHelper]::SetDefaultId($prevCaptureId) }
    if ($prevRenderId)  { [AudioDefaultHelper]::SetDefaultId($prevRenderId) }
} else {
    Write-Host "[2/4] 虚拟声卡驱动已就绪，跳过重装（已保留原有配置）。" -ForegroundColor Green
    Write-Host "[3/4] 清理多余端点 (CABLE In 16ch)..."
    Hide-RedundantCable16
}

# 4. Update Start Menu shortcut & migrate autostart cleanly to HKCU\...\Run\Sound2Max
Write-Host "[4/4] 正在更新快捷方式与自启配置..."
$installedExe = Join-Path $InstallDir "Sound2Max.exe"
$wsh = New-Object -ComObject WScript.Shell
$startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$smLnk = $wsh.CreateShortcut((Join-Path $startMenuDir "Xiaomi Sound 2 Max.lnk"))
$smLnk.TargetPath = $installedExe
$smLnk.Arguments = "--tray"
$smLnk.WorkingDirectory = $InstallDir
$smLnk.Description = "Xiaomi Sound 2 Max AirPlay 2 虚拟声卡转发"
$smLnk.Save()

$runPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$legacyLnk = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup\Xiaomi Sound 2 Max Audio Bridge.lnk"
$hadLegacyLnk = Test-Path $legacyLnk
$hasRunKey = $null -ne (Get-ItemProperty -Path $runPath -Name "Sound2Max" -ErrorAction SilentlyContinue)

if ($hadLegacyLnk) {
    Remove-Item -Force -ErrorAction SilentlyContinue $legacyLnk
}

# Fresh install enables autostart by default; upgrade preserves existing ON/OFF choice
if ((-not $isUpgrade) -or $hadLegacyLnk -or $hasRunKey) {
    Set-ItemProperty -Path $runPath -Name "Sound2Max" -Value "`"$installedExe`" --tray"
}

Write-Host ""
if ($isUpgrade) {
    Write-Host "升级完成！已保留原有音量/配置并迁移到新版。" -ForegroundColor Green
} else {
    Write-Host "安装完成！" -ForegroundColor Green
    Write-Host "1) 系统托盘即将启动音箱图标（左/右键打开实时控制面板）"
    Write-Host "2) 在系统声音输出列表中选择 [Xiaomi Sound 2 Max (AirPlay 2)] 即可无线输出"
}
