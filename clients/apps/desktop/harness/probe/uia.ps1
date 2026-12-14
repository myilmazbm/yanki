<#
.SYNOPSIS
    The desktop media probe's hands on a CI runner (docs/spike-shell-media.md, part B): facts about the session, the
    registration a toast of an unpackaged application needs (made for the run and removed after it), a button pressed
    through UI Automation, and WebView2's screen picker read and answered through UI Automation.

.DESCRIPTION
    Run by harness/probe/media-probe.ts with Windows PowerShell 5.1 on a GitHub-hosted Windows runner only. Never on a
    person's machine: it writes a Start-menu shortcut and a key under HKCU\Software\Classes (removed by -Unregister) and
    presses buttons. Every mode prints lines "PROBE <name>: <value>" and exits 0 whatever it finds. It reads no secret and
    writes nothing outside the runner's own profile.

.PARAMETER Mode
    facts | register-shortcut | register-key | unregister | press | picker
#>
param(
    [Parameter(Mandatory)] [string] $Mode,
    [string] $Exe = '',
    [string] $Aumid = 'Yanki.Desktop',
    [string] $Name = '',
    [int] $ShellPid = 0,
    [string] $Pick = '',
    [int] $TimeoutSec = 20
)

$ErrorActionPreference = 'Continue'
function Say([string] $name, $value) { [Console]::Out.WriteLine("PROBE ${name}: $value") }

# Registry writes, a real toast, pressed buttons and a picker that captures every window: a GitHub-hosted runner only.
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    Say 'refused' 'not a GitHub-hosted runner; nothing done'
    exit 0
}

$shortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Yanki Media Probe.lnk'
$appKey = "HKCU:\Software\Classes\AppUserModelId\$Aumid"
$settingsKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\$Aumid"

function Add-Interop {
    if ('ProbeLink' -as [type]) { return }
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
[ComImport, Guid("00021401-0000-0000-C000-000000000046")] class CShellLink {}
[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
interface IShellLinkW {
  void GetPath(IntPtr a, int b, IntPtr c, int d); void GetIDList(out IntPtr p); void SetIDList(IntPtr p);
  void GetDescription(IntPtr a, int b); void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string s);
  void GetWorkingDirectory(IntPtr a, int b); void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string s);
  void GetArguments(IntPtr a, int b); void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string s);
  void GetHotkey(out short h); void SetHotkey(short h); void GetShowCmd(out int c); void SetShowCmd(int c);
  void GetIconLocation(IntPtr a, int b, out int c); void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string s, int i);
  void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, int r); void Resolve(IntPtr h, int f);
  void SetPath([MarshalAs(UnmanagedType.LPWStr)] string s);
}
[StructLayout(LayoutKind.Sequential, Pack = 4)] public struct PKEY { public Guid fmtid; public uint pid; }
[StructLayout(LayoutKind.Sequential)] public struct PV { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public int pad; }
[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
interface IPropertyStore {
  void GetCount(out uint c); void GetAt(uint i, out PKEY k); void GetValue(ref PKEY k, out PV v);
  void SetValue(ref PKEY k, ref PV v); void Commit();
}
public static class ProbeLink {
  public static void Create(string path, string target, string aumid) {
    var link = (IShellLinkW)new CShellLink();
    link.SetPath(target);
    var store = (IPropertyStore)link;
    var key = new PKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
    var v = new PV { vt = 31, p = Marshal.StringToCoTaskMemUni(aumid) };
    store.SetValue(ref key, ref v);
    store.Commit();
    ((IPersistFile)link).Save(path, true);
    Marshal.FreeCoTaskMem(v.p);
  }
}
"@
}

function Unregister {
    Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $appKey -Recurse -Force -ErrorAction SilentlyContinue
    # Windows writes the application's notification settings at its first toast; the probe leaves none behind.
    Remove-Item -LiteralPath $settingsKey -Recurse -Force -ErrorAction SilentlyContinue
    Say 'unregistered' ("shortcut=$(Test-Path -LiteralPath $shortcut) key=$(Test-Path -LiteralPath $appKey) settings=$(Test-Path -LiteralPath $settingsKey)")
}

function Add-Uia {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
}

function Find-All([System.Windows.Automation.AutomationElement] $root, [System.Windows.Automation.ControlType] $type) {
    $cond = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $type)
    return @($root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond))
}

