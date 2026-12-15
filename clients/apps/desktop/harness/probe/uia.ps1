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

# The run found nothing in the picker on the runner (docs/m5-plan.md, "CI koşucusundaki yoklama"): the search above
# looked only at the shell's own top-level window, in UI Automation's control view, by three control types. WebView2's
# picker and its permission question are windows of WebView2's browser process (msedgewebview2.exe, a child of the
# shell), owned by the shell's window; Chromium builds their accessibility tree on the first request and may expose an
# entry or a switch under another control type. So the search below takes every top-level window of the shell and of
# the WebView2 processes under it, walks the raw view, asks again after a pause, and matches by pattern as well as by
# type; whatever it finds or not, it prints the tree it saw (bounded), so the next run can be read without guessing.

# The shell and every process under it (WebView2's browser, renderer and utility processes).
function Get-ProcessTree([int] $rootPid) {
    $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Select-Object ProcessId, ParentProcessId)
    $ids = New-Object System.Collections.Generic.HashSet[int]
    [void]$ids.Add($rootPid)
    $grew = $true
    while ($grew) {
        $grew = $false
        foreach ($p in $all) { if ($ids.Contains([int]$p.ParentProcessId) -and $ids.Add([int]$p.ProcessId)) { $grew = $true } }
    }
    return $ids
}

# Top-level windows of those processes (the desktop's children; an owned dialog is one too).
function Get-TreeWindows([int] $rootPid) {
    $ids = Get-ProcessTree $rootPid
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    $found = @()
    $child = $walker.GetFirstChild([System.Windows.Automation.AutomationElement]::RootElement)
    while ($null -ne $child) {
        try { if ($ids.Contains([int]$child.Current.ProcessId)) { $found += $child } } catch { }
        $child = $walker.GetNextSibling($child)
    }
    return $found
}

function Get-Patterns([System.Windows.Automation.AutomationElement] $e) {
    $names = @()
    try {
        foreach ($p in $e.GetSupportedPatterns()) {
            $short = $p.ProgrammaticName -replace 'PatternIdentifiers.Pattern', ''
            if ($short -eq 'Toggle') {
                $state = try { $e.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState } catch { '?' }
                $short = "Toggle=$state"
            }
            $names += $short
        }
    } catch { }
    return ($names -join ',')
}

# Every element under $root in the raw view, depth first, at most $max (with its depth).
function Get-RawTree([System.Windows.Automation.AutomationElement] $root, [int] $max = 400, [int] $maxDepth = 14) {
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    $list = New-Object System.Collections.ArrayList
    $stack = New-Object System.Collections.Stack
    $stack.Push(@($root, 0))
    while ($stack.Count -gt 0 -and $list.Count -lt $max) {
        $item = $stack.Pop()
        $e = $item[0]; $d = $item[1]
        [void]$list.Add(@($e, $d))
        if ($d -ge $maxDepth) { continue }
        $kids = @()
        try { $k = $walker.GetFirstChild($e); while ($null -ne $k) { $kids += $k; $k = $walker.GetNextSibling($k) } } catch { }
        for ($i = $kids.Count - 1; $i -ge 0; $i--) { $stack.Push(@($kids[$i], ($d + 1))) }
    }
    return $list
}

function Describe([System.Windows.Automation.AutomationElement] $e) {
    try {
        $c = $e.Current
        return "$($c.ControlType.ProgrammaticName -replace 'ControlType.', '') | $($c.LocalizedControlType) | $($c.ClassName) | $($c.Name) | id=$($c.AutomationId) | $(Get-Patterns $e)"
    } catch { return 'unreadable' }
}

# Elements of the WebView2 windows of the shell that match $test, read twice if the first read is thin.
function Find-InTree([int] $rootPid, [scriptblock] $test) {
    $hits = @()
    foreach ($w in (Get-TreeWindows $rootPid)) {
        foreach ($pair in (Get-RawTree $w)) { if (& $test $pair[0]) { $hits += $pair[0] } }
    }
    return $hits
}

function Is-Type([System.Windows.Automation.AutomationElement] $e, [string[]] $types) {
    try { return $types -contains ($e.Current.ControlType.ProgrammaticName -replace 'ControlType.', '') } catch { return $false }
}

