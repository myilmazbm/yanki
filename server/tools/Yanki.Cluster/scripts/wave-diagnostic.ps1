# The reconnect-wave diagnostic of docs/m3-measurements.md 5.6/5.7 (m3-measure, 2026-12-01): one item-3 load with the wave
# at 12 min of steady state, SQL confined by a job object, and two plan-cache/wait snapshots of the cluster's own LocalDB
# instance (8 s before the wave and 150 s after it) with their delta. Not a recorded run.
#
# -ClusterExe names the yanki-cluster.exe of the build under test (its sibling yanki.exe and yanki-wsload are used); the
# generator must carry the waveSplit report (b5debf8, on M2's closing build cherry-picked with Ticks.Of replaced by
# Stopwatch arithmetic). The cluster must exist (yanki-cluster up) and YANKILOAD_RUN_SECRET must be set.
param(
    [Parameter(Mandatory)] [string] $ClusterExe,
    [Parameter(Mandatory)] [string] $Root,          # the cluster folder (holds cluster.json)
    [Parameter(Mandatory)] [string] $Out,           # a new folder for this run's files
    [string] $SqlMask = '0xFF00',                   # logical processors of SQL Server
    [switch] $Search                                # load --search (main's build with search processes up)
)
$ErrorActionPreference = 'Stop'
$desc = Get-Content (Join-Path $Root 'cluster.json') -Raw | ConvertFrom-Json
$instance = "(localdb)\$($desc.database.localDbInstance)"
$database = $desc.database.name
New-Item -ItemType Directory -Force $Out | Out-Null

