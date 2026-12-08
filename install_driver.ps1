#Requires -Version 5.1
<#
.SYNOPSIS
    Install WHQL-signed VB-Audio Virtual Cable and rename its playback endpoint to "Xiaomi Sound 2 Max (AirPlay 2)".
#>
$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# Self-elevate with UAC if not already Administrator
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argsList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList -Wait
    exit $LASTEXITCODE
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$setupExe = Join-Path $scriptDir "driver\vbcable\VBCABLE_Setup_x64.exe"
$logFile = Join-Path $scriptDir "install_driver.log"

function Write-Log($msg) {
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $msg"
    Write-Host $line
    Add-Content -Path $logFile -Value $line -Encoding UTF8
}

# Helper C# COM wrapper to read/restore default Windows Audio endpoints so installing VB-Cable won't hijack user's mic/speakers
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
            pc.SetDefaultEndpoint(id, 0); // eConsole
            pc.SetDefaultEndpoint(id, 1); // eMultimedia
            pc.SetDefaultEndpoint(id, 2); // eCommunications
        } catch {}
    }
}
"@

# Enable SeTakeOwnershipPrivilege & SeRestorePrivilege for renaming the MMDevices registry entry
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

Write-Log "=== Starting VB-Audio Virtual Cable installation for Xiaomi Sound 2 Max ==="

$prevRenderId = [AudioDefaultHelper]::GetDefaultId(0)
$prevCaptureId = [AudioDefaultHelper]::GetDefaultId(1)
Write-Log "Previous default Render: $prevRenderId"
Write-Log "Previous default Capture: $prevCaptureId"

# Check if VB-Cable is already installed
$existing = Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -match 'VB-Audio Virtual Cable|CABLE Input|Xiaomi Sound 2 Max' }

if (-not $existing) {
    if (-not (Test-Path $setupExe)) {
        Write-Log "ERROR: Setup executable not found at $setupExe"
        exit 1
    }
    Write-Log "Installing WHQL-signed VB-Audio Virtual Cable via VBCABLE_Setup_x64.exe -i -h ..."
    $proc = Start-Process -FilePath $setupExe -ArgumentList "-i -h" -WorkingDirectory (Split-Path $setupExe) -PassThru -Wait
    Write-Log "Installer exited with code: $($proc.ExitCode)"
} else {
    Write-Log "VB-Audio Virtual Cable already present, skipping driver install."
}

# Wait up to 20s for VB-Audio Render endpoint to appear in MMDevices
$renderBase = "SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render"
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
    Write-Log "Found VB-Cable playback endpoint registry key: HKLM:\$targetSubKey"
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
        Write-Log "Renamed playback endpoint to: Xiaomi Sound 2 Max (AirPlay 2)"
    } catch {
        Write-Log "WARNING: Could not rename endpoint automatically: $_"
    }
} else {
    Write-Log "WARNING: VB-Cable Render endpoint not yet visible in MMDevices (a reboot may be needed)."
}

# Hide redundant "CABLE In 16ch (VB-Audio Virtual Cable)" endpoint so output menu stays clean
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
                Write-Log "Disabled redundant endpoint: $d16 ($epId)"
            }
        }
    }
    $rk16.Close()
}

# Restore user's previous default Playback and Recording devices so mic/headphones aren't unexpectedly switched
Start-Sleep -Milliseconds 800
if ($prevCaptureId) {
    [AudioDefaultHelper]::SetDefaultId($prevCaptureId)
    Write-Log "Restored previous default Capture device: $prevCaptureId"
}
if ($prevRenderId) {
    [AudioDefaultHelper]::SetDefaultId($prevRenderId)
    Write-Log "Restored previous default Render device: $prevRenderId"
}

Write-Log "=== Installation complete ==="
