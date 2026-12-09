<#
.SYNOPSIS
    Real-install acceptance smoke for a Yanki node: the M0 exit criterion "a service
    installed with msiexec answers /api/v1/ping", plus the same check for the script path.

.DESCRIPTION
    STATUS: executed on 2026-11-25 on a lab VM (Windows Server 2025 Datacenter,
    domain member, service as LocalSystem, SQL Server 2022 on another VM), driven over
    PowerShell Direct, with the upgrade sub-leg; all checks passed (docs/plan-v1.md,
    "M0 durumu"). The checks added in M3 (failure flag, clean stop without restart, the fault
    drill's restart, index directory ACL, msalruntime.dll, licence and notices) ran on a lab VM
    (Windows Server 2025, SQL Server 2022) on 2026-12-08 with the upgrade sub-leg; all passed
    (docs/m4-measurements.md, section 9.2). It
    installs and removes a Windows service, firewall rules and an event
    log source, so run it only on a throw-away VM, elevated, with -AcknowledgeServiceInstall.
    The machine must not already have a "Yanki" service or an HKLM\SOFTWARE\Yanki key.

    Script leg: Install-Yanki.ps1 -WhatIf with a relative -InstallDir names the full path it
    resolved (M4) -> Install-Yanki.ps1 -Roles api worker through powershell.exe -File is refused
    at binding (M4) -> Install-Yanki.ps1 (publish output, http-only lab URL on -Port, NodeId
    smoke-script) exits 0, i.e. its own readiness wait saw /readyz answer ready (exit code 2
    is "installed, not ready", M4) -> GET /readyz answers 200 -> sc.exe qc / qfailure / qfailureflag show delayed auto start, three
    restarts and the failure flag -> GET /api/v1/ping returns the node id -> the index
    directory has a protected ACL without BUILTIN\Users, msalruntime.dll is not installed,
    LICENSE.txt and THIRD-PARTY-NOTICES.md are -> a second install run leaves
    appsettings.json byte-identical and the service running -> Stop-Service ends with exit
    code 0 and the service is still stopped 15 s later -> the fault drill
    (Invoke-YankiFaultDrill.ps1): the node fails on purpose, the service manager records exit
    code 1067 (the node's process ends with 4) and starts the service again in a new process, the node log names the drill, and
    the requested stop of the restarted node ends with 0 and is not restarted ->
    Uninstall-Yanki.ps1 -RemoveData.

    MSI leg: msiexec /i /qn exits 0 with the service stopped -> sc.exe qc / qfailure /
    qfailureflag show delayed auto start, restart after 5 s / 10 s / 30 s and the failure
    flag; LocalSystem and the default --data-dir are registered and remembered under
    HKLM\SOFTWARE\Yanki -> Install-Yanki.ps1 -AclOnly and -ConfigOnly (NodeId smoke-msi) ->
    yanki migrate -> Start-Service -> ping -> /readyz answers 200 -> Stop-Service (exit code 0, no restart) ->
    msiexec /x (the remembered values stay).

    The restart after a failure is checked on the script path above and, for the MSI, by
    msi\Test-Msi.ps1 -RehearseService; both use the same drill.

    MSI upgrade sub-leg (only with -UpgradeMsiPath): msiexec /i of -MsiPath with
    SERVICE_ACCOUNT=NT AUTHORITY\NetworkService and DATADIR=C:\YankiSmokeData -> msiexec /i
    of -UpgradeMsiPath with neither property -> one product of the higher version, same
    account, same --data-dir, recovery policy and delayed start still set -> msiexec /x.
    The service is not started in this sub-leg.

    DATADIR (%ProgramData%\Yanki, C:\YankiSmokeData) and HKLM\SOFTWARE\Yanki are permanent
    and are left behind; every msiexec call uses /norestart.

    Prints one PASS/FAIL line per check and exits 1 on the first failed step.

.PARAMETER SqlConnectionString
    Connection string the node uses. Prepare the database first, as docs/operations.md 4.1
    says (the DBA creates it empty and gives the service account, here the machine account
    DOMAIN\MACHINE$ of LocalSystem, a user with db_datareader and db_datawriter): the
    readiness checks need the service to log in. The installing account runs `yanki migrate`.

.PARAMETER PublishDir
    Publish output for the script leg. Default <repo>\artifacts\publish.
    Install-Yanki.ps1 takes LICENSE.txt and THIRD-PARTY-NOTICES.md from it, or from the
    repository root when the whole repository is on the VM; with neither the install stops.

.PARAMETER MsiPath
    MSI for the MSI leg. Default the newest <repo>\artifacts\Yanki.Server-*.msi.

.PARAMETER Port
    HTTP port of the lab URL. Default 18080.

.PARAMETER UpgradeMsiPath
    Enables the MSI upgrade sub-leg: a second MSI with a higher ProductVersion than
    -MsiPath, e.g. from Build-Msi.ps1 -Version 0.1.1 -SkipPublish. Pass -MsiPath explicitly
    as well, since its default (the newest MSI) may then be the upgrade MSI.

.PARAMETER AcknowledgeServiceInstall
    Required: confirms that this machine may get a Yanki service installed and removed.

.EXAMPLE
    .\Test-YankiInstall.ps1 -AcknowledgeServiceInstall `
        -SqlConnectionString 'Server=sql01;Database=YankiSmoke;Integrated Security=true;Encrypt=true;TrustServerCertificate=true'

.EXAMPLE
    .\Test-YankiInstall.ps1 -AcknowledgeServiceInstall -SqlConnectionString '...' `
        -MsiPath ..\..\artifacts\Yanki.Server-0.1.0.msi -UpgradeMsiPath ..\..\artifacts\Yanki.Server-0.1.1.msi
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $SqlConnectionString,
    [string] $PublishDir,
    [string] $MsiPath,
    [ValidateRange(1024, 65535)][int] $Port = 18080,
    [string] $UpgradeMsiPath,
    [switch] $AcknowledgeServiceInstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Install = Join-Path $PSScriptRoot 'Install-Yanki.ps1'
$Uninstall = Join-Path $PSScriptRoot 'Uninstall-Yanki.ps1'
$FaultDrill = Join-Path $PSScriptRoot 'Invoke-YankiFaultDrill.ps1'
$Url = "http://+:$Port"
$PingUrl = "http://127.0.0.1:$Port/api/v1/ping"
$ReadyUrl = "http://127.0.0.1:$Port/readyz"
$ScriptDataDir = Join-Path $env:ProgramData 'YankiSmoke'
$MsiDataDir = Join-Path $env:ProgramData 'Yanki'
$UpgradeDataDir = 'C:\YankiSmokeData'
$UpgradeAccount = 'NT AUTHORITY\NetworkService'
$RememberKey = 'HKLM:\SOFTWARE\Yanki'
$script:Failed = 0

function Write-Check {
    param([Parameter(Mandatory)][bool] $Condition, [Parameter(Mandatory)][string] $Message)
    if ($Condition) { Write-Host "PASS  $Message" }
    else { Write-Host "FAIL  $Message"; $script:Failed++ }
}

function Assert-Step {
    param([Parameter(Mandatory)][string] $Leg)
    if ($script:Failed -gt 0) { throw "$Leg leg stopped after a failed check." }
}

function Test-Ping {
    param([Parameter(Mandatory)][string] $NodeId)
    $nodeSeen = $null
    for ($i = 0; $i -lt 30 -and -not $nodeSeen; $i++) {
        try { $nodeSeen = (Invoke-RestMethod -Uri $PingUrl -TimeoutSec 5).nodeId }
        catch { Start-Sleep -Seconds 2 }
    }
    Write-Check ($nodeSeen -eq $NodeId) "GET $PingUrl returns nodeId '$NodeId' (got '$nodeSeen')"
}

# Ready, not only running: the service account can log in to SQL and every readiness check passes.
function Test-Ready {
    param([Parameter(Mandatory)][string] $When)
    $status = 0
    for ($i = 0; $i -lt 30 -and $status -ne 200; $i++) {
        try { $status = [int](Invoke-WebRequest -Uri $ReadyUrl -UseBasicParsing -TimeoutSec 5).StatusCode }
        catch { Start-Sleep -Seconds 2 }
    }
    Write-Check ($status -eq 200) "GET $ReadyUrl answers 200 (ready) $When"
}

function Test-Running {
    param([Parameter(Mandatory)][string] $When)
    $svc = Get-Service -Name Yanki -ErrorAction SilentlyContinue
    Write-Check ($null -ne $svc -and $svc.Status -eq 'Running') "service Yanki is running $When"
}

function Invoke-Msiexec {
    param([Parameter(Mandatory)][string[]] $Arguments)
    return (Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $Arguments -Wait -PassThru).ExitCode
}

# The failure flag: recovery actions also after a stop with a non-zero exit code (the node's 4).
function Test-FailureFlag {
    param([Parameter(Mandatory)][string] $When)
    $flag = & "$env:SystemRoot\System32\sc.exe" qfailureflag Yanki | Out-String
    Write-Check ($flag -match 'FAILURE_ACTIONS_ON_NONCRASH_FAILURES\s*:\s*TRUE') "sc.exe qfailureflag: TRUE $When"
}

# Delayed auto start, the 5 s / 10 s / 30 s restart policy and the failure flag, as sc.exe reports them.
function Test-ServiceStartAndRecovery {
    param([Parameter(Mandatory)][string] $When)
    $qc = & "$env:SystemRoot\System32\sc.exe" qc Yanki | Out-String
    Write-Check ($qc -match 'AUTO_START\s+\(DELAYED\)') "sc.exe qc: Automatic (Delayed Start) $When"
    $qf = & "$env:SystemRoot\System32\sc.exe" qfailure Yanki | Out-String
    $delays = @([regex]::Matches($qf, 'RESTART -- Delay = (\d+)') | ForEach-Object { $_.Groups[1].Value })
    Write-Check (($delays -join '/') -eq '5000/10000/30000' -and $qf -match 'RESET_PERIOD[^:]*:\s*86400') `
        "sc.exe qfailure: restart after 5 s / 10 s / 30 s, reset 86400 s $When (got '$($delays -join '/')')"
    Test-FailureFlag -When $When
}

# A stop the operator asks for ends with 0 and must not be restarted: the first recovery action
# would run after 5 s, so the service is watched three times as long.
function Test-CleanStopNotRestarted {
    param([Parameter(Mandatory)][string] $When)
    Stop-Service -Name Yanki
    (Get-Service -Name Yanki).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
    Start-Sleep -Seconds 15
    $svc = Get-Service -Name Yanki
    $exit = (Get-CimInstance -ClassName Win32_Service -Filter "Name='Yanki'").ExitCode
    Write-Check ($svc.Status -eq 'Stopped' -and $exit -eq 0) `
        "Stop-Service: exit code 0 and still stopped 15 s later, no recovery restart $When (status $($svc.Status), exit code $exit)"
}

# Logon account and the --data-dir argument of the registered service.
function Get-YankiServiceIdentity {
    $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='Yanki'"
    if (-not $svc) { return $null }
    $dataDir = if ($svc.PathName -match '--data-dir\s+"([^"]*)"') { $Matches[1] } else { '' }
    return [pscustomobject]@{ Account = $svc.StartName; DataDir = $dataDir; PathName = $svc.PathName }
}

# DisplayVersion values of the installed "Yanki Server" products (ARP entries).
function Get-YankiProductVersion {
    return @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Yanki Server' } |
        ForEach-Object { $_.DisplayVersion })
}

function Get-MsiProductVersion {
    param([Parameter(Mandatory)][string] $Path)
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
    try {
        $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database,
            @("SELECT ``Value`` FROM ``Property`` WHERE ``Property``='ProductVersion'"))
        $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        $value = [string]$record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @(1))
        $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
        return $value
    }
    finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
    }
}

