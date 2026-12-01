<#
.SYNOPSIS
    Restart rehearsal: makes the installed Yanki service fail once on purpose and watches the
    service manager restart it. A throw-away machine only (a CI runner or a lab VM).

.DESCRIPTION
    Uses the node's fault drill, Yanki:Operations:FaultDrillAfterSeconds (docs/configuration.md):
    a node with it set fails that many seconds after it started, through the path a failed
    background service takes, and ends with process exit code 4. The drill is set as the environment
    variable YANKI_Operations__FaultDrillAfterSeconds in the service's own environment (the
    Environment value of HKLM\SYSTEM\CurrentControlSet\Services\Yanki), never in a
    configuration file, and removed again before this script returns (an earlier Environment
    value is restored as it was).

    With the service stopped, the script:
      1. sets the variable and starts the service;
      2. watches Win32_Service until the service is Stopped with exit code 1067 (the code the
         node reports to the service manager for a failure, ERROR_PROCESS_ABORTED; the process
         itself still ends with 4), then until it is Running again in a new process (the
         failure flag and the first recovery action, 5 s);
      3. removes the variable and stops the service; the requested stop must end with exit
         code 0 and the service must still be stopped 15 s later (no recovery restart);
      4. reads the node's log (<DataDir>\logs) for the drill's event 3853 and the exit
         monitor's 3851, and the System log entries Service Control Manager wrote for the
         service meanwhile (7023, 7024, 7031, 7034), so the text an administrator sees is on
         record.

    It returns one object with what it saw; Test-Msi.ps1 -RehearseService and
    Test-YankiInstall.ps1 turn it into checks. It changes nothing else.

.PARAMETER Seconds
    The drill's delay after the node started. Default 10.

.PARAMETER DataDir
    The service's data directory, for the node log. Without it the log is not read.

.PARAMETER TimeoutSeconds
    How long to wait for the failure and the restart together. Default 180 (the node drains
    for Yanki:Server:DrainSeconds, 30 s by default, before it ends).

.EXAMPLE
    .\Invoke-YankiFaultDrill.ps1 -DataDir C:\ProgramData\Yanki -Confirm:$false
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [ValidateRange(1, 300)][int] $Seconds = 10,
    [string] $DataDir,
    [ValidateRange(30, 900)][int] $TimeoutSeconds = 180
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ServiceName = 'Yanki'
$ServiceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
$Variable = 'YANKI_Operations__FaultDrillAfterSeconds'
# What the node reports to the service manager for a failure (HostExitMonitor.ServiceFailedWin32ExitCode):
# ERROR_PROCESS_ABORTED, whose system text is true; the process exit code (4) reads "cannot open the file".
$ServiceFailedExitCode = 1067

function Get-ServiceState {
    $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'"
    if (-not $svc) { return $null }
    return [pscustomobject]@{ State = [string]$svc.State; ProcessId = [int]$svc.ProcessId; ExitCode = [int]$svc.ExitCode }
}

# Reads a log file the running node still writes to.
function Read-SharedText {
    param([Parameter(Mandatory)][string] $Path)
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        $reader = New-Object IO.StreamReader($stream)
        return $reader.ReadToEnd()
    }
    finally {
        $stream.Dispose()
    }
}

$state = Get-ServiceState
if (-not $state) { throw "No $ServiceName service on this machine." }
if ($state.State -ne 'Stopped') { throw "Stop the $ServiceName service first (state: $($state.State))." }

$result = [pscustomobject]@{
    FailedWithCode1067 = $false
    ObservedExitCode   = $null
    Restarted          = $false
    CleanStopExitCode  = $null
    CleanStopStayed    = $false
    LogNamesDrill      = $null
    ScmEvents          = @()
}

if (-not $PSCmdlet.ShouldProcess($ServiceName, "Fail the service on purpose ($Variable=$Seconds) and watch the restart")) {
    return
}

$previous = (Get-ItemProperty -Path $ServiceKey -Name Environment -ErrorAction SilentlyContinue)
$previousValue = if ($previous) { @($previous.Environment) } else { $null }
$drillValue = @($previousValue | Where-Object { $_ -and $_ -notlike "$Variable=*" }) + "$Variable=$Seconds"
$started = Get-Date

New-ItemProperty -Path $ServiceKey -Name Environment -PropertyType MultiString -Value $drillValue -Force | Out-Null
try {
    Start-Service -Name $ServiceName
    $first = Get-ServiceState
    $firstProcess = if ($first) { $first.ProcessId } else { 0 }

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline -and -not $result.Restarted) {
        $now = Get-ServiceState
        if (-not $now) { break }
        if ($now.State -eq 'Stopped') {
            $result.ObservedExitCode = $now.ExitCode
            if ($now.ExitCode -eq $ServiceFailedExitCode) { $result.FailedWithCode1067 = $true }
        }
        if ($result.FailedWithCode1067 -and $now.State -eq 'Running' -and $now.ProcessId -gt 0 -and $now.ProcessId -ne $firstProcess) {
            $result.Restarted = $true
        }
        Start-Sleep -Milliseconds 250
    }
}
finally {
    if ($null -ne $previousValue) {
        New-ItemProperty -Path $ServiceKey -Name Environment -PropertyType MultiString -Value $previousValue -Force | Out-Null
    }
    else {
        Remove-ItemProperty -Path $ServiceKey -Name Environment -ErrorAction SilentlyContinue
    }
}

# A requested stop of the restarted node: 0, and no recovery restart (the first would come after 5 s).
if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') {
    Stop-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
    $stopped = Get-ServiceState
    $result.CleanStopExitCode = $stopped.ExitCode
    Start-Sleep -Seconds 15
    $later = Get-ServiceState
    $result.CleanStopStayed = ($later.State -eq 'Stopped' -and $later.ExitCode -eq 0)
}

if ($DataDir) {
    $logs = @(Get-ChildItem -LiteralPath (Join-Path $DataDir 'logs') -Filter '*.log' -File -ErrorAction SilentlyContinue |
            Where-Object { $_.LastWriteTime -ge $started.AddMinutes(-1) })
    $text = ($logs | ForEach-Object { Read-SharedText -Path $_.FullName }) -join "`n"
    # 3853: the drill fires; 3851: the exit monitor names the failed service and the exit code.
    $result.LogNamesDrill = ($text -match '"Id":3853') -and ($text -match '"Service":"FaultDrillService"')
}

$events = @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $started } -ErrorAction SilentlyContinue |
        Where-Object { $_.Id -in 7023, 7024, 7031, 7034 -and $_.Message -match $ServiceName } |
        Sort-Object TimeCreated)
$result.ScmEvents = @($events | ForEach-Object { '{0} {1}: {2}' -f $_.TimeCreated.ToString('HH:mm:ss'), $_.Id, ($_.Message -replace '\s+', ' ').Trim() })

return $result
