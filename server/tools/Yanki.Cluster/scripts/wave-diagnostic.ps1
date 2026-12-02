# The reconnect-wave diagnostic of docs/m3-measurements.md 5.6/5.7 (m3-measure, 2026-12-01): one item-3 load with the wave
# at 12 min of steady state, SQL confined by a job object, and two plan-cache/wait snapshots of the cluster's own LocalDB
# instance (8 s before the wave and 150 s after it) with their delta. Not a recorded run.
#
# Beside the delta the script keeps: a per-second processor sample of the whole run (sample-cpu.ps1 beside this script,
# cpu.jsonl), the spread of one execution's cost per plan-cache entry and the cached plans of the eight entries that used
# the most CPU (entries.txt, plans\), and Query Store's runtime stats of the run's intervals (query-store.txt). The
# plan-cache delta loses the executions of an entry that was recompiled or evicted between the two snapshots; Query Store
# keeps counting across both, so where they differ Query Store is the one to read.
#
# -ClusterExe names the yanki-cluster.exe of the build under test (its sibling yanki.exe and yanki-wsload are used); the
# generator must carry the waveSplit report (b5debf8, on M2's closing build cherry-picked with Ticks.Of replaced by
# Stopwatch arithmetic). The cluster must exist (yanki-cluster up) and YANKILOAD_RUN_SECRET must be set.
param(
    [Parameter(Mandatory)] [string] $ClusterExe,
    [Parameter(Mandatory)] [string] $Root,          # the cluster folder (holds cluster.json)
    [Parameter(Mandatory)] [string] $Out,           # a new folder for this run's files
    [string] $SqlMask = '',                         # SQL Server's mask; empty: the cluster's own (affinity.sql), any other value is refused
    [switch] $Search                                # load --search (main's build with search processes up)
)
$ErrorActionPreference = 'Stop'
$desc = Get-Content (Join-Path $Root 'cluster.json') -Raw | ConvertFrom-Json
# Only the LocalDB instance this cluster created is confined and read; a shared or named instance is never touched.
if (-not $desc.database.createdInstance -or -not $desc.database.localDbInstance) { throw 'the cluster did not create its LocalDB instance: nothing is confined' }
$instance = "(localdb)\$($desc.database.localDbInstance)"
# The mask is the cluster's own: `load` confines SQL Server to affinity.sql again, and a nested job cannot widen its parent,
# so a second, different mask here would leave SQL on neither. To change it, recreate the cluster's SQL side with another
# --sql-cores and restart its instance (sqllocaldb stop/start): a job that already holds the process cannot be widened.
if (-not $desc.affinity.sql) { throw 'the cluster states no SQL mask (up --sql-cores): nothing to confine to' }
$clusterMask = [Convert]::ToUInt64(([string]$desc.affinity.sql).Replace('0x', ''), 16)
if ($SqlMask -and [Convert]::ToUInt64($SqlMask.Replace('0x', ''), 16) -ne $clusterMask) {
    throw "-SqlMask $SqlMask is not the cluster's own SQL mask ($($desc.affinity.sql))"
}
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
$mask = $clusterMask
# ProcessorAffinity is an IntPtr, which PowerShell does not convert to uint64 directly: it goes through int64.
if ([uint64][int64](Get-Process -Id $sqlPid).ProcessorAffinity -ne $mask) {
    $r = [WaveJob]::Confine($sqlPid, $mask)
    if ($r -ne 'ok') { throw "job confinement failed: $r" }
}
# Writes the read-back and returns whether it is the mask (the process mask and SQL Server's own view), as load checks it.
function Write-Affinity([string] $file) {
    $held = [uint64][int64](Get-Process -Id $sqlPid).ProcessorAffinity
    $m = '0x{0:X}' -f $held
    $v = (sqlcmd -S $instance -E -C -h -1 -W -Q 'SET NOCOUNT ON; SELECT process_physical_affinity FROM sys.dm_os_sys_info;').Trim()
    $ok = $held -eq $mask -and $v -eq ('{{0,' + ('{0:x}' -f $mask) + '}}')
    "pid $sqlPid process mask $m; sql view $v; $(if ($ok) { 'holds' } else { "INVALID: not 0x{0:X}" -f $mask })" | Out-File $file
    return $ok
}
if (-not (Write-Affinity (Join-Path $Out 'sql-affinity-start.txt'))) { throw "SQL Server's mask does not hold at the start: see $Out\sql-affinity-start.txt" }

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