function Has-Pattern([System.Windows.Automation.AutomationElement] $e, [System.Windows.Automation.AutomationPattern] $pattern) {
    try { return @($e.GetSupportedPatterns()) -contains $pattern } catch { return $false }
}

function Invoke-Element([System.Windows.Automation.AutomationElement] $e) {
    if (Has-Pattern $e ([System.Windows.Automation.InvokePattern]::Pattern)) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); return 'invoke' }
    if (Has-Pattern $e ([System.Windows.Automation.SelectionItemPattern]::Pattern)) { $e.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); return 'select' }
    if (Has-Pattern $e ([System.Windows.Automation.TogglePattern]::Pattern)) { $e.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle(); return 'toggle' }
    try { $e.GetCurrentPattern([System.Windows.Automation.LegacyIAccessiblePattern]::Pattern).DoDefaultAction(); return 'default-action' } catch { }
    return 'none'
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
            if ($null -eq $button -and $ShellPid -gt 0) {
                # Not in the control view of the desktop: the raw view of the shell's and WebView2's own windows.
                $hits = @(Find-InTree $ShellPid { param($e) (Is-Type $e @('Button')) -and $e.Current.Name -eq $Name })
                if ($hits.Count -gt 0) { $button = $hits[0]; Say 'button-found-in' 'webview2-raw-view' }
                else { foreach ($w in (Get-TreeWindows $ShellPid)) { foreach ($pair in (Get-RawTree $w 120)) { Say 'press-node' ("$($pair[1]) " + (Describe $pair[0])) } } }
            }
            Say 'button-found' ($null -ne $button)
            if ($null -ne $button -and -not (Has-Pattern $button ([System.Windows.Automation.InvokePattern]::Pattern))) {
                Say 'button-process' ((Get-Process -Id $button.Current.ProcessId -ErrorAction SilentlyContinue).ProcessName)
                Say 'button-invoked' (Invoke-Element $button)
                $button = $null
            }
            if ($null -ne $button) {
                $owner = Get-Process -Id $button.Current.ProcessId -ErrorAction SilentlyContinue
                Say 'button-process' ($owner.ProcessName)
                $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Say 'button-invoked' 'true'
            }
        }
        'picker' {
            # WebView2's "choose what to share" dialog (a window of WebView2's browser process, owned by the shell's
            # window): every window of the shell's process tree, its raw tree, then its tabs, source entries, switches
            # and buttons; then the entry named $Pick (the shell's own window) is selected and shared.
            Add-Uia
            $deadline = (Get-Date).AddSeconds($TimeoutSec)
            $windows = @()
            # A visible window of a WebView2 process (the dialog), not the shell's own (which hosts the page).
            $dialogs = { param($list) @($list | Where-Object { try { $_.Current.ProcessId -ne $ShellPid -and -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Width -gt 0 } catch { $false } }) }
            while ((Get-Date) -lt $deadline) {
                $windows = @(Get-TreeWindows $ShellPid)
                if ((& $dialogs $windows).Count -gt 0) { break }
                Start-Sleep -Milliseconds 500
            }
            Say 'shell-window' (@($windows | Where-Object { $_.Current.ProcessId -eq $ShellPid }).Count -gt 0)
            foreach ($w in $windows) {
                $c = $w.Current
                $owner = (Get-Process -Id $c.ProcessId -ErrorAction SilentlyContinue).ProcessName
                Say 'picker-window' "$owner | $($c.ClassName) | $($c.Name) | offscreen=$($c.IsOffscreen) | $($c.BoundingRectangle)"
            }
            # Chromium builds the tree when it is first asked: a thin first read is read again after a pause.
            # The dialog's tree only (the shell's own window holds the page: its tree is the page's, not the picker's). When
            # no dialog came, the shell's window is read for printing only, bounded: nothing of it is chosen or invoked.
            $nodes = @()
            $fromDialog = $false
            foreach ($attempt in 1, 2, 3) {
                $nodes = @()
                $read = & $dialogs $windows
                $fromDialog = $read.Count -gt 0
                $limit = 400
                if (-not $fromDialog) { $read = @($windows | Where-Object { $_.Current.ProcessId -eq $ShellPid }); $limit = 150 }
                foreach ($w in $read) { foreach ($pair in (Get-RawTree $w $limit)) { $nodes += , $pair } }
                if ($fromDialog -and $nodes.Count -ge 10) { break }
                Start-Sleep -Milliseconds 1500
                $windows = @(Get-TreeWindows $ShellPid)
            }
            Say 'picker-dialog-found' $fromDialog
            Say 'picker-node-count' $nodes.Count
            foreach ($pair in $nodes) { Say $(if ($fromDialog) { 'picker-node' } else { 'picker-shell-node' }) ("$($pair[1]) " + (Describe $pair[0])) }
            $elements = @()
            if ($fromDialog) { $elements = @($nodes | ForEach-Object { $_[0] }) }
            $tabs = @($elements | Where-Object { Is-Type $_ @('TabItem') })
            Say 'picker-tabs' (($tabs | ForEach-Object { $_.Current.Name }) -join ' | ')
            $entryOf = { param($e) (Is-Type $e @('ListItem', 'DataItem', 'TreeItem')) -or ((Is-Type $e @('Button', 'Custom', 'Image')) -and (Has-Pattern $e ([System.Windows.Automation.SelectionItemPattern]::Pattern))) }
            $toggleOf = { param($e) Has-Pattern $e ([System.Windows.Automation.TogglePattern]::Pattern) }
            # The dialog's elements now (read afresh: Chromium may rebuild nodes after a selection); never the shell's own
            # window, whose tree is the page's: with no dialog the read is empty and says so.
            $read = {
                param([string] $label)
                $now = @()
                $in = & $dialogs (Get-TreeWindows $ShellPid)
                if ($in.Count -eq 0) { Say "picker-no-dialog[$label]" 'true' }
                foreach ($w in $in) { foreach ($pair in (Get-RawTree $w)) { $now += $pair[0] } }
                Say "picker-entries[$label]" ((@($now | Where-Object { & $entryOf $_ }) | ForEach-Object { $_.Current.Name }) -join ' | ')
                Say "picker-switches[$label]" ((@($now | Where-Object { & $toggleOf $_ }) | ForEach-Object {
                            $state = try { $_.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState } catch { '?' }
                            "$($_.Current.Name)=$state" }) -join ' | ')
                return $now
            }
            if ($tabs.Count -eq 0) { [void](& $read 'no-tabs') }
            foreach ($tab in $tabs) {
                $how = Invoke-Element $tab
                Start-Sleep -Milliseconds 1500
                [void](& $read "$($tab.Current.Name) ($how)")
            }
            $buttons = @($elements | Where-Object { Is-Type $_ @('Button') })
            Say 'picker-buttons' (($buttons | ForEach-Object { $_.Current.Name } | Select-Object -First 30) -join ' | ')
            if ($Pick -ne '') {
                $windowTab = $tabs | Where-Object { $_.Current.Name -match 'Window|Pencere' } | Select-Object -First 1
                if ($null -ne $windowTab) { [void](Invoke-Element $windowTab); Start-Sleep -Milliseconds 1500 }
                $now = & $read 'before-pick'
                $entry = @($now | Where-Object { (& $entryOf $_) -and $_.Current.Name -like "*$Pick*" }) | Select-Object -First 1
                if ($null -eq $entry) { $entry = @($now | Where-Object { $_.Current.Name -like "*$Pick*" }) | Select-Object -First 1 }
                Say 'picker-own-window-listed' ($null -ne $entry)
                if ($null -ne $entry) {
                    Say 'picker-own-window-element' (Describe $entry)
                    Say 'picker-own-window-chosen' (Invoke-Element $entry)
                    Start-Sleep -Milliseconds 500
                    # Read again: the Share button may be a new or newly enabled node after the choice.
                    $now = & $read 'after-pick'
                    $share = @($now | Where-Object { (Is-Type $_ @('Button')) -and $_.Current.Name -match '^(Share|Paylaş)$' }) | Select-Object -First 1
                    Say 'picker-share-button' ($null -ne $share)
                    if ($null -ne $share) { Say 'picker-shared' (Invoke-Element $share) }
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