# --- preconditions ----------------------------------------------------------------------

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Test-YankiInstall.ps1 must run elevated.'
}
if (-not $AcknowledgeServiceInstall) {
    throw 'This script installs and removes the Yanki service. Run it on a throw-away VM with -AcknowledgeServiceInstall.'
}
if (Get-Service -Name Yanki -ErrorAction SilentlyContinue) {
    throw 'A Yanki service already exists on this machine; use a clean VM.'
}
if (-not $PublishDir) { $PublishDir = Join-Path $RepoRoot 'artifacts\publish' }
if (-not $MsiPath) {
    $MsiPath = Get-ChildItem -Path (Join-Path $RepoRoot 'artifacts') -Filter 'Yanki.Server-*.msi' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $MsiPath -or -not (Test-Path -LiteralPath $MsiPath)) { throw 'No MSI found; run msi\Build-Msi.ps1 or pass -MsiPath.' }
$MsiPath = (Resolve-Path -LiteralPath $MsiPath).Path
if (Test-Path -LiteralPath $RememberKey) {
    throw "$RememberKey exists (values remembered by an earlier MSI install); use a clean VM."
}
if ($UpgradeMsiPath) {
    if (-not (Test-Path -LiteralPath $UpgradeMsiPath)) { throw "Upgrade MSI not found: $UpgradeMsiPath" }
    $UpgradeMsiPath = (Resolve-Path -LiteralPath $UpgradeMsiPath).Path
    $baseVersion = [version](Get-MsiProductVersion -Path $MsiPath)
    $upgradeVersion = [version](Get-MsiProductVersion -Path $UpgradeMsiPath)
    if ($upgradeVersion -le $baseVersion) {
        throw "-UpgradeMsiPath must be a higher version than -MsiPath ($upgradeVersion <= $baseVersion); build it with Build-Msi.ps1 -Version <higher> -SkipPublish."
    }
    if (Test-Path -LiteralPath $UpgradeDataDir) { throw "$UpgradeDataDir already exists; use a clean VM." }
}