$stop = Join-Path $Out 'sampler.stop'
# The sampler counts as ours only the process ids in ours.pids (SQL now; the load, its nodes and generator once the ramp is
# seen), so another package's yanki or the shared LocalDB's sqlservr shows as foreign work, not as this run's.
$pidFile = Join-Path $Out 'ours.pids'
"$sqlPid" | Out-File $pidFile
$sampler = Start-Process pwsh -ArgumentList @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'sample-cpu.ps1'), '-Out', (Join-Path $Out 'cpu.jsonl'),
    '-StopFile', $stop, '-Seconds', '3600', '-PidFile', $pidFile) -NoNewWindow -PassThru
$runsBefore = @(Get-ChildItem (Join-Path $Root 'runs') -Directory -Filter 'load*' -ErrorAction SilentlyContinue | ForEach-Object Name)
$a = @('load', '--name', $desc.name, '--root', $Root, '--duration', '20m', '--min-steady', '20m',
       '--report', (Join-Path $Out 'load-report.json'), '--wsload:reconnect-at', '12m')
if ($Search) { $a += '--search' }
"$([DateTime]::UtcNow.ToString('o')) yanki-cluster $($a -join ' ')" | Out-File (Join-Path $Out 'driver.log')
$loadStart = [DateTime]::UtcNow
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
# Ours from here: SQL, the load process and every process under it (nodes, generator), and the cluster's running nodes.
$children = @{}
foreach ($w in Get-CimInstance Win32_Process) { $children[[int]$w.ParentProcessId] += @([int]$w.ProcessId) }
$ours = [System.Collections.Generic.HashSet[int]]::new()
$queue = [System.Collections.Generic.Queue[int]]::new()
[void]$ours.Add($sqlPid); $queue.Enqueue($p.Id)
while ($queue.Count -gt 0) { $id = $queue.Dequeue(); if ($ours.Add($id)) { foreach ($c in @($children[$id])) { if ($c) { $queue.Enqueue($c) } } } }
$now = Get-Content (Join-Path $Root 'cluster.json') -Raw | ConvertFrom-Json
foreach ($n in @($now.nodes) + @($now.searchNodes)) { if ($n -and $n.pid -gt 0) { [void]$ours.Add([int]$n.pid) } }
@($ours) | Out-File $pidFile
Start-Sleep -Seconds 833
foreach ($t in 'before', 'after') {
    sqlcmd -S $instance -d $database -E -C -W -s '|' -Q $query | Out-File (Join-Path $Out "$t.txt")
    "$([DateTime]::UtcNow.ToString('o')) snapshot $t" | Out-File (Join-Path $Out 'driver.log') -Append
    if ($t -eq 'before') { Start-Sleep -Seconds 150 }
}
$afterSnapshot = [DateTime]::UtcNow

# Per plan-cache entry (not per hash) the spread of one execution's cost, and the cached plans of the entries that used the
# most CPU, so the plan that ran is known and not only its average.
$entries = @"
SET NOCOUNT ON;
SELECT TOP (25) CONVERT(varchar(64), qs.query_hash, 1) AS qh, CONVERT(varchar(130), qs.plan_handle, 1) AS ph, qs.statement_start_offset AS so,
       qs.creation_time, qs.plan_generation_num AS gen, qs.execution_count AS ex, qs.total_worker_time / qs.execution_count AS avg_wk,
       qs.min_worker_time AS min_wk, qs.max_worker_time AS max_wk, qs.last_worker_time AS last_wk,
       qs.total_logical_reads / qs.execution_count AS avg_lr, qs.min_logical_reads AS min_lr, qs.max_logical_reads AS max_lr,
       qs.last_logical_reads AS last_lr,
       LEFT(REPLACE(REPLACE(SUBSTRING(st.text, qs.statement_start_offset / 2 + 1, 400), CHAR(13), ' '), CHAR(10), ' '), 200) AS txt
FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
ORDER BY qs.total_worker_time DESC;
"@
sqlcmd -S $instance -d $database -E -C -W -s '|' -Q $entries | Out-File (Join-Path $Out 'entries.txt')
$planDir = Join-Path $Out 'plans'
New-Item -ItemType Directory -Force $planDir | Out-Null
$k = 0
foreach ($line in Get-Content (Join-Path $Out 'entries.txt')) {
    $c = $line.Split('|')
    if ($c.Count -lt 3 -or $c[1] -notlike '0x*' -or $c[2] -notmatch '^\d+$') { continue }
    $k++
    if ($k -gt 8) { break }
    $pq = "SET NOCOUNT ON; SELECT CONVERT(nvarchar(max), qp.query_plan) FROM sys.dm_exec_text_query_plan($($c[1]), $($c[2]), -1) AS qp;"
    sqlcmd -S $instance -d $database -E -C -h -1 -y 0 -Q $pq | Out-File (Join-Path $planDir ("{0:D2}-{1}.sqlplan" -f $k, $c[0]))
}

# Query Store per plan over the intervals that overlap [load start, second snapshot]. Its rows cover whole intervals (their
# length is written first; the database's setting is read, not changed), so they include the ramp and the warm-up.
$from = $loadStart.ToString('yyyy-MM-ddTHH:mm:ss')
$to = $afterSnapshot.ToString('yyyy-MM-ddTHH:mm:ss')
$qsQuery = @"
SET NOCOUNT ON;
EXEC sys.sp_query_store_flush_db;
SELECT actual_state_desc, interval_length_minutes FROM sys.database_query_store_options;
SELECT TOP (30) q.query_id, p.plan_id, SUM(rs.count_executions) AS ex,
  CAST(SUM(rs.avg_cpu_time * rs.count_executions) / 1e6 AS decimal(10,2)) AS cpu_s,
  CAST(SUM(rs.avg_cpu_time * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000 AS decimal(10,3)) AS cpu_ms_per_ex,
  CAST(MAX(rs.max_cpu_time) / 1000.0 AS decimal(10,1)) AS max_cpu_ms,
  CAST(SUM(rs.avg_logical_io_reads * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) AS decimal(12,1)) AS reads_per_ex,
  MAX(rs.max_logical_io_reads) AS max_reads, MIN(rs.min_logical_io_reads) AS min_reads,
  LEFT(REPLACE(REPLACE(qt.query_sql_text, CHAR(13), ' '), CHAR(10), ' '), 150) AS txt
FROM sys.query_store_runtime_stats AS rs
JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
JOIN sys.query_store_plan AS p ON p.plan_id = rs.plan_id
JOIN sys.query_store_query AS q ON q.query_id = p.query_id
JOIN sys.query_store_query_text AS qt ON qt.query_text_id = q.query_text_id
WHERE i.end_time > '$from' AND i.start_time < '$to'
GROUP BY q.query_id, p.plan_id, qt.query_sql_text
ORDER BY SUM(rs.avg_cpu_time * rs.count_executions) DESC;
"@
sqlcmd -I -S $instance -d $database -E -C -W -s '|' -Q $qsQuery | Out-File (Join-Path $Out 'query-store.txt')

$p.WaitForExit()
"$([DateTime]::UtcNow.ToString('o')) load exit $($p.ExitCode)" | Out-File (Join-Path $Out 'driver.log') -Append
New-Item -ItemType File $stop -Force | Out-Null
$sampler.WaitForExit(15000) | Out-Null
$heldAtEnd = Write-Affinity (Join-Path $Out 'sql-affinity-end.txt')
if (-not $heldAtEnd) { "$([DateTime]::UtcNow.ToString('o')) INVALID: SQL Server's mask did not hold at the end (sql-affinity-end.txt)" | Out-File (Join-Path $Out 'driver.log') -Append }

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
if (-not $heldAtEnd) { throw "SQL Server's mask did not hold at the end: the run is invalid (see $Out\sql-affinity-end.txt)" }
