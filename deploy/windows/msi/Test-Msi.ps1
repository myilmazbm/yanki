<#
.SYNOPSIS
    Validates a Yanki Server MSI without installing anything on the current machine.

.DESCRIPTION
    Runs an administrative install (msiexec /a) into a throwaway folder, which extracts the
    payload and resolves the Directory table exactly as a real install would, then asserts:

      * the administrative install succeeded (exit code 0);
      * the host executable and the harvested payload were laid down, without .pdb files
        and without msalruntime.dll (excluded: no redistribution grant in its licence);
      * the web application was laid down in the folder web next to the host (index.html), with
        the web build's precompressed .br and .gz copies and without any source map, unless
        -SkipWeb says the package was built without it;
      * the MSI declares the "Yanki" service with delayed automatic start;
      * the recovery policy (restart after 5 s / 10 s / 30 s, reset after a day) comes from
        the deferred, non-impersonated custom action ConfigureServiceRecovery running
        sc.exe after InstallServices, and NOT from the MsiServiceConfigFailureActions
        table, which fails on Windows Server 2025 with error 1939;
      * SERVICE_ACCOUNT and DATADIR are remembered under HKLM\SOFTWARE\Yanki (a permanent
        component writes them, AppSearch reads them back) and a command-line value wins
        over the remembered one; SERVICE_ACCOUNT falls back to LocalSystem;
      * the failure flag (recovery also after a stop with a non-zero exit code) comes from the
        deferred, non-impersonated custom action ConfigureServiceFailureFlag running
        sc.exe failureflag after ConfigureServiceRecovery;
      * the project's LICENSE.txt and THIRD-PARTY-NOTICES.md are laid down next to the host;
      * the MSI opens no firewall port (Set-YankiFirewall.ps1 owns the firewall);
      * SERVICE_PASSWORD stays empty, hidden and is never written to the registry
        (gMSA accounts are passwordless);
      * UpgradeCode and ARP metadata are what operations expects.

    Without -RehearseService no service is registered and nothing is written outside the
    temp folder.

    -RehearseService (a throw-away machine only: a CI runner or a lab VM) then installs the
    MSI for real and proves what reading cannot:

      * sc.exe qfailureflag reports the failure flag on the installed service, and
        sc.exe qfailure the 5 s / 10 s / 30 s restarts;
      * the node starts as the service (http lab URL, no SQL Server needed: it answers
        /api/v1/ping and reports not ready) and a stop asked for with Stop-Service ends with
        exit code 0 and is not restarted;
      * a node that fails while running (exit code 4) is restarted by the service manager:
        the service ends with exit code 4 and is running again in a new process within the
        first recovery delay plus margin. yanki.exe has no way yet to make a running node
        fail on purpose; -FaultDrill names the setting that does it once one exists. Without
        it this check fails and says so: the restart after exit code 4 is not proven.

    The rehearsal removes the service and the product again (msiexec /x); the data
    directory and HKLM\SOFTWARE\Yanki stay, as after every uninstall.

.PARAMETER MsiPath
    MSI to validate. Defaults to the newest artifacts\Yanki.Server-*.msi.

.PARAMETER WorkDir
    Extraction folder. Defaults to a new folder under $env:TEMP; removed afterwards
    unless -KeepWorkDir is given.

.PARAMETER KeepWorkDir
    Leave the extracted tree in place for inspection.

.PARAMETER SkipWeb
    The MSI was built with Build-Msi.ps1 -SkipWeb: assert that it carries no web folder instead.

.PARAMETER RehearseService
    After the checks above, install the MSI for real and rehearse the service (see the
    description). Needs an elevated session, -AcknowledgeServiceInstall and a machine without
    a Yanki service and without HKLM\SOFTWARE\Yanki.

.PARAMETER AcknowledgeServiceInstall
    Confirms that this machine may get the Yanki service installed and removed.

.PARAMETER FaultDrill
    An environment variable assignment NAME=VALUE that makes a running node fail on its own a
    few seconds after it started (a background service that throws), so that the host ends
    with exit code 4. It is set on the service's environment for the fault step only. yanki.exe
    has no such setting yet (docs/pilot.md); without it the fault step fails.

.PARAMETER Port
    HTTP port of the rehearsal node's lab URL. Default 18080.

.EXAMPLE
    .\Test-Msi.ps1 -Verbose

.EXAMPLE
    .\Test-Msi.ps1 -MsiPath D:\drop\Yanki.Server-1.0.0.msi -KeepWorkDir