try {
    # --- script leg ---------------------------------------------------------------------
    Write-Host "--- script leg (Install-Yanki.ps1, DataDir $ScriptDataDir) ---"
    $installArgs = @{
        SourceDir = $PublishDir; DataDir = $ScriptDataDir; Urls = $Url; NodeId = 'smoke-script'
        SqlConnectionString = $SqlConnectionString; Confirm = $false
    }
    # A relative -InstallDir is resolved against the current location before anything uses it (m4-lab2-findings; the
    # laboratory once had a stray role bound to -InstallDir by position). -WhatIf: nothing is installed by this run.
    Push-Location $env:TEMP
    try {
        $relative = (& $Install @installArgs -InstallDir 'YankiRelative' -WhatIf 6>&1 | Out-String)
    }
    finally {
        Pop-Location
    }
    $expectedDir = Join-Path $env:TEMP 'YankiRelative'
    Write-Check ($relative.Contains("using $expectedDir") -and $relative.Contains("InstallDir      $expectedDir")) `
        "Install-Yanki.ps1 -InstallDir YankiRelative -WhatIf takes and names the full path $expectedDir"
    Write-Check (-not (Test-Path -LiteralPath $expectedDir)) 'the -WhatIf run created no folder'

    # The laboratory's own words through powershell.exe -File: a second role without a comma used to bind to -InstallDir
    # by position. Every parameter is named now, so the run is refused at binding, before the script does anything.
    $hostExe = (Get-Process -Id $PID).Path
    Push-Location $env:TEMP
    try {
        $stray = (& $hostExe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Install -Roles api worker -WhatIf 2>&1 | Out-String)
        $strayExit = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
    Write-Check ($strayExit -ne 0 -and $stray.Contains('PositionalParameterNotFound') -and -not (Test-Path -LiteralPath (Join-Path $env:TEMP 'worker'))) `
        "Install-Yanki.ps1 -Roles api worker through -File is refused at binding (exit $strayExit) and creates no folder"
    Assert-Step 'script'

    & $Install @installArgs
    Write-Check ($LASTEXITCODE -eq 0) "Install-Yanki.ps1 exits 0: installed and ready (got $LASTEXITCODE; 2 = installed, not ready)"
    Test-Running 'after the first install'
    Test-Ready 'after the first install'

    $qc = & "$env:SystemRoot\System32\sc.exe" qc Yanki | Out-String
    Write-Check ($qc -match 'AUTO_START\s+\(DELAYED\)') 'sc.exe qc: Automatic (Delayed Start)'
    Write-Check ($qc -notmatch '--role') 'sc.exe qc: no --role on the command line'
    $qf = & "$env:SystemRoot\System32\sc.exe" qfailure Yanki | Out-String
    Write-Check (([regex]::Matches($qf, 'RESTART')).Count -eq 3 -and $qf -match '5000' -and $qf -match '10000' -and $qf -match '30000') `
        'sc.exe qfailure: restart after 5 s / 10 s / 30 s'
    Test-FailureFlag -When 'after the first install'
    Test-Ping -NodeId 'smoke-script'
    $indexAcl = Get-Acl -LiteralPath (Join-Path $ScriptDataDir 'index')
    $usersSid = New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)
    $usersRead = @($indexAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
            Where-Object { $_.IdentityReference -eq $usersSid -and $_.AccessControlType -eq 'Allow' })
    Write-Check ($indexAcl.AreAccessRulesProtected -and $usersRead.Count -eq 0) 'index directory: protected ACL, no BUILTIN\Users access'
    Write-Check (-not (Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'Yanki\msalruntime.dll'))) 'msalruntime.dll not installed'
    Write-Check ((Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'Yanki\THIRD-PARTY-NOTICES.md')) -and
        (Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'Yanki\LICENSE.txt'))) 'LICENSE.txt and THIRD-PARTY-NOTICES.md installed'
    Assert-Step 'script'

    $configPath = Join-Path $ScriptDataDir 'appsettings.json'
    $hashBefore = (Get-FileHash -LiteralPath $configPath).Hash
    & $Install @installArgs
    Write-Check ((Get-FileHash -LiteralPath $configPath).Hash -eq $hashBefore) 'second install run leaves appsettings.json byte-identical'
    Test-Running 'after the second install'
    Test-Ping -NodeId 'smoke-script'
    Test-CleanStopNotRestarted -When '(script install)'
    Assert-Step 'script'

    # The node fails on purpose (the fault drill, in the service's environment for this step only).
    $drill = & $FaultDrill -DataDir $ScriptDataDir -Confirm:$false
    Write-Check $drill.FailedWithCode1067 "fault drill: the service ended with exit code 1067 (last stopped exit code seen: $($drill.ObservedExitCode))"
    Write-Check $drill.Restarted 'fault drill: the service manager started the service again in a new process'
    Write-Check ($drill.LogNamesDrill -eq $true) 'fault drill: the node log names the drill as the failed service (events 3853 and 3851)'
    Write-Check ($drill.CleanStopExitCode -eq 0 -and $drill.CleanStopStayed) `
        "fault drill: Stop-Service of the restarted node ends with 0 and is not restarted (exit code $($drill.CleanStopExitCode))"
    foreach ($line in $drill.ScmEvents) { Write-Host "      System log: $line" }
    Assert-Step 'script'

    & $Uninstall -DataDir $ScriptDataDir -RemoveData -Confirm:$false
    Write-Check ($null -eq (Get-Service -Name Yanki -ErrorAction SilentlyContinue)) 'Uninstall-Yanki.ps1 removed the service'
    Assert-Step 'script'

    # --- MSI leg ------------------------------------------------------------------------
    Write-Host "--- MSI leg ($MsiPath) ---"
    $log = Join-Path $env:TEMP 'yanki-smoke-msi-install.log'
    # /norestart: with /qn msiexec would otherwise reboot the VM by itself if it decides one is needed.
    $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", '/qn', '/norestart', '/l*v', "`"$log`"")
    Write-Check ($code -eq 0) "msiexec /i /qn exits 0 (got $code; log $log)"
    $svc = Get-Service -Name Yanki -ErrorAction SilentlyContinue
    Write-Check ($null -ne $svc -and $svc.Status -eq 'Stopped') 'service Yanki registered and stopped after msiexec'
    Assert-Step 'MSI'
    Test-ServiceStartAndRecovery -When 'after msiexec /i'
    $id = Get-YankiServiceIdentity
    $expectedDataDir = "$MsiDataDir\."
    Write-Check ($id.Account -eq 'LocalSystem' -and $id.DataDir -eq $expectedDataDir) `
        "default identity: LocalSystem, --data-dir '$expectedDataDir' (got '$($id.Account)', '$($id.DataDir)')"
    $remembered = Get-ItemProperty -LiteralPath $RememberKey -ErrorAction SilentlyContinue
    Write-Check ($null -ne $remembered -and $remembered.ServiceAccount -eq 'LocalSystem' -and $remembered.DataDir -eq "$MsiDataDir\") `
        "$RememberKey remembers LocalSystem and $MsiDataDir\"
    Assert-Step 'MSI'

    & $Install -AclOnly -Confirm:$false
    & $Install -ConfigOnly -Urls $Url -NodeId 'smoke-msi' -SqlConnectionString $SqlConnectionString -Confirm:$false
    $exe = Join-Path $env:ProgramFiles 'Yanki\yanki.exe'
    & $exe migrate --data-dir $MsiDataDir
    Write-Check ($LASTEXITCODE -eq 0) "yanki migrate exits 0 (got $LASTEXITCODE)"
    Assert-Step 'MSI'

    Start-Service -Name Yanki
    Test-Running 'after Start-Service'
    Test-Ping -NodeId 'smoke-msi'
    Test-Ready 'after Start-Service (MSI install)'
    Assert-Step 'MSI'

    # The MSI's own service stop waits at most 30 s, less than the node's drain
    # (DrainSeconds, 30 by default, plus shutdown); Stop-Service waits it out.
    Test-CleanStopNotRestarted -When '(MSI install)'
    Assert-Step 'MSI'
    $code = Invoke-Msiexec @('/x', "`"$MsiPath`"", '/qn', '/norestart')
    Write-Check ($code -eq 0) "msiexec /x /qn exits 0 (got $code)"
    Write-Check ($null -eq (Get-Service -Name Yanki -ErrorAction SilentlyContinue)) 'msiexec /x removed the service'
    Write-Check (Test-Path -LiteralPath $RememberKey) "msiexec /x keeps $RememberKey (permanent, like DATADIR)"
    Assert-Step 'MSI'

    # --- MSI upgrade sub-leg (optional) -------------------------------------------------
    # The upgrade passes neither SERVICE_ACCOUNT nor DATADIR: the remembered values must
    # survive the major upgrade. The service is not started in this sub-leg.
    if ($UpgradeMsiPath) {
        Write-Host "--- MSI upgrade sub-leg ($MsiPath -> $UpgradeMsiPath) ---"
        $log = Join-Path $env:TEMP 'yanki-smoke-msi-upgrade-base.log'
        $code = Invoke-Msiexec @('/i', "`"$MsiPath`"", "SERVICE_ACCOUNT=`"$UpgradeAccount`"", "DATADIR=`"$UpgradeDataDir`"",
            '/qn', '/norestart', '/l*v', "`"$log`"")
        Write-Check ($code -eq 0) "msiexec /i base with SERVICE_ACCOUNT='$UpgradeAccount' DATADIR='$UpgradeDataDir' exits 0 (got $code; log $log)"
        Assert-Step 'MSI upgrade'
        $expectedDataDir = "$UpgradeDataDir\."
        $before = Get-YankiServiceIdentity
        Write-Check ($null -ne $before -and $before.Account -eq $UpgradeAccount -and $before.DataDir -eq $expectedDataDir) `
            "base install: account '$UpgradeAccount', --data-dir '$expectedDataDir' (got '$($before.Account)', '$($before.DataDir)')"
        Test-ServiceStartAndRecovery -When 'after the base install'
        Assert-Step 'MSI upgrade'

        $log = Join-Path $env:TEMP 'yanki-smoke-msi-upgrade.log'
        $code = Invoke-Msiexec @('/i', "`"$UpgradeMsiPath`"", '/qn', '/norestart', '/l*v', "`"$log`"")
        Write-Check ($code -eq 0) "msiexec /i upgrade without SERVICE_ACCOUNT/DATADIR exits 0 (got $code; log $log)"
        Assert-Step 'MSI upgrade'
        $versions = @(Get-YankiProductVersion)
        Write-Check ($versions.Count -eq 1 -and $versions[0] -eq $upgradeVersion.ToString()) `
            "exactly one Yanki Server product installed, version $upgradeVersion (got '$($versions -join ', ')')"
        $after = Get-YankiServiceIdentity
        Write-Check ($null -ne $after -and $after.Account -eq $UpgradeAccount) `
            "upgrade keeps the service account '$UpgradeAccount' (got '$($after.Account)')"
        Write-Check ($null -ne $after -and $after.DataDir -eq $expectedDataDir) `
            "upgrade keeps --data-dir '$expectedDataDir' (got '$($after.DataDir)'; $($after.PathName))"
        Test-ServiceStartAndRecovery -When 'after the upgrade'
        $svc = Get-Service -Name Yanki -ErrorAction SilentlyContinue
        Write-Check ($null -ne $svc -and $svc.Status -eq 'Stopped') 'service Yanki stopped after the upgrade (the MSI never starts it)'
        Assert-Step 'MSI upgrade'

        $code = Invoke-Msiexec @('/x', "`"$UpgradeMsiPath`"", '/qn', '/norestart')
        Write-Check ($code -eq 0) "msiexec /x upgrade /qn exits 0 (got $code)"
        Write-Check ($null -eq (Get-Service -Name Yanki -ErrorAction SilentlyContinue)) 'msiexec /x removed the upgraded service'
        Write-Check (@(Get-YankiProductVersion).Count -eq 0) 'no Yanki Server product left installed'
    }
}
catch {
    Write-Host "FAIL  $($_.Exception.Message)"
    $script:Failed++
}

Write-Host ''
if ($script:Failed -gt 0) {
    Write-Host "Install smoke FAILED ($($script:Failed) failure(s)). Logs: $ScriptDataDir\logs, $MsiDataDir\logs, Application event log (source Yanki)."
    exit 1
}
Write-Host 'Install smoke PASSED.'
