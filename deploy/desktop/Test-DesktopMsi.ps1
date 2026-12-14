<#
.SYNOPSIS
    Validates a Yanki desktop MSI without installing anything; -Rehearse also installs it for real on a throw-away
    machine.

.DESCRIPTION
    The install-free part never runs msiexec. It opens the package database read-only (WindowsInstaller.Installer COM,
    OpenDatabase mode 0), runs WiX's ICE validation (`wix msi validate`, which works on a temporary copy) and
    extracts the payload with WiX's own decompiler (`wix msi decompile -x`, which reads the embedded cabinet; nothing
    is registered). It asserts:

      * identity: UpgradeCode, ProductVersion equal to the shell's Cargo.toml version, product name, x64;
      * the two kinds of installation: ALLUSERS=2 and MSIINSTALLPERUSER=1 (per user by default, per machine with
        ALLUSERS=1), no custom action that runs elevated (no deferred or non-impersonated type), no reference to a
        system folder, every registry row on a context-redirected root (HKMU -1 or HKCR 0), nothing under a
        policy key or the Run key, no service, no firewall, environment, file-association or COM table;
      * the two kinds share no component: every component exists as <name>User (condition NOT ALLUSERS) and
        <name>Machine (ALLUSERS), with its own id, none of them an id of the construction before 2026-12-08; every
        file, registry row and shortcut is written once by each set, the same in both;
      * the payload: exactly yanki-desktop.exe, LICENSE.txt, THIRD-PARTY-NOTICES.md and
        THIRD-PARTY-NOTICES-rust-std.html (the building toolchain's notices for the Rust standard library) under
        ProgramFiles64Folder\Yanki\Desktop, once per set and the same bytes in both; the extracted binary is the
        product build (none of the test build's switches), its version is the package's, and its Authenticode state
        is printed (-RequireSignature makes a signature by -ExpectedSigner mandatory, for the binary and the package);
      * what the shell reads: SOFTWARE\Yanki\Desktop InstallDir = [INSTALLDIR]; ServerUrl = [SERVER_URL] in a
        component that exists only when SERVER_URL is set, kept from the previous install of the same kind when an
        install is not given SERVER_URL; the yanki:// handler with exactly the values of links.rs (registration),
        deleted as a whole at uninstall; the Start-menu shortcut to the binary with System.AppUserModel.ID =
        Yanki.Desktop (seams.rs AUMID);
      * WebView2: launch condition on the runtime's pv value (machine runtime for a per-machine installation, either
        for a per-user one), message in Turkish and English;
      * upgrades: the old version is removed inside the transaction (RemoveExistingProducts right after
        InstallInitialize), a newer installed version stops the install (WIX_DOWNGRADE_DETECTED launch condition);
      * the updater's contract: RELAUNCH=1 starts the installed binary with --after-update, type 18 + asyncNoWait,
        immediate, after InstallFinalize, only in a per-user installation, never on uninstall and never as LocalSystem;
        on a failed installation the fatal-error action (sequence -3) starts the binary then installed in INSTALLDIR
        with --after-update, type 34 + asyncNoWait, immediate, under the same conditions and only once INSTALLDIR is
        resolved, in no UI sequence; MSIRMSHUTDOWN=1 is set before InstallValidate for that case only;
      * the policy templates (policy\Yanki.admx and both ADML files): the three values under
        SOFTWARE\Policies\Yanki\Desktop, every string and presentation they name present in both languages.

    -Rehearse (a throw-away machine only: a CI runner or a laboratory VM, elevated, with the WebView2 runtime) then
    installs for real and checks what reading cannot: per user, an older package (-OlderMsiPath) with SERVER_URL; the
    shortcut and its application id as Windows reads them; the yanki:// command; the update to this package with
    `/qn /norestart RELAUNCH=1` while the old version runs (exit 0, the old process gone, the address kept, the new
    binary started with --after-update); a refused downgrade; a repair; uninstall (values, handler, shortcut and
    folder gone, the user's profile data kept); a change of address with REINSTALL=ALL REINSTALLMODE=omus SERVER_URL=...
    (the docs' command; a plain /i of the installed package is maintenance and changes nothing). Then per machine with
    ALLUSERS=1: an update from the older package, values in HKLM, the common shortcut, RELAUNCH=1 starts nothing; then
    the unsupported mix the docs warn about: the older package installed per user beside the newer machine copy, and the
    user copy's update (the newer package with RELAUNCH=1): expected is maintenance of the machine product (the user
    copy stays at the older version, nothing starts). Then removal in both orders, asserted: (1) the user copy removed
    beside the machine copy leaves nothing of itself (HKCU values, yanki:// handler, shortcut, program folder, Windows
    Installer's record, and no component kept "because another client exists" in the uninstall's log) and the machine
    copy whole (values, handler, shortcut as Windows reads it, files, version); (2) the user copy installed again, the
    machine copy removed beside it: nothing of the machine copy is left and the user copy is whole by the same checks;
    then the user copy removed last. The rehearsal stops every process it started and, at its very end (also after a
    failure), removes what the package wrote for a user and is still there, line by line, so that the next step
    starts without the product.

    Every msiexec writes a verbose log (%TEMP%\yanki-desktop-rehearsal-<step>.log). When one ends with a code its step
    did not expect, the rehearsal prints that log's telling lines, bounded (Select-MsiexecLogLine: files in use,
    restarts scheduled, Restart Manager, numbered errors, failed actions, the final code; no command line and no
    property value except Windows Installer's own restart switches). Nothing the script opened holds a package or a
    file of the installation when an msiexec starts: the package database's objects are released where they are used,
    and shortcuts are read by a child PowerShell that has ended (Read-Shortcut).

.PARAMETER MsiPath
    Package to check. Defaults to the newest artifacts\Yanki.Desktop-*.msi.

.PARAMETER WorkDir
    Scratch folder for ICE validation and the extracted payload. Defaults to a new folder under $env:TEMP, removed
    afterwards unless -KeepWorkDir is given.

.PARAMETER KeepWorkDir
    Leave the scratch folder in place.

.PARAMETER RequireSignature
    The binary and the package must carry a valid Authenticode signature by -ExpectedSigner.

.PARAMETER ExpectedSigner
    SHA-1 thumbprint of the expected signing certificate (with -RequireSignature).

.PARAMETER AllowUntrustedRoot
    With -RequireSignature: accept a signature whose chain ends in a root this machine does not trust (test
    certificate). The signer and the hash are still checked.

.PARAMETER Rehearse
    After the checks, install for real (see the description). Needs -AcknowledgeInstall, -OlderMsiPath, an elevated
    session and a machine without any Yanki desktop installation.

.PARAMETER AcknowledgeInstall
    Confirms that this machine may get the desktop application installed and removed, per user and per machine.

.PARAMETER OlderMsiPath
    A package of a lower version (the rehearsal's starting point for the update and the downgrade attempt).

.PARAMETER ServerUrl
    The address the rehearsal installs with. Default https://yanki.corp.example (nothing needs to answer there).

.EXAMPLE
    .\deploy\desktop\Test-DesktopMsi.ps1

.EXAMPLE
    .\deploy\desktop\Test-DesktopMsi.ps1 -Rehearse -AcknowledgeInstall -OlderMsiPath .\old\Yanki.Desktop-0.0.9.msi
    On a CI runner or a throw-away VM only.
#>
# Read by Invoke-Rehearsal from the script scope, which PSScriptAnalyzer cannot follow.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'ServerUrl',
    Justification = 'Read from the script scope by Invoke-Rehearsal.')]
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string] $MsiPath,
    [string] $WorkDir,
    [switch] $KeepWorkDir,
    [switch] $RequireSignature,
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string] $ExpectedSigner,
    [switch] $AllowUntrustedRoot,
    [switch] $Rehearse,
    [switch] $AcknowledgeInstall,
    [string] $OlderMsiPath,
    [ValidatePattern('^https://')]
    [string] $ServerUrl = 'https://yanki.corp.example'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$ShellDir = Join-Path $RepoRoot 'clients\apps\desktop\src-tauri'

$UpgradeCode = '{6E423D71-28D7-4925-B131-F375A45BD205}'
$ProductName = 'Yank' + [char]0x131
$Aumid = 'Yanki.Desktop'
$ExeName = 'yanki-desktop.exe'
$RustStdNotices = 'THIRD-PARTY-NOTICES-rust-std.html'
$ExpectedFiles = @($ExeName, 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md', $RustStdNotices)
$TestBuildMarkers = @('--test-browser-arg', '--test-policy-url', '--test-own-proxy')
$WebView2Client = 'EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
$ExeRef = '[INSTALLDIR]yanki-desktop.exe'
# links.rs, registration(): (key, value name, data); '' is the key's default value.
$LinkValues = @(
    @('yanki', '', 'URL:Yanki'),
    @('yanki', 'URL Protocol', ''),
    @('yanki\DefaultIcon', '', "`"$ExeRef`",0"),
    @('yanki\shell\open\command', '', "`"$ExeRef`" --open-link `"%1`"")
)
# Every component exists twice, <name>User (condition NOT ALLUSERS) and <name>Machine (ALLUSERS), with this prefix to
# the condition; the two kinds of installation share no component (Yanki.Desktop.wxs, Feature).
$ComponentBases = [ordered]@{
    DesktopExe = ''; LicenseFile = ''; ThirdPartyNoticesFile = ''; RustStdNoticesFile = ''
    InstallRecord = ''; StartMenuShortcut = ''; ServerAddress = 'SERVER_URL AND '; LinkHandler = ''
}
# The component ids of the construction before 2026-12-08, shared by both kinds. None may come back: an installed
# build of that construction would be counted as a client of the component and keep it at another product's removal.
$RetiredComponentIds = @('{BDB06921-3B0A-42B2-91C3-AC23E7DEB8B4}', '{DD5411F3-7594-42CB-8B95-6506634C8E3E}',
    '{A33E59EC-CF63-4AE5-BCAC-02B07224C89F}', '{35F48A16-F2BE-4ADC-9EC2-3EAE521B8AC9}', '{A1D7F85E-0C3F-48EE-A913-1DB0A5CDDE2C}',
    '{3E8B6A1F-4C27-4D9B-A05E-7F2C9D14B6A3}', '{507D7E08-9328-47EF-A739-592E19363855}', '{5C0F7B2E-8D41-4A3B-9E6F-2B7C1D9A4E58}')
# Single package authoring: a dual-purpose package references none of these.
$SystemFolders = @('AdminToolsFolder', 'CommonAppDataFolder', 'FontsFolder', 'System16Folder', 'System64Folder',
    'SystemFolder', 'TempFolder', 'WindowsFolder', 'WindowsVolume', 'CommonFilesFolder', 'CommonFiles64Folder')

if ($Rehearse) {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '-Rehearse must run elevated (it also installs per machine).' }
    if (-not $AcknowledgeInstall) { throw '-Rehearse installs and removes the desktop application. Run it on a CI runner or a throw-away VM with -AcknowledgeInstall.' }
    if (-not $OlderMsiPath) { throw '-Rehearse needs -OlderMsiPath (a package of a lower version).' }
    foreach ($root in 'HKLM:\SOFTWARE\Yanki\Desktop', 'HKCU:\SOFTWARE\Yanki\Desktop') {
        if (Test-Path -LiteralPath $root) { throw "$root exists (an earlier installation); use a clean machine." }
    }
}