# SQL Server confined by a job object (LocalDB ignores ALTER SERVER CONFIGURATION ... PROCESS AFFINITY and undoes a
# process mask set from outside; a job's affinity is kept by the kernel). Read back before and after.
sqllocaldb start $desc.database.localDbInstance | Out-Null
$sqlPid = [int](sqlcmd -S $instance -E -C -h -1 -Q "SET NOCOUNT ON; SELECT CAST(SERVERPROPERTY('ProcessID') AS int)").Trim()
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WaveJob {
  [StructLayout(LayoutKind.Sequential)]
  struct BASIC { public long A; public long B; public uint LimitFlags; public UIntPtr MinWs; public UIntPtr MaxWs; public uint Active; public UIntPtr Affinity; public uint Priority; public uint Scheduling; }
  [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr a, string name);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool SetInformationJobObject(IntPtr job, int cls, ref BASIC info, int len);
  [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool CloseHandle(IntPtr h);
  public static string Confine(int pid, ulong mask) {
    IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
    var info = new BASIC { LimitFlags = 0x10, Affinity = new UIntPtr(mask) };
    if (!SetInformationJobObject(job, 2, ref info, Marshal.SizeOf(typeof(BASIC)))) return "SetInformationJobObject " + Marshal.GetLastWin32Error();
    IntPtr p = OpenProcess(0x0100 | 0x0001, false, pid);
    bool ok = AssignProcessToJobObject(job, p);
    int err = Marshal.GetLastWin32Error();
    CloseHandle(p); CloseHandle(job);
    return ok ? "ok" : "AssignProcessToJobObject " + err;
  }
}
'@
$mask = [Convert]::ToUInt64($SqlMask.Replace('0x', ''), 16)
if ([uint64](Get-Process -Id $sqlPid).ProcessorAffinity -ne $mask) {
    $r = [WaveJob]::Confine($sqlPid, $mask)
    if ($r -ne 'ok') { throw "job confinement failed: $r" }
}
function Write-Affinity([string] $file) {
    $m = '0x{0:X}' -f [int64](Get-Process -Id $sqlPid).ProcessorAffinity
    $v = (sqlcmd -S $instance -E -C -h -1 -W -Q 'SET NOCOUNT ON; SELECT process_physical_affinity FROM sys.dm_os_sys_info;').Trim()
    "pid $sqlPid process mask $m; sql view $v" | Out-File $file
}
Write-Affinity (Join-Path $Out 'sql-affinity-start.txt')

# Per query hash: executions, elapsed, CPU (worker) and logical reads; then the wait totals. creation_time and
# plan_generation_num show an entry that was evicted or recompiled between the snapshots (its counters restart).
$query = @"
SET NOCOUNT ON;
SELECT CONVERT(varchar(64), qs.query_hash, 1) AS qh, COUNT(*) AS entries, SUM(qs.execution_count) AS ex,
       SUM(qs.total_elapsed_time) AS el, SUM(qs.total_worker_time) AS wk, SUM(qs.total_logical_reads) AS lr,
       MIN(qs.creation_time) AS created, MAX(qs.plan_generation_num) AS gen,
       MAX(LEFT(REPLACE(REPLACE(st.text, CHAR(13), ' '), CHAR(10), ' '), 300)) AS txt
FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st GROUP BY qs.query_hash;
SELECT wait_type, waiting_tasks_count, wait_time_ms FROM sys.dm_os_wait_stats WHERE wait_time_ms > 0;
"@

$runsBefore = @(Get-ChildItem (Join-Path $Root 'runs') -Directory -Filter 'load*' -ErrorAction SilentlyContinue | ForEach-Object Name)
$a = @('load', '--name', $desc.name, '--root', $Root, '--duration', '20m', '--min-steady', '20m',
       '--report', (Join-Path $Out 'load-report.json'), '--wsload:reconnect-at', '12m')
if ($Search) { $a += '--search' }
"$([DateTime]::UtcNow.ToString('o')) yanki-cluster $($a -join ' ')" | Out-File (Join-Path $Out 'driver.log')
$p = Start-Process -FilePath $ClusterExe -ArgumentList ($a | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } }) -NoNewWindow -PassThru `
    -RedirectStandardOutput (Join-Path $Out 'out.txt') -RedirectStandardError (Join-Path $Out 'err.txt')

# The wave is at ramp end + 1 s (traffic start) + 120 s warm-up + 720 s; the first snapshot 8 s before it.
$log = $null
while (-not $log) {
    if ($p.HasExited) { throw "load ended before the ramp: see $Out\out.txt" }
    $run = Get-ChildItem (Join-Path $Root 'runs') -Directory -Filter 'load*' | Where-Object Name -notin $runsBefore | Select-Object -First 1
    if ($run -and (Test-Path "$($run.FullName)\wsload.log") -and (Select-String -Path "$($run.FullName)\wsload.log" -Pattern 'ramp:' -Quiet)) { $log = $run }
    else { Start-Sleep -Seconds 1 }
}
"$([DateTime]::UtcNow.ToString('o')) ramp seen in $($log.Name)" | Out-File (Join-Path $Out 'driver.log') -Append
Start-Sleep -Seconds 833
foreach ($t in 'before', 'after') {
    sqlcmd -S $instance -d $database -E -C -W -s '|' -Q $query | Out-File (Join-Path $Out "$t.txt")
    "$([DateTime]::UtcNow.ToString('o')) snapshot $t" | Out-File (Join-Path $Out 'driver.log') -Append
    if ($t -eq 'before') { Start-Sleep -Seconds 150 }
}
$p.WaitForExit()
"$([DateTime]::UtcNow.ToString('o')) load exit $($p.ExitCode)" | Out-File (Join-Path $Out 'driver.log') -Append
Write-Affinity (Join-Path $Out 'sql-affinity-end.txt')

# Delta of the two snapshots: statements by elapsed time, then waits.
function Read-Snapshot([string] $file) {
    $q = @{}; $w = @{}; $mode = 'q'
    foreach ($line in Get-Content $file) {
        if ($line -like 'wait_type|*') { $mode = 'w'; continue }
        $c = $line.Split('|')
        if ($mode -eq 'q' -and $c.Count -ge 9 -and $c[0] -like '0x*') {
            $q[$c[0]] = [pscustomobject]@{ Entries = [int64]$c[1]; Ex = [int64]$c[2]; El = [int64]$c[3]; Wk = [int64]$c[4]; Lr = [int64]$c[5]; Created = $c[6]; Gen = $c[7]; Text = ($c[8..($c.Count - 1)] -join '|') }
        }
        elseif ($mode -eq 'w' -and $c.Count -eq 3 -and $c[1] -match '^\d+$') { $w[$c[0]] = [pscustomobject]@{ N = [int64]$c[1]; Ms = [int64]$c[2] } }
    }
    return $q, $w
}
$qb, $wb = Read-Snapshot (Join-Path $Out 'before.txt')
$qa, $wa = Read-Snapshot (Join-Path $Out 'after.txt')
$rows = foreach ($k in $qa.Keys) {
    $x = $qa[$k]; $y = $qb[$k]
    $ex = $x.Ex - ($y ? $y.Ex : 0)
    if ($ex -le 0) { continue }
    [pscustomobject]@{
        Hash = $k; Entries = $x.Entries; Created = $x.Created; Gen = $x.Gen; Executions = $ex
        ElapsedS = [math]::Round(($x.El - ($y ? $y.El : 0)) / 1e6, 1)
        CpuS = [math]::Round(($x.Wk - ($y ? $y.Wk : 0)) / 1e6, 2)
        CpuMsPerEx = [math]::Round(($x.Wk - ($y ? $y.Wk : 0)) / $ex / 1000, 3)
        ReadsPerEx = [math]::Round(($x.Lr - ($y ? $y.Lr : 0)) / $ex, 1)
        InBefore = [bool]$y
        Text = $x.Text.Substring(0, [math]::Min(160, $x.Text.Length)) -replace '\s+', ' '
    }
}
$rows | Sort-Object ElapsedS -Descending | Select-Object -First 15 | Format-List | Out-File (Join-Path $Out 'delta.txt')
$waits = foreach ($k in $wa.Keys) { [pscustomobject]@{ Wait = $k; Seconds = [math]::Round(($wa[$k].Ms - ($wb[$k] ? $wb[$k].Ms : 0)) / 1000, 1); Count = $wa[$k].N - ($wb[$k] ? $wb[$k].N : 0) } }
$waits | Sort-Object Seconds -Descending | Select-Object -First 12 | Format-Table | Out-File (Join-Path $Out 'delta.txt') -Append
"delta: $(Join-Path $Out 'delta.txt'); report: $(Join-Path $Out 'load-report.json') (generator.waveSplit, server.*)"