.EXAMPLE
    .\Test-Msi.ps1 -RehearseService -AcknowledgeServiceInstall
    On a CI runner or a throw-away VM: the checks, then the real install and the service rehearsal.
#>
# Read by Invoke-ServiceRehearsal from the script scope, which PSScriptAnalyzer cannot follow.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'FaultDrill',
    Justification = 'Read from the script scope by Invoke-ServiceRehearsal.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'Port',
    Justification = 'Read from the script scope by Invoke-ServiceRehearsal.')]
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string] $MsiPath,
    [string] $WorkDir,
    [switch] $KeepWorkDir,
    [switch] $SkipWeb,
    [switch] $RehearseService,
    [switch] $AcknowledgeServiceInstall,
    [ValidatePattern('^[A-Za-z_][A-Za-z0-9_]*=.+$')][string] $FaultDrill,
    [ValidateRange(1024, 65535)][int] $Port = 18080
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path

if (-not $MsiPath) {
    $candidate = Get-ChildItem -Path (Join-Path $RepoRoot 'artifacts') -Filter 'Yanki.Server-*.msi' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $candidate) { throw 'No artifacts\Yanki.Server-*.msi found. Run Build-Msi.ps1 first.' }
    $MsiPath = $candidate.FullName
}
$MsiPath = (Resolve-Path -LiteralPath $MsiPath).Path

if ($RehearseService) {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '-RehearseService installs a service and must run elevated.'
    }
    if (-not $AcknowledgeServiceInstall) {
        throw '-RehearseService installs and removes the Yanki service. Run it on a CI runner or a throw-away VM with -AcknowledgeServiceInstall.'
    }
    if (Get-Service -Name Yanki -ErrorAction SilentlyContinue) { throw 'A Yanki service already exists on this machine; use a clean machine.' }
    if (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Yanki') { throw 'HKLM\SOFTWARE\Yanki exists (an earlier MSI install); use a clean machine.' }
}

if (-not $WorkDir) {
    $WorkDir = Join-Path $env:TEMP ('yanki-msi-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
}

$script:Failures = New-Object System.Collections.Generic.List[string]

function Assert-True {
    param([Parameter(Mandatory)][bool] $Condition, [Parameter(Mandatory)][string] $Message)
    if ($Condition) {
        Write-Host "  [ok]   $Message"
    }
    else {
        Write-Host "  [FAIL] $Message"
        $script:Failures.Add($Message)
    }
}

function Get-MsiTable {
    <#
        Reads an MSI table through WindowsInstaller.Installer COM. Returns an array of
        string arrays, one per row. Opens the database read-only; never modifies the MSI.
    #>
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][string] $Query,
        [Parameter(Mandatory)][int] $ColumnCount
    )
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
    try {
        $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($Query))
        $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
        $rows = @()
        while ($true) {
            $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
            if (-not $record) { break }
            $row = @()
            for ($i = 1; $i -le $ColumnCount; $i++) {
                $row += [string]$record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @($i))
            }
            $rows += , $row
        }
        $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
        return , $rows
    }
    finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
    }
}

Write-Host "MSI:     $MsiPath ($('{0:N1}' -f ((Get-Item -LiteralPath $MsiPath).Length / 1MB)) MB)"
Write-Host "WorkDir: $WorkDir"

# --- Administrative install: extract, never register anything ---