try {
    switch ($Mode) {
        'facts' {
            Say 'os' ((Get-CimInstance Win32_OperatingSystem).Caption + ' ' + [Environment]::OSVersion.Version)
            Say 'user-interactive' ([Environment]::UserInteractive)
            Say 'session-id' ((Get-Process -Id $PID).SessionId)
            Say 'explorer-running' ([bool](Get-Process explorer -ErrorAction SilentlyContinue))
            Say 'shell-experience-host' ([bool](Get-Process ShellExperienceHost -ErrorAction SilentlyContinue))
            $push = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\PushNotifications' -ErrorAction SilentlyContinue
            Say 'toast-enabled-value' ($(if ($null -eq $push -or $null -eq $push.ToastEnabled) { 'absent' } else { $push.ToastEnabled }))
            $policy = Get-ItemProperty 'HKCU:\Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications' -ErrorAction SilentlyContinue
            Say 'toast-policy-value' ($(if ($null -eq $policy -or $null -eq $policy.NoToastApplicationNotification) { 'absent' } else { $policy.NoToastApplicationNotification }))
            $webview = Get-ChildItem 'C:\Program Files (x86)\Microsoft\EdgeWebView\Application' -Directory -ErrorAction SilentlyContinue | Where-Object Name -match '^\d' | Select-Object -Last 1
            Say 'webview2-runtime' ($webview.Name)
        }
        'register-shortcut' {
            Add-Interop
            [ProbeLink]::Create($shortcut, $Exe, $Aumid)
            Say 'registered' "shortcut aumid=$Aumid"
        }
        'register-key' {
            New-Item -Path $appKey -Force | Out-Null
            New-ItemProperty -Path $appKey -Name DisplayName -Value 'Yanki probe' -PropertyType ExpandString -Force | Out-Null
            Say 'registered' "AppUserModelId key aumid=$Aumid"
        }
        'unregister' { Unregister }
        'press' {
            # A button with this exact name anywhere on the desktop (a toast lives in a window of the shell's
            # notification host): found, then invoked.
            Add-Uia
            $root = [System.Windows.Automation.AutomationElement]::RootElement
            $cond = New-Object System.Windows.Automation.AndCondition @(
                (New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::NameProperty, $Name)),
                (New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))
            $deadline = (Get-Date).AddSeconds($TimeoutSec)
            $button = $null
            while ($null -eq $button -and (Get-Date) -lt $deadline) {
                $button = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
                if ($null -eq $button) { Start-Sleep -Milliseconds 500 }
            }
            Say 'button-found' ($null -ne $button)
            if ($null -ne $button) {
                $owner = Get-Process -Id $button.Current.ProcessId -ErrorAction SilentlyContinue
                Say 'button-process' ($owner.ProcessName)
                $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Say 'button-invoked' 'true'
            }
        }
        'picker' {
            # WebView2's "choose what to share" dialog inside the shell's window: every tab, list entry, check box and
            # button by name; then the entry named $Pick (the shell's own window) is selected and shared.
            Add-Uia
            $deadline = (Get-Date).AddSeconds($TimeoutSec)
            $win = $null
            $root = [System.Windows.Automation.AutomationElement]::RootElement
            while ($null -eq $win -and (Get-Date) -lt $deadline) {
                $cond = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ShellPid)
                $win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
                if ($null -eq $win) { Start-Sleep -Milliseconds 500 }
            }
            Say 'shell-window' ($null -ne $win)
            if ($null -eq $win) { break }
            $tabs = @()
            while ((Get-Date) -lt $deadline) {
                $tabs = Find-All $root ([System.Windows.Automation.ControlType]::TabItem)
                if ($tabs.Count -gt 0) { break }
                Start-Sleep -Milliseconds 500
            }
            Say 'picker-tabs' (($tabs | ForEach-Object { $_.Current.Name }) -join ' | ')
            foreach ($tab in $tabs) {
                try { $tab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() } catch { }
                Start-Sleep -Milliseconds 1500
                $items = Find-All $root ([System.Windows.Automation.ControlType]::ListItem)
                # Window titles of the runner's own programs only (a throw-away machine with nobody's work on it).
                Say "picker-entries[$($tab.Current.Name)]" (($items | ForEach-Object { $_.Current.Name }) -join ' | ')
                $boxes = Find-All $root ([System.Windows.Automation.ControlType]::CheckBox)
                Say "picker-checkboxes[$($tab.Current.Name)]" (($boxes | ForEach-Object {
                            $state = try { $_.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState } catch { '?' }
                            "$($_.Current.Name)=$state" }) -join ' | ')
            }
            $buttons = Find-All $root ([System.Windows.Automation.ControlType]::Button)
            Say 'picker-buttons' (($buttons | Where-Object { $_.Current.ProcessId -ne 0 } | ForEach-Object { $_.Current.Name } | Select-Object -First 30) -join ' | ')
            if ($Pick -ne '') {
                $windowTab = $tabs | Where-Object { $_.Current.Name -match 'Window|Pencere' } | Select-Object -First 1
                if ($null -ne $windowTab) { $windowTab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 1500 }
                $entry = Find-All $root ([System.Windows.Automation.ControlType]::ListItem) | Where-Object { $_.Current.Name -like "*$Pick*" } | Select-Object -First 1
                Say 'picker-own-window-listed' ($null -ne $entry)
                if ($null -ne $entry) {
                    $entry.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                    Start-Sleep -Milliseconds 500
                    $share = Find-All $root ([System.Windows.Automation.ControlType]::Button) | Where-Object { $_.Current.Name -match '^(Share|Paylaş)$' } | Select-Object -First 1
                    Say 'picker-share-button' ($null -ne $share)
                    if ($null -ne $share) { $share.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Say 'picker-shared' 'true' }
                }
            }
        }
        default { Say 'unknown-mode' $Mode }
    }
}
catch {
    Say 'error' ($_.Exception.GetType().Name + ': ' + $_.Exception.Message)
}
exit 0