if (-not $MsiPath) {
    $candidate = Get-ChildItem -Path (Join-Path $RepoRoot 'artifacts') -Filter 'Yanki.Desktop-*.msi' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $candidate) { throw 'No artifacts\Yanki.Desktop-*.msi found. Run Build-DesktopMsi.ps1 first.' }
    $MsiPath = $candidate.FullName
}
$MsiPath = (Resolve-Path -LiteralPath $MsiPath).Path
if (-not $WorkDir) { $WorkDir = Join-Path $env:TEMP ('yanki-desktop-msi-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8)) }

$script:Failures = New-Object System.Collections.Generic.List[string]
$script:ComponentNames = @{}
function Assert-True {
    param([Parameter(Mandatory)][bool] $Condition, [Parameter(Mandatory)][string] $Message)
    if ($Condition) { Write-Host "  [ok]   $Message" }
    else { Write-Host "  [FAIL] $Message"; $script:Failures.Add($Message) }
}

function Close-ComObject {
    # Releases this process's references to COM objects now, not when the garbage collector gets to them. Windows
    # Installer's automation keeps a package open while any view, record or summary object of its database lives,
    # also after the database object itself was released (shown 2026-12-08: an exclusive open of the package failed
    # until every one of them was released or collected).
    # Each object is its own argument: an [object[]] parameter would enumerate a COM collection (ProductsEx) into its
    # items and never release the collection itself.
    foreach ($o in $args) {
        if ($null -eq $o) { continue }
        $base = $o.psobject.BaseObject
        if ([Runtime.InteropServices.Marshal]::IsComObject($base)) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($base) }
    }
}

# --- Read-only database access ------------------------------------------------------------------------------------
$script:Installer = New-Object -ComObject WindowsInstaller.Installer
# Mode 0 = msiOpenDatabaseModeReadOnly.
$script:Database = $script:Installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $script:Installer, @($MsiPath, 0))

function Get-MsiTable {
    param([Parameter(Mandatory)][string] $Query, [Parameter(Mandatory)][int] $ColumnCount)
    $db = $script:Database
    $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @($Query))
    $rows = @()
    try {
        $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
        while ($true) {
            $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
            if (-not $record) { break }
            try {
                $row = @()
                for ($i = 1; $i -le $ColumnCount; $i++) {
                    $row += [string]$record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @([int]$i))
                }
                $rows += , $row
            }
            finally { Close-ComObject $record }
        }
        $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
    }
    finally { Close-ComObject $view }
    return , $rows
}

function Get-Seq {
    param([hashtable] $Table, [string] $Action)
    if ($Table.ContainsKey($Action)) { return [int]$Table[$Action][2] }
    return -1
}

Write-Host "MSI:     $MsiPath ($('{0:N1}' -f ((Get-Item -LiteralPath $MsiPath).Length / 1MB)) MB)"
Write-Host "WorkDir: $WorkDir"