if ($PSCmdlet.ShouldProcess($WorkDir, 'Administrative install (msiexec /a) extraction')) {
    New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
    $log = Join-Path $WorkDir 'admin-install.log'
    $proc = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" `
        -ArgumentList @('/a', "`"$MsiPath`"", '/qn', "TARGETDIR=`"$WorkDir`"", '/l*v', "`"$log`"") `
        -Wait -PassThru -NoNewWindow
    Assert-True ($proc.ExitCode -eq 0) "msiexec /a exited with 0 (actual: $($proc.ExitCode); log: $log)"

    # An administrative install lays the tree out under the short names from the Directory
    # table (PFiles64\Yanki, CommApp\Yanki), so locate the payload instead of hard-coding it.
    $exe = Get-ChildItem -LiteralPath $WorkDir -Recurse -Filter '*.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    Assert-True ($null -ne $exe) 'host executable extracted'
    if ($exe) {
        Write-Host ('         host: {0} ({1:N1} MB) in {2}' -f $exe.Name, ($exe.Length / 1MB), $exe.DirectoryName)
        Assert-True (@(Get-ChildItem -LiteralPath $exe.DirectoryName -Filter '*.pdb').Count -eq 0) 'no .pdb files shipped'
        $webIndex = Join-Path (Join-Path $exe.DirectoryName 'web') 'index.html'
        if ($SkipWeb) {
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $exe.DirectoryName 'web'))) 'no web folder (built with -SkipWeb)'
        }
        else {
            Assert-True (Test-Path -LiteralPath $webIndex) 'web application laid down next to the host (web\index.html)'
            $webFiles = @(Get-ChildItem -LiteralPath (Join-Path $exe.DirectoryName 'web') -Recurse -File -ErrorAction SilentlyContinue)
            # A precompressed copy of a map (x.map.br, x.map.gz) carries the same source.
            $mapCount = @($webFiles | Where-Object { $_.Name -match '\.map(\.(br|gz))?$' }).Count
            Assert-True ($mapCount -eq 0) "no source maps shipped (actual: $mapCount)"
            # Compression is the web build's work (P17 (e)): the package must carry its copies, both encodings.
            $brCount = @($webFiles | Where-Object { $_.Extension -eq '.br' }).Count
            $gzCount = @($webFiles | Where-Object { $_.Extension -eq '.gz' }).Count
            Assert-True ($brCount -gt 0 -and $gzCount -gt 0) "the web build's precompressed copies are carried (.br: $brCount, .gz: $gzCount)"
        }
    }
    $appSettings = @(Get-ChildItem -LiteralPath $WorkDir -Recurse -Filter 'appsettings.json' -ErrorAction SilentlyContinue)
    Assert-True ($appSettings.Count -ge 1) 'appsettings.json laid down in the install folder'
    $msalExtracted = @(Get-ChildItem -LiteralPath $WorkDir -Recurse -Filter 'msalruntime*.dll' -ErrorAction SilentlyContinue)
    Assert-True ($msalExtracted.Count -eq 0) "msalruntime.dll not laid down (no redistribution grant; actual: $($msalExtracted.Count))"
    if ($exe) {
        foreach ($name in 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md') {
            $file = Join-Path $exe.DirectoryName $name
            Assert-True ((Test-Path -LiteralPath $file) -and (Get-Item -LiteralPath $file).Length -gt 0) "$name laid down next to the host"
        }
    }
}

# --- Metadata assertions (read straight from the MSI, no extraction required) ---

$props = @{}
foreach ($row in (Get-MsiTable -Path $MsiPath -Query 'SELECT `Property`,`Value` FROM `Property`' -ColumnCount 2)) {
    $props[$row[0]] = $row[1]
}

Assert-True ($props.ContainsKey('UpgradeCode') -and $props['UpgradeCode'] -eq '{21199CEE-DB76-4FBA-A333-D90BE768217D}') `
    'UpgradeCode is the stable Yanki Server upgrade code'
Assert-True ($props.ContainsKey('ProductVersion')) `
    ('ProductVersion present: ' + $(if ($props.ContainsKey('ProductVersion')) { $props['ProductVersion'] } else { 'MISSING' }))
Assert-True ($props.ContainsKey('ALLUSERS') -and $props['ALLUSERS'] -eq '1') 'per-machine install (ALLUSERS=1)'
# SERVICE_ACCOUNT has no Property-table value: a static default would be indistinguishable
# from a command-line value. The default comes from DefaultServiceAccount (checked below).
Assert-True (-not $props.ContainsKey('SERVICE_ACCOUNT')) 'SERVICE_ACCOUNT has no static default in the Property table'
Assert-True (-not $props.ContainsKey('DATADIR')) 'DATADIR has no static value in the Property table'
Assert-True (-not $props.ContainsKey('SERVICE_PASSWORD') -or [string]::IsNullOrEmpty($props['SERVICE_PASSWORD'])) `
    'SERVICE_PASSWORD has no baked-in value (gMSA is passwordless)'
Assert-True ($props.ContainsKey('MsiHiddenProperties') -and $props['MsiHiddenProperties'] -match 'SERVICE_PASSWORD') `
    'SERVICE_PASSWORD is hidden from the install log'
$secure = @(if ($props.ContainsKey('SecureCustomProperties')) { $props['SecureCustomProperties'] -split ';' })
Assert-True ($secure -contains 'SERVICE_ACCOUNT') 'SERVICE_ACCOUNT is a secure custom property (survives elevation)'
Assert-True ($secure -contains 'DATADIR') 'DATADIR is a secure custom property (survives elevation)'
Assert-True ($props.ContainsKey('ARPHELPLINK') -and $props.ContainsKey('ARPURLINFOABOUT')) 'ARP metadata present'

# The File table stores "short|long" names; match the long name.
$msalFiles = @((Get-MsiTable -Path $MsiPath -Query 'SELECT `FileName` FROM `File`' -ColumnCount 1) |
    Where-Object { ($_[0] -split '\|')[-1] -like 'msalruntime*.dll' })
Assert-True ($msalFiles.Count -eq 0) "msalruntime.dll is not in the File table (actual: $($msalFiles.Count))"

$upgrade = Get-MsiTable -Path $MsiPath -Query 'SELECT `UpgradeCode`,`ActionProperty` FROM `Upgrade`' -ColumnCount 2
Assert-True ($upgrade.Count -ge 1) 'MajorUpgrade rows present'

$service = Get-MsiTable -Path $MsiPath `
    -Query 'SELECT `Name`,`DisplayName`,`ServiceType`,`StartType`,`StartName`,`Password`,`Arguments` FROM `ServiceInstall`' `
    -ColumnCount 7
Assert-True ($service.Count -eq 1) 'exactly one ServiceInstall row'
if ($service.Count -eq 1) {
    Assert-True ($service[0][0] -eq 'Yanki') 'service name is "Yanki"'
    Assert-True ($service[0][1] -eq 'Yanki') 'service display name is "Yanki"'
    Assert-True ($service[0][2] -eq '16') 'service type is ownProcess (16)'
    Assert-True ($service[0][3] -eq '2') 'service start type is auto (2)'
    Assert-True ($service[0][4] -eq '[SERVICE_ACCOUNT]') 'service account comes from SERVICE_ACCOUNT'
    Assert-True ($service[0][5] -eq '[SERVICE_PASSWORD]') 'service password comes from SERVICE_PASSWORD'
    Assert-True ($service[0][6] -match '--data-dir') 'service arguments carry --data-dir'
}

$control = Get-MsiTable -Path $MsiPath -Query 'SELECT `Name`,`Event` FROM `ServiceControl`' -ColumnCount 2
Assert-True ($control.Count -ge 1 -and $control[0][0] -eq 'Yanki') 'ServiceControl targets the Yanki service'

# ConfigType 3 = SERVICE_CONFIG_DELAYED_AUTO_START_INFO, Argument 1 = enabled.
$cfg = Get-MsiTable -Path $MsiPath -Query 'SELECT `Name`,`ConfigType`,`Argument` FROM `MsiServiceConfig`' -ColumnCount 3
Assert-True ($cfg.Count -ge 1 -and $cfg[0][1] -eq '3' -and $cfg[0][2] -eq '1') 'delayed automatic start configured'

$tables = @((Get-MsiTable -Path $MsiPath -Query 'SELECT `Name` FROM `_Tables`' -ColumnCount 1) | ForEach-Object { $_[0] })

# --- Recovery policy -------------------------------------------------------------------
# The MsiServiceConfigFailureActions table fails on Windows Server 2025 (error 1939, access
# denied) and rolls the install back, so it must not come back.
$faRows = 0
if ($tables -contains 'MsiServiceConfigFailureActions') {
    $faRows = (Get-MsiTable -Path $MsiPath -Query 'SELECT `MsiServiceConfigFailureActions` FROM `MsiServiceConfigFailureActions`' -ColumnCount 1).Count
}
Assert-True ($faRows -eq 0) "no MsiServiceConfigFailureActions rows (actual: $faRows)"

$customActions = @{}
foreach ($row in (Get-MsiTable -Path $MsiPath -Query 'SELECT `Action`,`Type`,`Source`,`Target` FROM `CustomAction`' -ColumnCount 4)) {
    $customActions[$row[0]] = $row
}
$executeSeq = @{}
foreach ($row in (Get-MsiTable -Path $MsiPath -Query 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallExecuteSequence`' -ColumnCount 3)) {
    $executeSeq[$row[0]] = $row
}
$uiSeq = @{}
foreach ($row in (Get-MsiTable -Path $MsiPath -Query 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallUISequence`' -ColumnCount 3)) {
    $uiSeq[$row[0]] = $row
}
function Get-Seq {
    param([hashtable] $Table, [string] $Action)
    if ($Table.ContainsKey($Action)) { return [int]$Table[$Action][2] }
    return -1
}

# Same policy Install-Yanki.ps1 sets with sc.exe on the script path.
$recoveryTarget = '"[System64Folder]sc.exe" failure Yanki reset= 86400 actions= restart/5000/restart/10000/restart/30000'
$ca = if ($customActions.ContainsKey('ConfigureServiceRecovery')) { $customActions['ConfigureServiceRecovery'] } else { $null }
Assert-True ($null -ne $ca) 'custom action ConfigureServiceRecovery exists'
if ($ca) {
    # 3106 = 34 (exe, path in Target, working dir from Directory) + 0x400 deferred + 0x800 no
    # impersonation; no 0x40 bit, so a non-zero sc.exe exit fails the install.
    Assert-True ($ca[1] -eq '3106') "ConfigureServiceRecovery is type 34, deferred, not impersonated, return checked (Type 3106; actual: $($ca[1]))"
    Assert-True ($ca[2] -eq 'System64Folder') "ConfigureServiceRecovery runs in System64Folder (actual: $($ca[2]))"
    Assert-True ($ca[3] -ceq $recoveryTarget) "ConfigureServiceRecovery command line is: $recoveryTarget (actual: $($ca[3]))"
}
$caSeq = Get-Seq $executeSeq 'ConfigureServiceRecovery'
$installServicesSeq = Get-Seq $executeSeq 'InstallServices'
$finalizeSeq = Get-Seq $executeSeq 'InstallFinalize'
Assert-True ($caSeq -gt $installServicesSeq -and $installServicesSeq -gt 0 -and $caSeq -lt $finalizeSeq) `
    "ConfigureServiceRecovery runs after InstallServices and before InstallFinalize (sequence $caSeq; InstallServices $installServicesSeq)"
Assert-True ($caSeq -gt 0 -and $executeSeq['ConfigureServiceRecovery'][1] -ceq 'NOT REMOVE~="ALL"') `
    'ConfigureServiceRecovery is conditioned NOT REMOVE~="ALL" (install, repair, upgrade; not uninstall)'
Assert-True (-not $uiSeq.ContainsKey('ConfigureServiceRecovery')) 'ConfigureServiceRecovery is not in the UI sequence'

# --- Failure flag ----------------------------------------------------------------------
# Same as Install-Yanki.ps1: recovery also after a stop with a non-zero exit code (the node's 4).
$flagTarget = '"[System64Folder]sc.exe" failureflag Yanki 1'
$flagCa = if ($customActions.ContainsKey('ConfigureServiceFailureFlag')) { $customActions['ConfigureServiceFailureFlag'] } else { $null }
Assert-True ($null -ne $flagCa) 'custom action ConfigureServiceFailureFlag exists'
if ($flagCa) {
    Assert-True ($flagCa[1] -eq '3106') "ConfigureServiceFailureFlag is type 34, deferred, not impersonated, return checked (Type 3106; actual: $($flagCa[1]))"
    Assert-True ($flagCa[2] -eq 'System64Folder') "ConfigureServiceFailureFlag runs in System64Folder (actual: $($flagCa[2]))"
    Assert-True ($flagCa[3] -ceq $flagTarget) "ConfigureServiceFailureFlag command line is: $flagTarget (actual: $($flagCa[3]))"
}
$flagSeq = Get-Seq $executeSeq 'ConfigureServiceFailureFlag'
Assert-True ($flagSeq -gt $caSeq -and $caSeq -gt 0 -and $flagSeq -lt $finalizeSeq) `
    "ConfigureServiceFailureFlag runs after ConfigureServiceRecovery and before InstallFinalize (sequence $flagSeq)"
Assert-True ($flagSeq -gt 0 -and $executeSeq['ConfigureServiceFailureFlag'][1] -ceq 'NOT REMOVE~="ALL"') `
    'ConfigureServiceFailureFlag is conditioned NOT REMOVE~="ALL" (install, repair, upgrade; not uninstall)'
Assert-True (-not $uiSeq.ContainsKey('ConfigureServiceFailureFlag')) 'ConfigureServiceFailureFlag is not in the UI sequence'

# --- Licence and notices ---------------------------------------------------------------
$fileNames = @((Get-MsiTable -Path $MsiPath -Query 'SELECT `FileName` FROM `File`' -ColumnCount 1) | ForEach-Object { ($_[0] -split '\|')[-1] })
foreach ($name in 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md') {
    Assert-True ($fileNames -contains $name) "$name is in the File table"
}

# --- Remembered SERVICE_ACCOUNT / DATADIR ------------------------------------------------
$registry = Get-MsiTable -Path $MsiPath -Query 'SELECT `Root`,`Key`,`Name`,`Value`,`Component_` FROM `Registry`' -ColumnCount 5
function Find-RegistryRow {
    param([string] $Name)
    # The leading comma keeps a one-row result an array of rows instead of unrolling it.
    return , @($registry | Where-Object { $_[0] -eq '2' -and $_[1] -eq 'SOFTWARE\Yanki' -and $_[2] -eq $Name })
}
$regAccount = Find-RegistryRow 'ServiceAccount'
$regDataDir = Find-RegistryRow 'DataDir'
Assert-True ($regAccount.Count -eq 1 -and $regAccount[0][3] -eq '[SERVICE_ACCOUNT]') 'HKLM\SOFTWARE\Yanki\ServiceAccount is written from [SERVICE_ACCOUNT]'
Assert-True ($regDataDir.Count -eq 1 -and $regDataDir[0][3] -eq '[DATADIR]') 'HKLM\SOFTWARE\Yanki\DataDir is written from [DATADIR]'
Assert-True (@($registry | Where-Object { $_[3] -match 'SERVICE_PASSWORD' }).Count -eq 0) 'SERVICE_PASSWORD is never written to the registry'

$rememberComponent = if ($regAccount.Count -eq 1) { $regAccount[0][4] } else { '' }
Assert-True ($regDataDir.Count -eq 1 -and $regDataDir[0][4] -eq $rememberComponent) 'both remembered values belong to one component'
$comp = @((Get-MsiTable -Path $MsiPath -Query 'SELECT `Component`,`Attributes` FROM `Component`' -ColumnCount 2) |
    Where-Object { $_[0] -eq $rememberComponent })
if ($comp.Count -eq 1) {
    $attr = [int]$comp[0][1]
    # 0x10 msidbComponentAttributesPermanent, 0x100 msidbComponentAttributes64bit.
    Assert-True (($attr -band 0x10) -ne 0) "remembered-values component $rememberComponent is permanent (Attributes $attr)"
    Assert-True (($attr -band 0x100) -ne 0) "remembered-values component $rememberComponent writes the 64-bit registry view"
}
else {
    Assert-True $false "remembered-values component found (got '$rememberComponent')"
}

$appSearch = @{}
foreach ($row in (Get-MsiTable -Path $MsiPath -Query 'SELECT `Property`,`Signature_` FROM `AppSearch`' -ColumnCount 2)) { $appSearch[$row[0]] = $row[1] }
$locators = @{}
foreach ($row in (Get-MsiTable -Path $MsiPath -Query 'SELECT `Signature_`,`Root`,`Key`,`Name`,`Type` FROM `RegLocator`' -ColumnCount 5)) { $locators[$row[0]] = $row }
foreach ($pair in @(@('SERVICE_ACCOUNT', 'ServiceAccount'), @('DATADIR', 'DataDir'))) {
    $prop = $pair[0]; $valueName = $pair[1]
    $loc = if ($appSearch.ContainsKey($prop) -and $locators.ContainsKey($appSearch[$prop])) { $locators[$appSearch[$prop]] } else { $null }
    # Type 18 = msidbLocatorTypeRawValue (2) + msidbLocatorType64bit (16).
    Assert-True ($null -ne $loc -and $loc[1] -eq '2' -and $loc[2] -eq 'SOFTWARE\Yanki' -and $loc[3] -eq $valueName -and $loc[4] -eq '18') `
        "AppSearch reads $prop from HKLM\SOFTWARE\Yanki\$valueName (64-bit, raw)"
}

# Command line beats the remembered value; LocalSystem is the default of last resort.
$expectedSetters = @(
    @('SaveCmdLineServiceAccount', 'CMDLINE_SERVICE_ACCOUNT', '[SERVICE_ACCOUNT]', 'SERVICE_ACCOUNT', 'before'),
    @('SaveCmdLineDataDir', 'CMDLINE_DATADIR', '[DATADIR]', 'DATADIR', 'before'),
    @('RestoreCmdLineServiceAccount', 'SERVICE_ACCOUNT', '[CMDLINE_SERVICE_ACCOUNT]', 'CMDLINE_SERVICE_ACCOUNT', 'after'),
    @('RestoreCmdLineDataDir', 'DATADIR', '[CMDLINE_DATADIR]', 'CMDLINE_DATADIR', 'after'),
    @('DefaultServiceAccount', 'SERVICE_ACCOUNT', 'LocalSystem', 'NOT SERVICE_ACCOUNT', 'after')
)
foreach ($e in $expectedSetters) {
    $id = $e[0]
    $c = if ($customActions.ContainsKey($id)) { $customActions[$id] } else { $null }
    # Type 51 = set property, immediate, no execution-scheduling bits (runs in both sequences).
    Assert-True ($null -ne $c -and $c[1] -eq '51' -and $c[2] -eq $e[1] -and $c[3] -ceq $e[2]) "$id sets $($e[1]) = $($e[2]) (type 51)"
    foreach ($seqName in 'InstallExecuteSequence', 'InstallUISequence') {
        $table = if ($seqName -eq 'InstallUISequence') { $uiSeq } else { $executeSeq }
        $s = Get-Seq $table $id
        $appSearchSeq = Get-Seq $table 'AppSearch'
        $positionOk = if ($e[4] -eq 'before') { $s -gt 0 -and $s -lt $appSearchSeq } else { $s -gt $appSearchSeq -and $s -lt (Get-Seq $table 'CostFinalize') }
        Assert-True ($positionOk -and $table[$id][1] -ceq $e[3]) "$seqName`: $id runs $($e[4]) AppSearch with condition '$($e[3])' (sequence $s)"
    }
}
foreach ($seqName in 'InstallExecuteSequence', 'InstallUISequence') {
    $table = if ($seqName -eq 'InstallUISequence') { $uiSeq } else { $executeSeq }
    Assert-True ((Get-Seq $table 'DefaultServiceAccount') -gt (Get-Seq $table 'RestoreCmdLineServiceAccount')) `
        "$seqName`: the LocalSystem default is applied after the command-line value is restored"
}

# The firewall has one owner, Set-YankiFirewall.ps1: the MSI must carry no firewall table.
$fwTables = @($tables | Where-Object { $_ -match 'FirewallException$' })
Assert-True ($fwTables.Count -eq 0) 'the MSI opens no firewall port'

if (-not $KeepWorkDir -and (Test-Path -LiteralPath $WorkDir)) {
    if ($PSCmdlet.ShouldProcess($WorkDir, 'Remove extraction folder')) {
        Remove-Item -LiteralPath $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# --- Service rehearsal (-RehearseService): a real install on a throw-away machine -------------

function Get-YankiServiceState {
    $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='Yanki'"
    if (-not $svc) { return $null }
    return [pscustomobject]@{ State = $svc.State; ProcessId = [int]$svc.ProcessId; ExitCode = [int]$svc.ExitCode }
}

function Wait-YankiRunning {
    param([int] $Seconds = 60)
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $state = Get-YankiServiceState
        if ($state -and $state.State -eq 'Running' -and $state.ProcessId -gt 0) { return $state }
        Start-Sleep -Milliseconds 500
    }
    return Get-YankiServiceState
}

function Invoke-ServiceRehearsal {
    $sc = "$env:SystemRoot\System32\sc.exe"
    $install = Join-Path (Split-Path -Parent $PSScriptRoot) 'Install-Yanki.ps1'
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\Yanki'
    $pingUrl = "http://127.0.0.1:$Port/api/v1/ping"

    Write-Host ''
    Write-Host '--- service rehearsal (real install) ---'
    $log = Join-Path $env:TEMP 'yanki-rehearsal-msi-install.log'
    # /norestart: with /qn msiexec would otherwise reboot the machine by itself if it decides one is needed.
    $proc = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" `
        -ArgumentList @('/i', "`"$MsiPath`"", '/qn', '/norestart', '/l*v', "`"$log`"") -Wait -PassThru
    Assert-True ($proc.ExitCode -eq 0) "msiexec /i exited with 0 (actual: $($proc.ExitCode); log: $log)"
    if ($proc.ExitCode -ne 0) { return }

    try {
        $flag = & $sc qfailureflag Yanki | Out-String
        Assert-True ($flag -match 'FAILURE_ACTIONS_ON_NONCRASH_FAILURES\s*:\s*TRUE') 'installed service: failure flag on (sc.exe qfailureflag)'
        $qf = & $sc qfailure Yanki | Out-String
        $delays = @([regex]::Matches($qf, 'RESTART -- Delay = (\d+)') | ForEach-Object { $_.Groups[1].Value })
        Assert-True (($delays -join '/') -eq '5000/10000/30000') "installed service: restart after 5 s / 10 s / 30 s (actual: '$($delays -join '/')')"

        # A lab node without SQL Server: it starts, answers ping and reports not ready, which is all the
        # service manager sees.
        & $install -AclOnly -Confirm:$false | Out-Null
        & $install -ConfigOnly -Urls "http://+:$Port" -NodeId 'rehearsal' -Confirm:$false `
            -SqlConnectionString 'Server=127.0.0.1,1;Database=YankiRehearsal;Integrated Security=true;Encrypt=false;Connect Timeout=2' | Out-Null

        Start-Service -Name Yanki
        $first = Wait-YankiRunning
        $nodeSeen = $null
        for ($i = 0; $i -lt 30 -and -not $nodeSeen; $i++) {
            try { $nodeSeen = (Invoke-RestMethod -Uri $pingUrl -TimeoutSec 5).nodeId }
            catch { Start-Sleep -Seconds 2 }
        }
        Assert-True ($null -ne $first -and $first.State -eq 'Running' -and $nodeSeen -eq 'rehearsal') `
            "the node runs as the service and answers $pingUrl (state $($first.State), node '$nodeSeen')"

        # A requested stop ends with 0 and is not restarted (the first recovery action would run after 5 s).
        Stop-Service -Name Yanki
        (Get-Service -Name Yanki).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
        Start-Sleep -Seconds 15
        $after = Get-YankiServiceState
        Assert-True ($after.State -eq 'Stopped' -and $after.ExitCode -eq 0) `
            "Stop-Service: exit code 0 and still stopped 15 s later (state $($after.State), exit code $($after.ExitCode))"

        # A node that fails while running ends with exit code 4 and the service manager starts it again.
        if (-not $FaultDrill) {
            Assert-True $false ('exit code 4 restarts the service: NOT PROVEN. yanki.exe has no way yet to make a running node ' +
                'fail on purpose; pass -FaultDrill NAME=VALUE once it has one (docs/pilot.md).')
            return
        }
        New-ItemProperty -Path $serviceKey -Name Environment -PropertyType MultiString -Value @($FaultDrill) -Force | Out-Null
        try {
            Start-Service -Name Yanki
            $started = Wait-YankiRunning
            $firstProcess = if ($started) { $started.ProcessId } else { 0 }
            $sawFailure = $false
            $restarted = $null
            $deadline = (Get-Date).AddSeconds(120)
            while ((Get-Date) -lt $deadline -and -not $restarted) {
                $state = Get-YankiServiceState
                if (-not $state) { break }
                if ($state.State -ne 'Running' -and $state.ExitCode -eq 4) { $sawFailure = $true }
                if ($sawFailure -and $state.State -eq 'Running' -and $state.ProcessId -gt 0 -and $state.ProcessId -ne $firstProcess) {
                    $restarted = $state
                }
                Start-Sleep -Milliseconds 250
            }
            Assert-True $sawFailure 'the failing node ended the service with exit code 4'
            Assert-True ($null -ne $restarted) 'the service manager started the service again in a new process (failure flag and recovery action)'
        }
        finally {
            Remove-ItemProperty -Path $serviceKey -Name Environment -ErrorAction SilentlyContinue
            Stop-Service -Name Yanki -ErrorAction SilentlyContinue
        }
    }
    finally {
        Stop-Service -Name Yanki -ErrorAction SilentlyContinue
        $proc = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList @('/x', "`"$MsiPath`"", '/qn', '/norestart') -Wait -PassThru
        Assert-True ($proc.ExitCode -eq 0) "msiexec /x exited with 0 (actual: $($proc.ExitCode))"
    }
}

if ($RehearseService) {
    if ($script:Failures.Count -gt 0) {
        Write-Host 'Service rehearsal skipped: the checks above failed.'
    }
    elseif ($PSCmdlet.ShouldProcess('Yanki service', 'Install the MSI for real and rehearse the service')) {
        Invoke-ServiceRehearsal
    }
}

Write-Host ''
if ($script:Failures.Count -gt 0) {
    Write-Host "FAILED: $($script:Failures.Count) check(s)."
    $script:Failures | ForEach-Object { Write-Host "  - $_" }
    exit 1
}
Write-Host 'All MSI checks passed.'