try {
    $tables = @((Get-MsiTable 'SELECT `Name` FROM `_Tables`' 1) | ForEach-Object { $_[0] })
    $props = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Property`,`Value` FROM `Property`' 2)) { $props[$row[0]] = $row[1] }
    function Get-Prop { param([string] $Name) if ($props.ContainsKey($Name)) { return $props[$Name] } return $null }

    # --- Identity -------------------------------------------------------------------------------------------------
    Write-Host '--- identity'
    $cargoToml = Get-Content -LiteralPath (Join-Path $ShellDir 'Cargo.toml') -Raw
    $packageSection = [regex]::Match($cargoToml, '(?ms)^\[package\]\s*$(.*?)(^\[|\z)').Groups[1].Value
    $shellVersion = [regex]::Match($packageSection, '(?m)^version\s*=\s*"([^"]+)"').Groups[1].Value
    Assert-True ((Get-Prop 'UpgradeCode') -eq $UpgradeCode) "UpgradeCode is the stable desktop upgrade code $UpgradeCode"
    Assert-True ((Get-Prop 'ProductVersion') -eq $shellVersion) "ProductVersion $(Get-Prop 'ProductVersion') equals the shell's Cargo.toml version $shellVersion"
    Assert-True ((Get-Prop 'ProductName') -ceq $ProductName) "ProductName is $ProductName (actual: $(Get-Prop 'ProductName'))"
    $summary = $script:Database.GetType().InvokeMember('SummaryInformation', 'GetProperty', $null, $script:Database, @(0))
    try { $template = [string]$summary.GetType().InvokeMember('Property', 'GetProperty', $null, $summary, @([int]7)) }
    finally { Close-ComObject $summary }
    Assert-True ($template -eq 'x64;1033') "64-bit package (Template $template)"

    # --- Kinds of installation ------------------------------------------------------------------------------------
    Write-Host '--- kinds of installation'
    Assert-True ((Get-Prop 'ALLUSERS') -eq '2' -and (Get-Prop 'MSIINSTALLPERUSER') -eq '1') 'dual-purpose package, per user by default (ALLUSERS=2, MSIINSTALLPERUSER=1)'
    foreach ($p in 'SERVER_URL', 'RELAUNCH', 'MSIRMSHUTDOWN', 'INSTALLDIR') {
        Assert-True ($null -eq (Get-Prop $p)) "$p has no static value in the Property table"
    }
    $secure = @(if (Get-Prop 'SecureCustomProperties') { (Get-Prop 'SecureCustomProperties') -split ';' })
    Assert-True ($secure -contains 'SERVER_URL') 'SERVER_URL is a secure custom property (reaches an elevated per-machine installation)'

    $customActions = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Action`,`Type`,`Source`,`Target` FROM `CustomAction`' 4)) { $customActions[$row[0]] = $row }
    # 0x400 in-script (deferred, rollback, commit), 0x800 no impersonation.
    $elevated = @($customActions.Values | Where-Object { ([int]$_[1] -band 0x400) -ne 0 -or ([int]$_[1] -band 0x800) -ne 0 })
    Assert-True ($elevated.Count -eq 0) "no deferred or non-impersonated custom action (actual: $(@($elevated | ForEach-Object { $_[0] }) -join ', '))"
    $expectedActions = @('KeepServerUrlMachine', 'KeepServerUrlUser', 'SetMSIRMSHUTDOWN', 'LaunchAfterUpdate', 'LaunchAfterFailedUpdate')
    $unexpected = @($customActions.Keys | Where-Object { $expectedActions -notcontains $_ })
    Assert-True ($unexpected.Count -eq 0) "no custom action besides $($expectedActions -join ', ') (extra: $($unexpected -join ', '))"

    $directories = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' 3)) { $directories[$row[0]] = $row }
    $systemRefs = @($directories.Keys | Where-Object { $SystemFolders -contains $_ })
    Assert-True ($systemRefs.Count -eq 0) "no system folder in the Directory table (actual: $($systemRefs -join ', '))"
    Assert-True ($directories.ContainsKey('INSTALLDIR') -and $directories['INSTALLDIR'][1] -eq 'YankiFolder' -and $directories['INSTALLDIR'][2] -eq 'Desktop' -and
        $directories['YankiFolder'][1] -eq 'ProgramFiles64Folder' -and $directories['YankiFolder'][2] -eq 'Yanki') `
        'INSTALLDIR is ProgramFiles64Folder\Yanki\Desktop (%ProgramFiles% per machine, %LocalAppData%\Programs per user)'

    foreach ($t in 'ServiceInstall', 'ServiceControl', 'Environment', 'Extension', 'ProgId', 'Verb', 'Class', 'TypeLib', 'MIME', 'AppId', 'RemoveRegistry', 'IniFile', 'MoveFile', 'DuplicateFile') {
        $count = 0
        if ($tables -contains $t) { $count = (Get-MsiTable "SELECT * FROM ``$t``" 1).Count }
        Assert-True ($count -eq 0) "no $t rows (actual: $count)"
    }
    $fw = @($tables | Where-Object { $_ -match 'Firewall' })
    Assert-True ($fw.Count -eq 0) 'no firewall table'

    # --- Payload --------------------------------------------------------------------------------------------------
    Write-Host '--- payload'
    $components = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Component`,`Directory_`,`Attributes`,`Condition`,`KeyPath` FROM `Component`' 5)) { $components[$row[0]] = $row }
    $componentIds = Get-MsiTable 'SELECT `Component`,`ComponentId` FROM `Component`' 2
    # The rehearsal names the components Windows Installer's log says it kept (the log writes their ids).
    foreach ($row in $componentIds) { $script:ComponentNames[$row[1].ToUpperInvariant()] = $row[0] }
    $files = Get-MsiTable 'SELECT `File`,`Component_`,`FileName` FROM `File`' 3
    $fileNames = @($files | ForEach-Object { ($_[2] -split '\|')[-1] } | Sort-Object)
    $twice = @(@($ExpectedFiles) + @($ExpectedFiles) | Sort-Object)
    Assert-True (($fileNames -join ',') -eq ($twice -join ',')) "exactly $($ExpectedFiles -join ', ') are shipped, each once per kind of installation (actual: $($fileNames -join ', '))"
    $outside = @($files | Where-Object { $components[$_[1]][1] -ne 'INSTALLDIR' })
    Assert-True ($outside.Count -eq 0) 'every file is installed to INSTALLDIR'
    $not64 = @($components.Values | Where-Object { ([int]$_[2] -band 0x100) -eq 0 })
    Assert-True ($not64.Count -eq 0) 'every component is 64-bit (64-bit registry view, the one the shell reads)'
    $permanent = @($components.Values | Where-Object { ([int]$_[2] -band 0x10) -ne 0 })
    Assert-True ($permanent.Count -eq 0) 'no permanent component (uninstall removes everything the package wrote)'

    # --- The two kinds of installation share no component ---------------------------------------------------------
    # Windows Installer counts every product that registered a component id as a client of it, in either context: a
    # component shared by the two kinds is kept when one kind is removed beside the other (the first real rehearsal,
    # 2026-12-08). So each resource belongs to one component per kind, and the components' conditions exclude each
    # other (ALLUSERS is "" per user and 1 per machine before any condition is evaluated, and in every later run of
    # an installed product).
    Write-Host '--- two kinds of installation, two sets of components'
    $kindCondition = @{ User = 'NOT ALLUSERS'; Machine = 'ALLUSERS' }
    $expectedComponents = [ordered]@{}
    foreach ($base in $ComponentBases.Keys) {
        foreach ($kind in 'User', 'Machine') { $expectedComponents["$base$kind"] = "$($ComponentBases[$base])$($kindCondition[$kind])" }
    }
    $actualNames = @($components.Keys | Sort-Object)
    Assert-True (($actualNames -join ',') -ceq (@($expectedComponents.Keys | Sort-Object) -join ',')) "the components are exactly $($ComponentBases.Keys -join ', '), each as <name>User and <name>Machine (actual: $($actualNames -join ', '))"
    foreach ($name in $expectedComponents.Keys) {
        $actual = if ($components.ContainsKey($name)) { $components[$name][3] } else { '<missing>' }
        Assert-True ($actual -ceq $expectedComponents[$name]) "$name is installed only when '$($expectedComponents[$name])' (actual: '$actual')"
    }
    function Get-Kind {
        # The set a component belongs to, from its name; the checks above tie the name to the condition.
        param([string] $Component)
        if ($expectedComponents.Contains($Component) -and $Component -cmatch '(User|Machine)$') { return $Matches[1] }
        return '<none>'
    }
    $ids = @($componentIds | ForEach-Object { $_[1].ToUpperInvariant() })
    Assert-True (@($ids | Sort-Object -Unique).Count -eq $ids.Count) "every component has its own id ($($ids.Count) components, $(@($ids | Sort-Object -Unique).Count) ids)"
    $retired = @($ids | Where-Object { $RetiredComponentIds -contains $_ })
    Assert-True ($retired.Count -eq 0) "no component id of the construction before 2026-12-08, when both kinds shared them (found: $($retired -join ', '))"
    $inFeature = @((Get-MsiTable 'SELECT `Feature_`,`Component_` FROM `FeatureComponents`' 2) | Where-Object { $_[0] -eq 'Desktop' } | ForEach-Object { $_[1] } | Sort-Object)
    Assert-True (($inFeature -join ',') -ceq ($actualNames -join ',')) 'every component belongs to the one feature'

    $registry = Get-MsiTable 'SELECT `Registry`,`Root`,`Key`,`Name`,`Value`,`Component_` FROM `Registry`' 6
    $shortcuts = Get-MsiTable 'SELECT `Shortcut`,`Directory_`,`Name`,`Component_`,`Target` FROM `Shortcut`' 5
    # Every resource the package writes: once in each set, the same in both.
    $resources = @(
        @($files | ForEach-Object { , @("file INSTALLDIR\$(($_[2] -split '\|')[-1])", $_[1]) })
        @($registry | ForEach-Object { , @("registry $(if ($_[1] -eq '0') { 'HKCR' } else { 'HKMU' })\$($_[2]) '$($_[3])' = $($_[4])", $_[5]) })
        @($shortcuts | ForEach-Object { , @("shortcut $($_[1])\$(($_[2] -split '\|')[-1]) -> $($_[4])", $_[3]) })
    )
    foreach ($group in @($resources | Group-Object -Property { $_[0] })) {
        $kinds = @($group.Group | ForEach-Object { Get-Kind $_[1] } | Sort-Object)
        Assert-True (($kinds -join ',') -ceq 'Machine,User') "$($group.Name): one row in each set (actual: $($kinds -join ', '))"
    }

    # --- What the shell reads -------------------------------------------------------------------------------------
    Write-Host '--- registry, shortcut, link handler'
    $fixedRoot = @($registry | Where-Object { $_[1] -ne '-1' -and $_[1] -ne '0' })
    Assert-True ($fixedRoot.Count -eq 0) "every registry row uses a context-redirected root, HKMU (-1) or HKCR (0) (fixed: $(@($fixedRoot | ForEach-Object { $_[2] }) -join ', '))"
    $forbidden = @($registry | Where-Object { $_[2] -match '(^|\\)Policies(\\|$)' -or $_[2] -match 'CurrentVersion\\Run' })
    Assert-True ($forbidden.Count -eq 0) 'nothing under a policy key or the Run key (the policy is the administrator''s; start at sign-in is the user''s)'
    function Find-Reg { param([string] $Root, [string] $Key, [string] $Name) return , @($registry | Where-Object { $_[1] -eq $Root -and $_[2] -eq $Key -and $_[3] -eq $Name }) }

    $installDir = Find-Reg -Root '-1' -Key 'SOFTWARE\Yanki\Desktop' -Name 'InstallDir'
    Assert-True ($installDir.Count -eq 2 -and @($installDir | Where-Object { $_[4] -cne '[INSTALLDIR]' }).Count -eq 0) 'SOFTWARE\Yanki\Desktop\InstallDir = [INSTALLDIR] (HKLM per machine, HKCU per user)'
    foreach ($row in $installDir) {
        $c = $components[$row[5]]
        Assert-True ($c[4] -eq $row[0]) "InstallDir is the key path of $($row[5])"
    }
    $serverUrlRows = Find-Reg -Root '-1' -Key 'SOFTWARE\Yanki\Desktop' -Name 'ServerUrl'
    Assert-True ($serverUrlRows.Count -eq 2 -and @($serverUrlRows | Where-Object { $_[4] -cne '[SERVER_URL]' }).Count -eq 0) 'SOFTWARE\Yanki\Desktop\ServerUrl = [SERVER_URL]'
    foreach ($row in $serverUrlRows) {
        $c = $components[$row[5]]
        # 0x40 msidbComponentAttributesTransitive.
        Assert-True ($c[3] -cmatch '^SERVER_URL AND ' -and ([int]$c[2] -band 0x40) -ne 0 -and $c[4] -eq $row[0]) "ServerUrl is written only when SERVER_URL is set ($($row[5]): component condition, transitive)"
    }

    foreach ($v in $LinkValues) {
        $rows = Find-Reg -Root '0' -Key $v[0] -Name $v[1]
        Assert-True ($rows.Count -eq 2 -and @($rows | Where-Object { $_[4] -cne $v[2] }).Count -eq 0) "HKCR\$($v[0]) $(if ($v[1]) { "'$($v[1])'" } else { '(default)' }) = $($v[2])"
    }
    $forceDelete = Find-Reg -Root '0' -Key 'yanki' -Name '-'
    Assert-True ($forceDelete.Count -eq 2) 'the yanki key is deleted as a whole at uninstall (in either kind)'
    $linkRows = @($registry | Where-Object { $_[1] -eq '0' })
    Assert-True ($linkRows.Count -eq 2 * ($LinkValues.Count + 1)) "HKCR carries only the link handler ($($linkRows.Count) rows)"

    Assert-True ($shortcuts.Count -eq 2) "exactly one shortcut per kind (actual: $($shortcuts.Count))"
    $shortcutProps = Get-MsiTable 'SELECT `Shortcut_`,`PropertyKey`,`PropVariantValue` FROM `MsiShortcutProperty`' 3
    foreach ($s in $shortcuts) {
        Assert-True ($s[1] -eq 'ProgramMenuFolder' -and ($s[2] -split '\|')[-1] -ceq $ProductName) "$($s[0]) is $ProductName in the Start menu (ProgramMenuFolder)"
        Assert-True ($s[4] -ceq $ExeRef) "$($s[0]) targets $ExeRef (not advertised)"
        $sp = @($shortcutProps | Where-Object { $_[0] -eq $s[0] })
        Assert-True ($sp.Count -eq 1 -and $sp[0][1] -ceq 'System.AppUserModel.ID' -and $sp[0][2] -ceq $Aumid) "$($s[0]) carries System.AppUserModel.ID = $Aumid"
    }

    # --- WebView2, Windows version, downgrade ---------------------------------------------------------------------
    Write-Host '--- launch conditions and upgrades'
    $locators = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Signature_`,`Root`,`Key`,`Name`,`Type` FROM `RegLocator`' 5)) { $locators[$row[0]] = $row }
    $appSearch = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Property`,`Signature_` FROM `AppSearch`' 2)) { $appSearch[$row[0]] = $row[1] }
    function Get-Locator { param([string] $Property) if ($appSearch.ContainsKey($Property) -and $locators.ContainsKey($appSearch[$Property])) { return , $locators[$appSearch[$Property]] } return $null }
    $wvMachine = Get-Locator 'WEBVIEW2_MACHINE_PV'
    $wvUser = Get-Locator 'WEBVIEW2_USER_PV'
    # Type 2 = raw, 32-bit view (WOW6432Node on 64-bit Windows); 18 = raw, 64-bit view.
    Assert-True ($null -ne $wvMachine -and $wvMachine[1] -eq '2' -and $wvMachine[2] -eq "SOFTWARE\Microsoft\$WebView2Client" -and $wvMachine[3] -eq 'pv' -and $wvMachine[4] -eq '2') `
        'WebView2 per-machine runtime: HKLM\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-...}\pv'
    Assert-True ($null -ne $wvUser -and $wvUser[1] -eq '1' -and $wvUser[2] -eq "Software\Microsoft\$WebView2Client" -and $wvUser[3] -eq 'pv') `
        'WebView2 per-user runtime: HKCU\Software\Microsoft\EdgeUpdate\Clients\{F3017226-...}\pv'
    $launch = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Condition`,`Description` FROM `LaunchCondition`' 2)) { $launch[$row[0]] = $row[1] }
    $wvCondition = 'Installed OR (WEBVIEW2_MACHINE_PV AND WEBVIEW2_MACHINE_PV <> "0.0.0.0") OR (NOT ALLUSERS AND WEBVIEW2_USER_PV AND WEBVIEW2_USER_PV <> "0.0.0.0")'
    Assert-True ($launch.ContainsKey($wvCondition)) "WebView2 launch condition: $wvCondition"
    if ($launch.ContainsKey($wvCondition)) {
        $m = $launch[$wvCondition]
        Assert-True ($m -match 'WebView2' -and $m -match 'gerekir' -and $m -match 'requires') 'the WebView2 message is in Turkish and English'
    }
    Assert-True ($launch.ContainsKey('NOT WIX_DOWNGRADE_DETECTED') -and $launch['NOT WIX_DOWNGRADE_DETECTED'] -match 'daha yeni' -and $launch['NOT WIX_DOWNGRADE_DETECTED'] -match 'newer') `
        'a newer installed version stops the install (NOT WIX_DOWNGRADE_DETECTED, message in Turkish and English)'
    $upgrade = Get-MsiTable 'SELECT `UpgradeCode`,`VersionMin`,`VersionMax`,`Attributes`,`ActionProperty` FROM `Upgrade`' 5
    $down = @($upgrade | Where-Object { $_[4] -eq 'WIX_DOWNGRADE_DETECTED' })
    # 2 = msidbUpgradeAttributesOnlyDetect; VersionMin = this version, exclusive.
    Assert-True ($down.Count -eq 1 -and $down[0][0] -eq $UpgradeCode -and $down[0][1] -eq $shellVersion -and ([int]$down[0][3] -band 2) -ne 0 -and ([int]$down[0][3] -band 0x100) -eq 0) `
        'downgrade detection: same UpgradeCode, only detect, versions above this one'
    $up = @($upgrade | Where-Object { $_[4] -eq 'WIX_UPGRADE_DETECTED' })
    Assert-True ($up.Count -eq 1 -and $up[0][2] -eq $shellVersion -and ([int]$up[0][3] -band 2) -eq 0) 'upgrade: versions up to this one are removed'

    $executeSeq = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallExecuteSequence`' 3)) { $executeSeq[$row[0]] = $row }
    $uiSeq = @{}
    foreach ($row in (Get-MsiTable 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallUISequence`' 3)) { $uiSeq[$row[0]] = $row }
    $rep = Get-Seq $executeSeq 'RemoveExistingProducts'
    Assert-True ($rep -gt (Get-Seq $executeSeq 'InstallInitialize') -and $rep -lt (Get-Seq $executeSeq 'ProcessComponents')) `
        "the old version is removed right after InstallInitialize, inside the transaction (RemoveExistingProducts $rep)"

    # --- Address kept across installs -----------------------------------------------------------------------------
    Write-Host '--- server address kept across installs'
    $prevMachine = Get-Locator 'PREVIOUS_SERVER_URL_MACHINE'
    $prevUser = Get-Locator 'PREVIOUS_SERVER_URL_USER'
    Assert-True ($null -ne $prevMachine -and $prevMachine[1] -eq '2' -and $prevMachine[2] -eq 'SOFTWARE\Yanki\Desktop' -and $prevMachine[3] -eq 'ServerUrl' -and $prevMachine[4] -eq '18') 'AppSearch reads HKLM\SOFTWARE\Yanki\Desktop\ServerUrl (64-bit)'
    Assert-True ($null -ne $prevUser -and $prevUser[1] -eq '1' -and $prevUser[2] -eq 'SOFTWARE\Yanki\Desktop' -and $prevUser[3] -eq 'ServerUrl') 'AppSearch reads HKCU\SOFTWARE\Yanki\Desktop\ServerUrl'
    foreach ($e in @(@('KeepServerUrlMachine', '[PREVIOUS_SERVER_URL_MACHINE]', 'NOT SERVER_URL AND ALLUSERS = 1 AND PREVIOUS_SERVER_URL_MACHINE'),
            @('KeepServerUrlUser', '[PREVIOUS_SERVER_URL_USER]', 'NOT SERVER_URL AND NOT ALLUSERS AND PREVIOUS_SERVER_URL_USER'))) {
        $ca = if ($customActions.ContainsKey($e[0])) { $customActions[$e[0]] } else { $null }
        Assert-True ($null -ne $ca -and $ca[1] -eq '51' -and $ca[2] -eq 'SERVER_URL' -and $ca[3] -ceq $e[1]) "$($e[0]) sets SERVER_URL = $($e[1]) (type 51)"
        foreach ($pair in @(@('InstallExecuteSequence', $executeSeq), @('InstallUISequence', $uiSeq))) {
            $t = $pair[1]; $s = Get-Seq $t $e[0]
            Assert-True ($s -gt (Get-Seq $t 'AppSearch') -and $s -lt (Get-Seq $t 'LaunchConditions') -and $t[$e[0]][1] -ceq $e[2]) "$($pair[0]): $($e[0]) after AppSearch, condition '$($e[2])'"
        }
    }

    # --- The updater's contract -----------------------------------------------------------------------------------
    Write-Host '--- RELAUNCH=1 (the updater)'
    # The binary of the user set: RELAUNCH=1 works in a per-user installation only.
    $exeFileKey = @($files | Where-Object { ($_[2] -split '\|')[-1] -eq $ExeName -and (Get-Kind $_[1]) -eq 'User' } | ForEach-Object { $_[0] })
    $relaunch = if ($customActions.ContainsKey('LaunchAfterUpdate')) { $customActions['LaunchAfterUpdate'] } else { $null }
    # 210 = 18 (exe from an installed file) + 0x40 + 0x80 (asyncNoWait); no 0x400 (immediate), no 0x800.
    Assert-True ($null -ne $relaunch -and $relaunch[1] -eq '210' -and $exeFileKey.Count -eq 1 -and $relaunch[2] -eq $exeFileKey[0] -and $relaunch[3] -ceq '--after-update') `
        'LaunchAfterUpdate starts the user set''s yanki-desktop.exe with --after-update, without waiting (type 210)'
    $relaunchSeq = Get-Seq $executeSeq 'LaunchAfterUpdate'
    Assert-True ($relaunchSeq -gt (Get-Seq $executeSeq 'InstallFinalize')) "LaunchAfterUpdate runs after InstallFinalize (sequence $relaunchSeq)"
    Assert-True ($relaunchSeq -gt 0 -and $executeSeq['LaunchAfterUpdate'][1] -ceq 'RELAUNCH = "1" AND NOT ALLUSERS AND NOT REMOVE~="ALL" AND UserSID <> "S-1-5-18"') `
        'LaunchAfterUpdate only with RELAUNCH=1, per user, never on uninstall, never as LocalSystem'
    Assert-True (-not $uiSeq.ContainsKey('LaunchAfterUpdate')) 'LaunchAfterUpdate is not in the UI sequence'
    # The failed installation's start (restart.rs): the binary in INSTALLDIR, whichever version the rollback left.
    $failed = if ($customActions.ContainsKey('LaunchAfterFailedUpdate')) { $customActions['LaunchAfterFailedUpdate'] } else { $null }
    # 226 = 34 (exe by path, working folder a Directory) + 0x40 + 0x80 (asyncNoWait); no 0x400, no 0x800.
    Assert-True ($null -ne $failed -and $failed[1] -eq '226' -and $failed[2] -eq 'INSTALLDIR' -and $failed[3] -ceq ('"[INSTALLDIR]' + $ExeName + '" --after-update')) `
        'LaunchAfterFailedUpdate starts INSTALLDIR''s yanki-desktop.exe with --after-update, without waiting (type 226)'
    Assert-True ($executeSeq.ContainsKey('LaunchAfterFailedUpdate') -and $executeSeq['LaunchAfterFailedUpdate'][2] -eq '-3' -and
        $executeSeq['LaunchAfterFailedUpdate'][1] -ceq 'RELAUNCH = "1" AND NOT ALLUSERS AND NOT REMOVE~="ALL" AND UserSID <> "S-1-5-18" AND INSTALLDIR') `
        'LaunchAfterFailedUpdate is the fatal-error action (-3), only with RELAUNCH=1, per user, never on uninstall or as LocalSystem, once INSTALLDIR is resolved'
    Assert-True (-not $uiSeq.ContainsKey('LaunchAfterFailedUpdate')) 'LaunchAfterFailedUpdate is not in the UI sequence'
    $rm = if ($customActions.ContainsKey('SetMSIRMSHUTDOWN')) { $customActions['SetMSIRMSHUTDOWN'] } else { $null }
    $rmSeq = Get-Seq $executeSeq 'SetMSIRMSHUTDOWN'
    Assert-True ($null -ne $rm -and $rm[1] -eq '51' -and $rm[2] -eq 'MSIRMSHUTDOWN' -and $rm[3] -eq '1' -and $rmSeq -gt 0 -and $rmSeq -lt (Get-Seq $executeSeq 'InstallValidate') -and
        $executeSeq['SetMSIRMSHUTDOWN'][1] -ceq 'RELAUNCH = "1" AND NOT ALLUSERS AND NOT MSIRMSHUTDOWN') `
        'MSIRMSHUTDOWN=1 before InstallValidate for an update by the shell (Restart Manager ends the old process)'

    # --- ICE validation (temporary copy, nothing registered) ------------------------------------------------------
    Write-Host '--- ICE validation'
    New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
    # ICE38 and ICE43 want an HKCU key path for the shortcut's component and ICE57 refuses HKMU next to per-user
    # data: rules written before dual-purpose packages. The shortcut's component has the Start-menu folder as its
    # key path, right in both kinds of installation. ICE61 warns about AllowSameVersionUpgrades (as the server's).
    # ICE30 warns that each file is installed to the same folder by two conditioned components: the user set's and the
    # machine set's, whose conditions exclude each other (checked above, condition by condition).
    Push-Location $RepoRoot
    try {
        $iceOut = & dotnet wix msi validate -sice ICE30 -sice ICE38 -sice ICE43 -sice ICE61 -intermediateFolder (Join-Path $WorkDir 'ice') $MsiPath 2>&1
        $iceCode = $LASTEXITCODE
    }
    finally { Pop-Location }
    $iceOut | ForEach-Object { Write-Host "         $_" }
    Assert-True ($iceCode -eq 0) "ICE validation passes (wix msi validate, ICE30/38/43/61 suppressed; exit $iceCode)"

    # --- Extracted payload ----------------------------------------------------------------------------------------
    Write-Host '--- extracted payload'
    $extract = Join-Path $WorkDir 'x'
    Push-Location $RepoRoot
    try {
        & dotnet wix msi decompile -x $extract -o (Join-Path $WorkDir 'decompiled.wxs') -intermediateFolder (Join-Path $WorkDir 'dec') $MsiPath 2>&1 | Out-Null
        $decCode = $LASTEXITCODE
    }
    finally { Pop-Location }
    Assert-True ($decCode -eq 0) "wix msi decompile extracted the payload (exit $decCode)"
    $exeKey = if ($exeFileKey.Count -eq 1) { $exeFileKey[0] } else { 'missing' }
    $exeOut = Join-Path $extract "File\$exeKey"
    if (Test-Path -LiteralPath $exeOut) {
        $bytes = [IO.File]::ReadAllBytes($exeOut)
        Assert-True ($bytes.Length -gt 1MB -and $bytes[0] -eq 0x4D -and $bytes[1] -eq 0x5A) ('yanki-desktop.exe extracted ({0:N1} MB, PE image)' -f ($bytes.Length / 1MB))
        $ascii = [Text.Encoding]::ASCII.GetString($bytes)
        $found = @($TestBuildMarkers | Where-Object { $ascii.Contains($_) })
        Assert-True ($found.Count -eq 0) "the binary is the product build: none of the test build's switches (found: $($found -join ', '))"
        $bytes = $null; $ascii = $null
        $copy = Join-Path $WorkDir $ExeName
        Copy-Item -LiteralPath $exeOut -Destination $copy
        $exeVersion = (Get-Item -LiteralPath $copy).VersionInfo.ProductVersion
        Assert-True ($exeVersion -eq $shellVersion) "the binary's version is the package's ($exeVersion)"
        $signatures = @(@($ExeName, $copy), @((Split-Path -Leaf $MsiPath), $MsiPath))
        foreach ($pair in $signatures) {
            $sig = Get-AuthenticodeSignature -LiteralPath $pair[1]
            $signer = if ($sig.SignerCertificate) { $sig.SignerCertificate.Thumbprint } else { '-' }
            Write-Host "         Authenticode $($pair[0]): $($sig.Status), signer $signer"
            if ($RequireSignature) {
                $ok = @('Valid') + $(if ($AllowUntrustedRoot) { @('UnknownError', 'NotTrusted') } else { @() })
                Assert-True ($null -ne $sig.SignerCertificate -and ($ok -contains [string]$sig.Status) -and (-not $ExpectedSigner -or $signer -eq $ExpectedSigner.ToUpperInvariant())) `
                    "$($pair[0]) is signed$(if ($ExpectedSigner) { " by $ExpectedSigner" }) (status $($sig.Status))"
            }
        }
    }
    else {
        Assert-True $false "yanki-desktop.exe extracted to $exeOut"
    }
    foreach ($name in $ExpectedFiles) {
        # Both sets ship the same bytes under one name.
        $paths = @($files | Where-Object { ($_[2] -split '\|')[-1] -eq $name } | ForEach-Object { Join-Path $extract "File\$($_[0])" })
        $present = @($paths | Where-Object { (Test-Path -LiteralPath $_) -and (Get-Item -LiteralPath $_).Length -gt 0 })
        $hashes = @($present | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash } | Sort-Object -Unique)
        Assert-True ($paths.Count -eq 2 -and $present.Count -eq 2 -and $hashes.Count -eq 1) "$name is shipped, not empty, the same in both sets ($($present.Count) of $($paths.Count) extracted, $($hashes.Count) distinct)"
    }
    # The Rust toolchain's own share/doc/rust/COPYRIGHT-library.html, shipped unchanged (Build-DesktopMsi.ps1).
    $key = @($files | Where-Object { ($_[2] -split '\|')[-1] -eq $RustStdNotices -and (Get-Kind $_[1]) -eq 'User' } | ForEach-Object { $_[0] })
    $path = if ($key.Count -eq 1) { Join-Path $extract "File\$($key[0])" } else { '' }
    $head = if ($path -and (Test-Path -LiteralPath $path)) { [IO.File]::ReadAllText($path) } else { '' }
    $head = $head.Substring(0, [Math]::Min(400, $head.Length))
    Assert-True ($head.Contains('<title>Copyright notices for The Rust Standard Library</title>')) "$RustStdNotices is the Rust toolchain's notices file for the standard library"

    # --- Policy templates -----------------------------------------------------------------------------------------
    Write-Host '--- policy templates'
    $policyDir = Join-Path $PSScriptRoot 'policy'
    [xml]$admx = Get-Content -LiteralPath (Join-Path $policyDir 'Yanki.admx') -Raw -Encoding UTF8
    $ns = @{ p = 'http://schemas.microsoft.com/GroupPolicy/2006/07/PolicyDefinitions' }
    $policies = @(Select-Xml -Xml $admx -XPath '//p:policy' -Namespace $ns | ForEach-Object { $_.Node })
    $valueNames = @($policies | ForEach-Object {
            if ($_.HasAttribute('valueName')) { $_.valueName }
            Select-Xml -Xml $_ -XPath './/p:elements/*' -Namespace $ns | ForEach-Object { $_.Node.valueName }
        } | Sort-Object)
    Assert-True (($valueNames -join ',') -eq 'AuthServerAllowlist,AutoGrantCameraMicrophone,ServerUrl,UseSystemProxyResolver') "the ADMX defines ServerUrl, AuthServerAllowlist, UseSystemProxyResolver, AutoGrantCameraMicrophone (actual: $($valueNames -join ', '))"
    # AutoGrantCameraMicrophone alone may also be set for a user (the application reads the machine's value first).
    Assert-True (@($policies | Where-Object { $_.key -ne 'SOFTWARE\Policies\Yanki\Desktop' -or $_.class -ne $(if ($_.name -eq 'AutoGrantCameraMicrophone') { 'Both' } else { 'Machine' }) }).Count -eq 0) 'every policy is under SOFTWARE\Policies\Yanki\Desktop, a machine policy but AutoGrantCameraMicrophone (machine or user)'
    $resolver = @($policies | Where-Object { $_.name -eq 'UseSystemProxyResolver' })
    Assert-True ($resolver.Count -eq 1 -and $resolver[0].enabledValue.decimal.value -eq '1' -and $resolver[0].disabledValue.decimal.value -eq '0') 'UseSystemProxyResolver: enabled 1, disabled 0 (REG_DWORD)'
    $stringRefs = @([regex]::Matches($admx.OuterXml, '\$\(string\.([A-Za-z0-9_]+)\)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    $presentationRefs = @([regex]::Matches($admx.OuterXml, '\$\(presentation\.([A-Za-z0-9_]+)\)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    foreach ($lang in 'en-US', 'tr-TR') {
        [xml]$adml = Get-Content -LiteralPath (Join-Path $policyDir "$lang\Yanki.adml") -Raw -Encoding UTF8
        $strings = @(Select-Xml -Xml $adml -XPath '//p:stringTable/p:string' -Namespace $ns | ForEach-Object { $_.Node.id })
        $presentations = @(Select-Xml -Xml $adml -XPath '//p:presentationTable/p:presentation' -Namespace $ns | ForEach-Object { $_.Node.id })
        $missing = @($stringRefs | Where-Object { $strings -notcontains $_ }) + @($presentationRefs | Where-Object { $presentations -notcontains $_ })
        Assert-True ($missing.Count -eq 0) "$lang ADML defines every string and presentation the ADMX names (missing: $($missing -join ', '))"
    }
}
finally {
    # Every view, record and summary object was released where it was used (Get-MsiTable, identity): with these two
    # gone nothing of this process holds the package when the rehearsal's first msiexec starts.
    Close-ComObject $script:Database $script:Installer
    $script:Database = $null
    if (-not $KeepWorkDir -and (Test-Path -LiteralPath $WorkDir)) {
        Remove-Item -LiteralPath $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# --- Rehearsal (-Rehearse): real installs on a throw-away machine ---------------------------------------------------

function Get-MsiexecLogPath {
    param([Parameter(Mandatory)][string] $LogName)
    return Join-Path $env:TEMP "yanki-desktop-rehearsal-$LogName.log"
}

function Read-MsiexecLog {
    # The text of an msiexec log (/l*v writes UTF-16 or the ANSI code page depending on the Windows Installer version);
    # $null when there is none.
    param([Parameter(Mandatory)][string] $Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $unicode = $bytes.Length -ge 2 -and (($bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) -or $bytes[1] -eq 0)
    if ($unicode) { return [Text.Encoding]::Unicode.GetString($bytes) }
    return [Text.Encoding]::UTF8.GetString($bytes)
}

# The properties whose values may be printed from a log: Windows Installer's own restart and Restart Manager switches.
# Every other property line (PROPERTY CHANGE, the Property(S|C|N) dump) and the command line are never printed: they
# carry what the step was given (SERVER_URL, and whatever a later package may pass).
$MsiexecLogProperties = @('ReplacedInUseFiles', 'MsiSystemRebootPending', 'REBOOT', 'REBOOTPROMPT', 'MSIRMSHUTDOWN',
    'MSIRESTARTMANAGERCONTROL', 'MSIDISABLERMRESTART')
$MsiexecLogMaxLines = 40
$MsiexecLogMaxWidth = 300

function Select-MsiexecLogLine {
    # The lines of an msiexec log that say why a step ended as it did, bounded: Restart Manager's session and what it
    # found ("RESTART MANAGER:"), a file held in use (Info 1603, "in use", the .rbf a held file is renamed to), work
    # left to the next restart (Info 19xx; 1902 "Deleting file": the new file is already in place and the held old one,
    # renamed, is deleted at the restart; 1903 "Replacing file": the new file waits and the old one stays until the
    # restart), any other reboot or restart line (ScheduleReboot, "requires a system restart",
    # MsiSystemRebootPending), numbered errors, failed actions ("Return value 3"), the engine's final code and the
    # product's status line. Property lines only for $MsiexecLogProperties; the command line never. At most
    # $MsiexecLogMaxLines lines in all (the first and the last ones and one line between them saying how many were
    # left out), each cut to $MsiexecLogMaxWidth characters; a message repeated with the same text is printed once
    # with its count.
    param([AllowNull()][string] $Text)
    if (-not $Text) { return , @() }
    $include = '(?i)RESTART MANAGER:|\bInfo (1603|19\d\d)\.|\bin use\b|\.rbf\b|reboot|restart|\bError \d{4}\.|Return value 3\.|MainEngineThread is returning \d+|error status: \d+'
    $propertyLine = '(?i)PROPERTY CHANGE: \w+ (\w+) property|Property\(\w\): (\w+) = '
    $picked = New-Object System.Collections.Generic.List[string]
    $count = @{}
    foreach ($line in ($Text -split "`r?`n")) {
        if ($line -match '(?i)command ?line') { continue }
        if ($line -match $propertyLine) {
            # A property line is printed for its name, never for its value.
            $name = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
            if ($MsiexecLogProperties -notcontains $name) { continue }
        }
        elseif ($line -notmatch $include) { continue }
        # The same message at another time or from another thread is the same fact.
        $key = $line -replace '^MSI \([a-zA-Z]\) \([0-9A-Fa-f:]+\) \[[0-9:]+\]: ', ''
        $key = $key.Trim()
        if ($count.ContainsKey($key)) { $count[$key]++; continue }
        $count[$key] = 1
        $picked.Add($key)
    }
    $lines = @($picked | ForEach-Object {
            $l = if ($count[$_] -gt 1) { "$_ (x$($count[$_]))" } else { $_ }
            if ($l.Length -gt $MsiexecLogMaxWidth) { $l.Substring(0, $MsiexecLogMaxWidth) + '...' } else { $l }
        })
    if ($lines.Count -gt $MsiexecLogMaxLines) {
        # One of the $MsiexecLogMaxLines lines is the one that says how many were left out.
        $kept = $MsiexecLogMaxLines - 1
        $head = [int]($kept * 0.6)
        $tail = $kept - $head
        $lines = @($lines[0..($head - 1)]) + @("... $($lines.Count - $kept) line(s) left out ...") + @($lines[($lines.Count - $tail)..($lines.Count - 1)])
    }
    return , $lines
}

function Invoke-Msiexec {
    # Runs msiexec with a verbose log. When it ends with a code the step did not expect, the telling lines of that log
    # are printed (Select-MsiexecLogLine) so that the job's log names the cause; the whole log stays on the machine.
    param([Parameter(Mandatory)][string[]] $Arguments, [Parameter(Mandatory)][string] $LogName, [int[]] $Expected = @(0))
    $log = Get-MsiexecLogPath $LogName
    # The log's name is fixed: a log left by an earlier rehearsal on a reused machine must not pass for this run's (the
    # remnant record reads it only when this run's msiexec wrote it).
    if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log -Force }
    $proc = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList ($Arguments + @('/l*v', "`"$log`"")) -Wait -PassThru
    $code = $proc.ExitCode
    Write-Host "         msiexec $($Arguments -join ' ') -> $code (log $log)"
    if ($Expected -notcontains $code) {
        try {
            $lines = Select-MsiexecLogLine (Read-MsiexecLog $log)
            Write-Host "         exit $code, expected $($Expected -join ' or '): what the log says about files in use, restarts and errors ($($lines.Count) line(s)):"
            foreach ($l in $lines) { Write-Host "           | $l" }
            if ($lines.Count -eq 0) { Write-Host '           | (no such line; or no log was written)' }
        }
        catch { Write-Host "         the log could not be read ($($_.Exception.Message))" }
    }
    return $code
}

function Get-DesktopProcess {
    param([string] $Folder)
    # A caller that counts wraps the call in @(): PowerShell unrolls what a function returns, so "no process" arrives
    # as nothing at all, and under strict mode nothing has no Count (the first real rehearsal, on the CI runner,
    # stopped there).
    return @(Get-CimInstance -ClassName Win32_Process -Filter "Name='$ExeName'" | Where-Object {
            -not $Folder -or ($_.ExecutablePath -and $_.ExecutablePath.StartsWith($Folder, [StringComparison]::OrdinalIgnoreCase)) })
}

function Get-InstalledVersion {
    # The installed version in one context, from Windows Installer itself (ProductsEx): HKCU = this user's per-user
    # (unmanaged) products, HKLM = per-machine products.
    param([ValidateSet('HKCU', 'HKLM')][string] $Hive)
    $context = if ($Hive -eq 'HKLM') { 4 } else { 2 }
    # Every object is released before this returns (Close-ComObject); Count and Item instead of foreach, whose
    # enumerator would be one more object only the garbage collector releases.
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $products = $null
    try {
        $products = $installer.GetType().InvokeMember('ProductsEx', 'GetProperty', $null, $installer, @('', '', $context))
        $n = [int]$products.GetType().InvokeMember('Count', 'GetProperty', $null, $products, $null)
        for ($i = 0; $i -lt $n; $i++) {
            $p = $products.GetType().InvokeMember('Item', 'GetProperty', $null, $products, @([int]$i))
            try {
                # A per-machine product on a shared image may be partly registered; its unreadable name is not ours.
                try { $name = $p.GetType().InvokeMember('InstallProperty', 'GetProperty', $null, $p, @('ProductName')) } catch { continue }
                if ($name -ceq $ProductName) { return [string]$p.GetType().InvokeMember('InstallProperty', 'GetProperty', $null, $p, @('VersionString')) }
            }
            finally { Close-ComObject $p }
        }
        return $null
    }
    finally { Close-ComObject $products $installer }
}

function Read-Shortcut {
    # A shortcut as Windows reads it: System.AppUserModel.ID through the shell's property system (Shell.Application,
    # the way Explorer and the Start menu read it) and the target (WScript.Shell). Read by a child PowerShell that has
    # ended when this returns: the shell's objects, and whatever the shell caches behind them, end with that process,
    # so nothing of this process can hold the .lnk when the next msiexec replaces it. (Releasing the objects here
    # releases only this process's references, not the shell's own.) Returns Aumid, Target and Error.
    param([Parameter(Mandatory)][string] $Path)
    $quote = { param([string] $s) "'" + $s.Replace("'", "''") + "'" }
    $folder = & $quote (Split-Path -Parent $Path)
    $leaf = & $quote (Split-Path -Leaf $Path)
    $full = & $quote $Path
    # Base64 out: the values reach this process unchanged whatever the console's code page.
    $code = @"
`$ErrorActionPreference = 'Stop'
`$b = { param([string] `$s) [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(`$s)) }
`$id = (New-Object -ComObject Shell.Application).NameSpace($folder).ParseName($leaf).ExtendedProperty('System.AppUserModel.ID')
`$target = (New-Object -ComObject WScript.Shell).CreateShortcut($full).TargetPath
[Console]::Out.WriteLine('shortcut:' + (& `$b ([string]`$id)) + '|' + (& `$b ([string]`$target)))
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $result = [pscustomobject]@{ Aumid = $null; Target = $null; Error = $null }
    # The child's error text comes back on its standard error. Windows PowerShell 5.1 makes each such line of a native
    # command redirected with 2>&1 an error record, and under the script's 'Stop' the first one ended the whole script
    # instead of this function's failure reaching the caller as Error (PowerShell 7 does not). 'Continue' here, in this
    # function's scope only, keeps the lines as text in $out under both editions. CI exercises only the success path
    # (the shortcuts an installed product left, read by both callers); this failure path was shown by hand, with the helper alone
    # and a missing shortcut, under 5.1 and 7 (m4-desktop-budgets-history), and CI will not show it if it breaks again.
    $ErrorActionPreference = 'Continue'
    $out = @(& (Get-Process -Id $PID).Path -NoLogo -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand $encoded 2>&1 | ForEach-Object { "$_" })
    $exit = $LASTEXITCODE
    $line = @($out | Where-Object { $_ -match '^shortcut:([A-Za-z0-9+/=]*)\|([A-Za-z0-9+/=]*)$' } | Select-Object -First 1)
    if ($exit -eq 0 -and $line.Count -eq 1 -and $line[0] -match '^shortcut:([A-Za-z0-9+/=]*)\|([A-Za-z0-9+/=]*)$') {
        $result.Aumid = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[1]))
        $result.Target = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[2]))
    }
    else {
        $said = (@($out | Select-Object -First 3) -join ' ') -replace '\s+', ' '
        if ($said.Length -gt 300) { $said = $said.Substring(0, 300) + '...' }
        $result.Error = "the reading process ended with $exit ($said)"
    }
    return $result
}

function Test-InstalledLayout {
    param([string] $Hive, [string] $Classes, [string] $StartMenu, [string] $Expect, [string] $Label)
    $key = "${Hive}:\SOFTWARE\Yanki\Desktop"
    $values = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
    $dir = if ($values -and $values.PSObject.Properties['InstallDir']) { $values.InstallDir } else { '' }
    Assert-True ($dir -and (Test-Path -LiteralPath (Join-Path $dir $ExeName))) "${Label}: $key\InstallDir names the folder of $ExeName ($dir)"
    Assert-True ($values -and $values.PSObject.Properties['ServerUrl'] -and $values.ServerUrl -eq $Expect) "${Label}: $key\ServerUrl = $Expect"
    # A product that is not fully there is recorded as a failure, not thrown: under strict mode a property of a missing
    # key and Join-Path with an empty folder both throw.
    $cmdKey = Get-ItemProperty -LiteralPath "$Classes\yanki\shell\open\command" -ErrorAction SilentlyContinue
    $command = if ($cmdKey -and $cmdKey.PSObject.Properties['(default)']) { $cmdKey.'(default)' } else { $null }
    $exe = if ($dir) { Join-Path $dir $ExeName } else { '<no InstallDir>' }
    Assert-True ($command -eq "`"$exe`" --open-link `"%1`"") "${Label}: $Classes\yanki\shell\open\command = $command"
    $proto = Get-ItemProperty -LiteralPath "$Classes\yanki" -ErrorAction SilentlyContinue
    Assert-True ($proto -and $proto.PSObject.Properties['URL Protocol'] -and $proto.'URL Protocol' -eq '') "${Label}: $Classes\yanki carries URL Protocol"
    $lnk = Join-Path $StartMenu "$ProductName.lnk"
    $shortcutId = $null
    if (Test-Path -LiteralPath $lnk) {
        $read = Read-Shortcut $lnk
        $shortcutId = if ($read.Error) { "<unread: $($read.Error)>" } else { $read.Aumid }
    }
    Assert-True ($shortcutId -eq $Aumid) "${Label}: the shortcut $lnk carries System.AppUserModel.ID $Aumid as Windows reads it (actual: $shortcutId)"
    return $dir
}

# --- Both kinds on one machine: removal in either order leaves nothing of the removed kind --------------------------
# On the first real run (2026-12-08, the construction before) the per-user copy removed with its own package beside
# the machine copy left its HKCU values and its Start-menu shortcut: Windows Installer kept three components "because
# another client exists", the machine product having registered the same component ids. The two kinds now share no
# component, and the rehearsal asserts both orders. At its very end it still removes whatever a per-user copy left
# (the safety net), so the next step starts on a runner without the product.
$UserKey = 'HKCU:\SOFTWARE\Yanki\Desktop'
$UserHandler = 'HKCU:\Software\Classes\yanki'
$MachineKey = 'HKLM:\SOFTWARE\Yanki\Desktop'
$MachineHandler = 'HKLM:\SOFTWARE\Classes\yanki'

function Get-UserCopyRemnant {
    # Reads only and never throws: what cannot be read is reported as such.
    $r = [ordered]@{
        KeyPresent     = $false
        ValueList      = @()
        HandlerPresent = $false
        HandlerCommand = $null
        Shortcut       = Join-Path ([Environment]::GetFolderPath('Programs')) "$ProductName.lnk"
        ShortcutTarget = $null
        HasShortcut    = $false
        # Where the package installs for a user (Invoke-Rehearsal checks that the per-user copy lands there).
        Folder         = Join-Path $env:LOCALAPPDATA 'Programs\Yanki\Desktop'
        Files          = $null
        Registered     = $null
        Unreadable     = @()
    }
    try {
        if (Test-Path -LiteralPath $UserKey) {
            $r.KeyPresent = $true
            $item = Get-Item -LiteralPath $UserKey
            $r.ValueList = @($item.GetValueNames() | ForEach-Object { "$(if ($_) { $_ } else { '(default)' })=$($item.GetValue($_))" })
        }
    }
    catch { $r.Unreadable += "$UserKey ($($_.Exception.Message))" }
    try {
        if (Test-Path -LiteralPath $UserHandler) {
            $r.HandlerPresent = $true
            $command = Get-Item -LiteralPath "$UserHandler\shell\open\command" -ErrorAction SilentlyContinue
            if ($command) { $r.HandlerCommand = $command.GetValue('') }
        }
    }
    catch { $r.Unreadable += "$UserHandler ($($_.Exception.Message))" }
    try {
        if (Test-Path -LiteralPath $r.Shortcut) {
            $r.HasShortcut = $true
            $read = Read-Shortcut $r.Shortcut
            if ($read.Error) { throw $read.Error }
            $r.ShortcutTarget = $read.Target
        }
    }
    catch { $r.Unreadable += "$($r.Shortcut) ($($_.Exception.Message))" }
    try {
        if (Test-Path -LiteralPath $r.Folder) { $r.Files = @(Get-ChildItem -LiteralPath $r.Folder -Force | ForEach-Object { $_.Name }) }
    }
    catch { $r.Unreadable += "$($r.Folder) ($($_.Exception.Message))" }
    try { $r.Registered = Get-InstalledVersion 'HKCU' }
    catch { $r.Unreadable += "Windows Installer's per-user products ($($_.Exception.Message))" }
    return [pscustomobject]$r
}

function Get-KeptComponent {
    # The components the log of '$LogName' says Windows Installer kept because another product (in any context) has
    # registered the same component id ("Disallowing uninstallation of component: {id} since another client exists"),
    # by name; $null when that msiexec wrote no log.
    param([Parameter(Mandatory)][string] $LogName)
    $text = Read-MsiexecLog (Get-MsiexecLogPath $LogName)
    if ($null -eq $text) { return $null }
    $kept = @([regex]::Matches($text, 'Disallowing uninstallation of component: (\{[0-9A-Fa-f-]+\})') |
            ForEach-Object { $_.Groups[1].Value.ToUpperInvariant() } | Sort-Object -Unique |
            ForEach-Object { if ($script:ComponentNames.ContainsKey($_)) { "$($script:ComponentNames[$_]) $_" } else { $_ } })
    return , $kept
}

function Assert-NothingKept {
    param([Parameter(Mandatory)][string] $When, [Parameter(Mandatory)][string] $LogName)
    $kept = Get-KeptComponent $LogName
    $what = if ($null -eq $kept) { "there is no log of '$LogName'" } elseif ($kept.Count) { $kept -join ', ' } else { 'none' }
    Assert-True ($null -ne $kept -and $kept.Count -eq 0) "${When}: the uninstall's log names no component kept because another client exists ($what)"
}

function Assert-UserCopyGone {
    # Everything a per-user copy writes is gone (Yanki.Desktop.wxs, the user set), and Windows Installer lists nothing
    # for this user.
    param([Parameter(Mandatory)][string] $When, [Parameter(Mandatory)][string] $LogName)
    $r = Get-UserCopyRemnant
    foreach ($u in $r.Unreadable) { Assert-True $false "${When}: could not read $u" }
    Assert-True (-not $r.KeyPresent) "${When}: $UserKey is gone (values left: $(if ($r.ValueList.Count) { $r.ValueList -join '; ' } else { 'none' }))"
    Assert-True (-not $r.HandlerPresent) "${When}: $UserHandler (yanki://) is gone"
    Assert-True (-not $r.HasShortcut) "${When}: the user's Start-menu shortcut $($r.Shortcut) is gone"
    Assert-True ($null -eq $r.Files) "${When}: the per-user program folder $($r.Folder) is gone"
    Assert-True (-not $r.Registered) "${When}: Windows Installer lists nothing for this user ($(if ($r.Registered) { "version $($r.Registered)" } else { 'nothing' }))"
    Assert-NothingKept -When $When -LogName $LogName
}

function Assert-MachineCopyGone {
    param([Parameter(Mandatory)][string] $When, [Parameter(Mandatory)][string] $LogName)
    $folder = Join-Path $env:ProgramFiles 'Yanki\Desktop'
    $lnk = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) "$ProductName.lnk"
    Assert-True (-not (Test-Path -LiteralPath $MachineKey)) "${When}: $MachineKey is gone"
    Assert-True (-not (Test-Path -LiteralPath $MachineHandler)) "${When}: $MachineHandler (yanki://) is gone"
    Assert-True (-not (Test-Path -LiteralPath $lnk)) "${When}: the common Start-menu shortcut $lnk is gone"
    Assert-True (-not (Test-Path -LiteralPath $folder)) "${When}: the program folder $folder is gone"
    $version = Get-InstalledVersion 'HKLM'
    Assert-True (-not $version) "${When}: Windows Installer lists nothing per machine ($(if ($version) { "version $version" } else { 'nothing' }))"
    Assert-NothingKept -When $When -LogName $LogName
}

function Assert-CopyWhole {
    # One kind is still installed and complete after the other kind was removed: its values, link handler and
    # shortcut as Windows reads them (Test-InstalledLayout), every shipped file in its folder, and its version.
    param([ValidateSet('HKCU', 'HKLM')][string] $Hive, [string] $Expect, [string] $Version, [string] $When)
    $classes = if ($Hive -eq 'HKLM') { 'HKLM:\SOFTWARE\Classes' } else { 'HKCU:\Software\Classes' }
    $startMenu = [Environment]::GetFolderPath($(if ($Hive -eq 'HKLM') { 'CommonPrograms' } else { 'Programs' }))
    $dir = Test-InstalledLayout -Hive $Hive -Classes $classes -StartMenu $startMenu -Expect $Expect -Label $When
    $missing = @($ExpectedFiles | Where-Object { -not $dir -or -not (Test-Path -LiteralPath (Join-Path $dir $_)) })
    Assert-True ($dir -and $missing.Count -eq 0) "${When}: every shipped file is in $dir (missing: $($missing -join ', '))"
    $installed = Get-InstalledVersion $Hive
    Assert-True ($installed -and $installed -eq $Version) "${When}: Windows Installer lists version $Version ($Hive; actual: $installed)"
}

function Remove-UserCopyRemnant {
    # The very end of the rehearsal, also after a failure or an exception. Removes only what the package writes for a
    # user (Yanki.Desktop.wxs): the values InstallDir and ServerUrl (then the key, if empty), the yanki:// key, the
    # shortcut, the shipped files (then the folder, if empty). The user's profile data (%LocalAppData%\Yanki\Desktop)
    # stays, as an uninstall leaves it. A removal that fails is a failure of this step; an earlier failure stays.
    $r = Get-UserCopyRemnant
    foreach ($u in $r.Unreadable) { Assert-True $false "cleanup: could not read $u" }
    $items = New-Object System.Collections.Generic.List[object]
    if ($r.KeyPresent) {
        foreach ($name in 'InstallDir', 'ServerUrl') {
            if ($r.ValueList | Where-Object { $_.StartsWith("$name=") }) {
                $items.Add(@("$UserKey\$name", { param($n) Remove-ItemProperty -LiteralPath $UserKey -Name $n }, $name))
            }
        }
        $items.Add(@("$UserKey (empty)", {
                    $k = Get-Item -LiteralPath $UserKey
                    if ($k.ValueCount -eq 0 -and $k.SubKeyCount -eq 0) { Remove-Item -LiteralPath $UserKey }
                    else { throw "it still holds $($k.ValueCount) value(s) and $($k.SubKeyCount) key(s) the package does not write" }
                }, $null))
    }
    if ($r.HandlerPresent) { $items.Add(@("$UserHandler (yanki://)", { Remove-Item -LiteralPath $UserHandler -Recurse }, $null)) }
    if ($r.HasShortcut) { $items.Add(@($r.Shortcut, { param($s) Remove-Item -LiteralPath $s }, $r.Shortcut)) }
    if ($null -ne $r.Files) {
        foreach ($file in $ExpectedFiles) {
            if ($r.Files -contains $file) { $items.Add(@((Join-Path $r.Folder $file), { param($f) Remove-Item -LiteralPath $f }, (Join-Path $r.Folder $file))) }
        }
        $items.Add(@("$($r.Folder) (empty)", {
                    param($d)
                    if (@(Get-ChildItem -LiteralPath $d -Force).Count -eq 0) { Remove-Item -LiteralPath $d }
                    else { throw 'it still holds files the package does not ship' }
                }, $r.Folder))
    }
    if ($items.Count -eq 0 -and -not $r.Registered) {
        Write-Host '         cleanup: nothing of a per-user copy is left'
        return
    }
    foreach ($item in $items) {
        try { & $item[1] $item[2]; Write-Host "         cleanup: removed $($item[0])" }
        catch { Assert-True $false "cleanup: could not remove $($item[0]) ($($_.Exception.Message))" }
    }
    if ($r.Registered) { Assert-True $false "cleanup: Windows Installer still lists version $($r.Registered) for this user after the rehearsal's own uninstalls" }
}

function Invoke-Rehearsal {
    $older = (Resolve-Path -LiteralPath $OlderMsiPath).Path
    $userStartMenu = [Environment]::GetFolderPath('Programs')
    $commonStartMenu = [Environment]::GetFolderPath('CommonPrograms')
    $profileData = Join-Path $env:LOCALAPPDATA 'Yanki\Desktop'
    $started = New-Object System.Collections.Generic.List[int]

    Write-Host ''
    Write-Host '--- rehearsal, per user'
    try {
        Assert-True ((Invoke-Msiexec @('/i', "`"$older`"", '/qn', '/norestart', "SERVER_URL=$ServerUrl") 'user-older') -eq 0) 'per user: the older package installs with SERVER_URL'
        $oldVersion = Get-InstalledVersion 'HKCU'
        $dir = Test-InstalledLayout -Hive 'HKCU' -Classes 'HKCU:\Software\Classes' -StartMenu $userStartMenu -Expect $ServerUrl -Label 'per user, older'
        Assert-True (-not (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Yanki\Desktop') -and -not (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Classes\yanki')) 'per user: nothing written under HKLM'
        Assert-True ($dir -like "$env:LOCALAPPDATA\Programs\*") "per user: installed under %LocalAppData%\Programs ($dir)"

        # The old version runs (in the background, as start at sign-in would start it) while the update starts.
        $old = Start-Process -FilePath (Join-Path $dir $ExeName) -ArgumentList '--background' -PassThru
        $started.Add($old.Id)
        Start-Sleep -Seconds 5
        $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", '/qn', '/norestart', 'RELAUNCH=1') 'user-update'
        Assert-True ($code -eq 0) "per user: the update with /qn /norestart RELAUNCH=1 exits 0 while the old version runs (actual $code)"
        $newVersion = Get-InstalledVersion 'HKCU'
        Assert-True ($newVersion -and $newVersion -ne $oldVersion) "per user: installed version $oldVersion -> $newVersion"
        Assert-True ($null -eq (Get-Process -Id $old.Id -ErrorAction SilentlyContinue)) 'per user: the old process is gone'
        $relaunched = $null
        for ($i = 0; $i -lt 30 -and -not $relaunched; $i++) {
            $relaunched = Get-DesktopProcess $dir | Where-Object { $_.CommandLine -match '--after-update' } | Select-Object -First 1
            if (-not $relaunched) { Start-Sleep -Seconds 1 }
        }
        if ($relaunched) { $started.Add([int]$relaunched.ProcessId) }
        Assert-True ($null -ne $relaunched) 'per user: the new version was started with --after-update'
        if ($relaunched) {
            $owner = Invoke-CimMethod -InputObject $relaunched -MethodName GetOwner
            Assert-True ("$($owner.Domain)\$($owner.User)" -eq [Security.Principal.WindowsIdentity]::GetCurrent().Name) "per user: started as the installing user ($($owner.Domain)\$($owner.User))"
        }
        Test-InstalledLayout -Hive 'HKCU' -Classes 'HKCU:\Software\Classes' -StartMenu $userStartMenu -Expect $ServerUrl -Label 'per user, updated (no SERVER_URL given)' | Out-Null

        # 1603: the launch condition NOT WIX_DOWNGRADE_DETECTED stops it (docs/operations.md 17.5); another code prints
        # the log's telling lines.
        $code = Invoke-Msiexec @('/i', "`"$older`"", '/qn', '/norestart') 'user-downgrade' -Expected 1603
        Assert-True ($code -ne 0 -and (Get-InstalledVersion 'HKCU') -eq $newVersion) "per user: the older package is refused (exit $code) and $newVersion stays"

        foreach ($procId in $started) { Stop-Process -Id $procId -Force -ErrorAction SilentlyContinue }
        # These ids are free now: the finally must not kill whatever reuses them (it still ends any process of ours).
        $started.Clear()
        $code = Invoke-Msiexec @('/fa', "`"$MsiPath`"", '/qn', '/norestart') 'user-repair'
        Assert-True ($code -eq 0) "per user: repair exits 0 (actual $code)"
        Test-InstalledLayout -Hive 'HKCU' -Classes 'HKCU:\Software\Classes' -StartMenu $userStartMenu -Expect $ServerUrl -Label 'per user, repaired' | Out-Null
        Assert-True (@(Get-DesktopProcess).Count -eq 0) 'per user: repair starts nothing'

        # Changing the address (docs/operations.md 17.2): a plain /i of the installed package is maintenance and
        # rewrites nothing; REINSTALL=ALL with m and u rewrites the values (ServerAddress is transitive).
        $changedUrl = 'https://changed.corp.example'
        $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", '/qn', '/norestart', "SERVER_URL=$changedUrl") 'user-plain-reinstall'
        $afterKey = Get-ItemProperty -LiteralPath 'HKCU:\SOFTWARE\Yanki\Desktop' -ErrorAction SilentlyContinue
        $after = if ($afterKey -and $afterKey.PSObject.Properties['ServerUrl']) { $afterKey.ServerUrl } else { '<absent>' }
        Write-Host "         recorded: a plain /i with a new SERVER_URL exits $code and leaves ServerUrl = $after"
        $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", '/qn', '/norestart', 'REINSTALL=ALL', 'REINSTALLMODE=omus', "SERVER_URL=$changedUrl") 'user-address-change'
        Assert-True ($code -eq 0) "per user: REINSTALL=ALL REINSTALLMODE=omus SERVER_URL=... exits 0 (actual $code)"
        Test-InstalledLayout -Hive 'HKCU' -Classes 'HKCU:\Software\Classes' -StartMenu $userStartMenu -Expect $changedUrl -Label 'per user, address changed' | Out-Null
        Assert-True (@(Get-DesktopProcess).Count -eq 0) 'per user: the address change starts nothing'

        $code = Invoke-Msiexec @('/x', "`"$MsiPath`"", '/qn', '/norestart') 'user-uninstall'
        Assert-True ($code -eq 0) "per user: uninstall exits 0 (actual $code)"
        Assert-True (-not (Test-Path -LiteralPath 'HKCU:\SOFTWARE\Yanki\Desktop')) 'per user: SOFTWARE\Yanki\Desktop removed'
        Assert-True (-not (Test-Path -LiteralPath 'HKCU:\Software\Classes\yanki')) 'per user: the yanki:// handler removed'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $userStartMenu "$ProductName.lnk"))) 'per user: the shortcut removed'
        Assert-True (-not (Test-Path -LiteralPath $dir)) "per user: $dir removed"
        if (Test-Path -LiteralPath $profileData) { Write-Host "         kept on purpose: $profileData (the user's profile data)" }
    }
    finally {
        foreach ($procId in $started) { Stop-Process -Id $procId -Force -ErrorAction SilentlyContinue }
        Get-DesktopProcess | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        if (Get-InstalledVersion 'HKCU') { Invoke-Msiexec @('/x', "`"$MsiPath`"", '/qn', '/norestart') 'user-cleanup' | Out-Null }
    }

    Write-Host ''
    Write-Host '--- rehearsal, per machine'
    $userUrl = 'https://user.corp.example'
    try {
        Assert-True ((Invoke-Msiexec @('/i', "`"$older`"", '/qn', '/norestart', 'ALLUSERS=1', "SERVER_URL=$ServerUrl") 'machine-older') -eq 0) 'per machine: the older package installs with ALLUSERS=1'
        $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", '/qn', '/norestart', 'ALLUSERS=1', 'RELAUNCH=1') 'machine-update'
        Assert-True ($code -eq 0) "per machine: the update exits 0 (actual $code)"
        $dir = Test-InstalledLayout -Hive 'HKLM' -Classes 'HKLM:\SOFTWARE\Classes' -StartMenu $commonStartMenu -Expect $ServerUrl -Label 'per machine, updated (no SERVER_URL given)'
        Assert-True ($dir -like "$env:ProgramFiles\*") "per machine: installed under %ProgramFiles% ($dir)"
        Assert-True (-not (Test-Path -LiteralPath $UserKey) -and -not (Test-Path -LiteralPath $UserHandler)) 'per machine: nothing written under HKCU'
        Start-Sleep -Seconds 5
        Assert-True (@(Get-DesktopProcess).Count -eq 0) 'per machine: RELAUNCH=1 starts nothing'

        # The unsupported mix (docs/operations.md 17.1): a user kept an older per-user copy and IT installed the newer
        # version per machine. The older package has its own ProductCode, so it installs per user beside the machine
        # copy. Its updater would run the newer package, whose ProductCode is installed per machine: expected is
        # maintenance of the machine product, not an update of the user copy.
        $machineVersion = Get-InstalledVersion 'HKLM'
        $code = Invoke-Msiexec @('/i', "`"$older`"", '/qn', '/norestart', "SERVER_URL=$userUrl") 'mix-user-older'
        $userOlder = Get-InstalledVersion 'HKCU'
        Assert-True ($code -eq 0 -and $userOlder -and $userOlder -ne $machineVersion) "mix: the older package installs per user beside the machine copy (exit $code, user $userOlder, machine $machineVersion)"
        Assert-CopyWhole -Hive 'HKCU' -Expect $userUrl -Version $userOlder -When 'mix, the user copy beside the machine copy'
        $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", '/qn', '/norestart', 'RELAUNCH=1') 'mix-user-update'
        Start-Sleep -Seconds 5
        $userAfter = Get-InstalledVersion 'HKCU'
        $running = @(Get-DesktopProcess)
        Write-Host "         recorded: the user copy's update with the machine's package exits $code; user copy $userOlder -> $userAfter; machine $machineVersion -> $(Get-InstalledVersion 'HKLM'); processes started: $($running.Count)"
        Assert-True ($userAfter -eq $userOlder -and (Get-InstalledVersion 'HKLM') -eq $machineVersion) 'mix: as expected, the update does not reach the user copy (maintenance of the machine product)'
        Assert-True ($running.Count -eq 0) 'mix: nothing was started'
        $running | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

        # Order 1: the user copy removed (its own package) beside the machine copy.
        $code = Invoke-Msiexec @('/x', "`"$older`"", '/qn', '/norestart') 'mix-user-uninstall'
        Assert-True ($code -eq 0) "order 1: the user copy's uninstall exits 0 (actual $code)"
        Assert-UserCopyGone -When 'order 1, the user copy removed beside the machine copy' -LogName 'mix-user-uninstall'
        Assert-CopyWhole -Hive 'HKLM' -Expect $ServerUrl -Version $machineVersion -When 'order 1, the machine copy untouched'

        # Order 2: the machine copy removed beside a user copy.
        $code = Invoke-Msiexec @('/i', "`"$older`"", '/qn', '/norestart', "SERVER_URL=$userUrl") 'mix-user-again'
        Assert-True ($code -eq 0 -and (Get-InstalledVersion 'HKCU') -eq $userOlder) "order 2: the older package installs per user beside the machine copy again (exit $code)"
        $code = Invoke-Msiexec @('/x', "`"$MsiPath`"", '/qn', '/norestart') 'machine-uninstall'
        Assert-True ($code -eq 0) "order 2: the machine copy's uninstall exits 0 (actual $code)"
        Assert-MachineCopyGone -When 'order 2, the machine copy removed beside the user copy' -LogName 'machine-uninstall'
        Assert-CopyWhole -Hive 'HKCU' -Expect $userUrl -Version $userOlder -When 'order 2, the user copy untouched'

        # And the user copy alone, last.
        $code = Invoke-Msiexec @('/x', "`"$older`"", '/qn', '/norestart') 'user-last-uninstall'
        Assert-True ($code -eq 0) "the remaining user copy's uninstall exits 0 (actual $code)"
        Assert-UserCopyGone -When 'the user copy removed last' -LogName 'user-last-uninstall'
        Assert-True (-not (Test-Path -LiteralPath $MachineKey) -and -not (Test-Path -LiteralPath $MachineHandler)) 'nothing of the machine copy came back'
    }
    finally {
        Get-DesktopProcess | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        # The mix step's user copy is the older package's product; each package removes its own.
        foreach ($package in @($older, $MsiPath)) {
            if ((Get-InstalledVersion 'HKLM') -or (Get-InstalledVersion 'HKCU')) {
                Invoke-Msiexec @('/x', "`"$package`"", '/qn', '/norestart') "machine-cleanup-$([IO.Path]::GetFileNameWithoutExtension($package))" | Out-Null
            }
        }
    }
}

if ($Rehearse) {
    if ($script:Failures.Count -gt 0) {
        Write-Host 'Rehearsal skipped: the checks above failed.'
    }
    elseif ($PSCmdlet.ShouldProcess('this machine', 'Install the desktop MSI for real, per user and per machine, and remove it')) {
        try { Invoke-Rehearsal }
        finally {
            # After Invoke-Rehearsal's own clean-up (its finally blocks have run): what a per-user copy left goes too.
            Write-Host ''
            Write-Host '--- rehearsal, clean-up of a per-user copy'
            try { Remove-UserCopyRemnant }
            catch { Assert-True $false "cleanup: stopped ($($_.Exception.Message))" }
        }
    }
}

Write-Host ''
if ($script:Failures.Count -gt 0) {
    Write-Host "FAILED: $($script:Failures.Count) check(s)."
    $script:Failures | ForEach-Object { Write-Host "  - $_" }
    exit 1
}
Write-Host 'All desktop MSI checks passed.'
