# M5 (m5-measure-load): the SQL side of one load run over a known window of its steady state, beside a running
# `yanki-cluster load` (start this script just before or after `load`; it waits for the run). It finds the run folder that
# appears under <Root>\runs after it started, waits for the generator's `ramp:` line, and takes two snapshots of
# sys.dm_exec_query_stats (per query hash: executions, CPU, logical reads, elapsed; creation time and plan generation, so an
# entry evicted or recompiled between the snapshots shows) on the cluster's own LocalDB instance only: the first at
# traffic start + warm-up + -OffsetSeconds, the second -WindowSeconds later. It writes before.txt, after.txt and delta.txt
# (statements by CPU, with executions per minute, CPU and reads per execution) into the run folder. Reads only; changes
# nothing (no cache is cleared, no setting is changed). Not part of the product.
param(
    [Parameter(Mandatory)] [string] $Root,           # the cluster folder (holds cluster.json)
    [int] $WarmupSeconds = 120,                       # the run's --warmup
    [int] $OffsetSeconds = 120,                       # first snapshot this far into the steady state
    [int] $WindowSeconds = 900                        # the second snapshot this much later
)
$ErrorActionPreference = 'Stop'
[cultureinfo]::CurrentCulture = [cultureinfo]::InvariantCulture
$desc = Get-Content (Join-Path $Root 'cluster.json') -Raw | ConvertFrom-Json
if (-not $desc.database.createdInstance -or -not $desc.database.localDbInstance) { throw 'the cluster did not create its LocalDB instance: nothing is read' }
$instance = "(localdb)\$($desc.database.localDbInstance)"
$database = $desc.database.name
$started = [DateTime]::UtcNow
$before = @(Get-ChildItem (Join-Path $Root 'runs') -Directory -ErrorAction SilentlyContinue | Where-Object { $_.CreationTimeUtc -lt $started.AddSeconds(-5) } | ForEach-Object Name)

$run = $null
$deadline = $started.AddMinutes(15)
while (-not $run) {
    if ([DateTime]::UtcNow -gt $deadline) { throw 'no new run with a ramp line appeared within 15 minutes' }
    $candidate = Get-ChildItem (Join-Path $Root 'runs') -Directory -ErrorAction SilentlyContinue | Where-Object Name -notin $before | Sort-Object CreationTimeUtc | Select-Object -Last 1
    if ($candidate -and (Test-Path "$($candidate.FullName)\wsload.log") -and (Select-String -Path "$($candidate.FullName)\wsload.log" -Pattern '^ramp:' -Quiet)) { $run = $candidate }
    else { Start-Sleep -Milliseconds 500 }
}
$out = $run.FullName
$rampSeen = [DateTime]::UtcNow
# The traffic starts one second after the ramp line (docs/load-tools.md, "Zaman çizelgesi").
$first = $rampSeen.AddSeconds(1 + $WarmupSeconds + $OffsetSeconds)
"$($rampSeen.ToString('o')) ramp seen in $($run.Name); first snapshot at $($first.ToString('o')), window $WindowSeconds s" | Out-File (Join-Path $out 'sql-window.log')

$query = @"
SET NOCOUNT ON;
SELECT CONVERT(varchar(64), qs.query_hash, 1) AS qh, COUNT(*) AS entries, SUM(qs.execution_count) AS ex,
       SUM(qs.total_elapsed_time) AS el, SUM(qs.total_worker_time) AS wk, SUM(qs.total_logical_reads) AS lr,
       SUM(qs.total_logical_writes) AS lw, MIN(qs.creation_time) AS created, MAX(qs.plan_generation_num) AS gen,
       MAX(LEFT(REPLACE(REPLACE(REPLACE(SUBSTRING(st.text, qs.statement_start_offset / 2 + 1,
           CASE WHEN qs.statement_end_offset = -1 THEN 4000 ELSE (qs.statement_end_offset - qs.statement_start_offset) / 2 + 1 END),
           CHAR(13), ' '), CHAR(10), ' '), '|', '/'), 400)) AS txt
FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
WHERE st.dbid = DB_ID(N'$database') OR st.dbid IS NULL
GROUP BY qs.query_hash;
"@
foreach ($t in 'before', 'after') {
    $at = if ($t -eq 'before') { $first } else { $first.AddSeconds($WindowSeconds) }
    $wait = ($at - [DateTime]::UtcNow).TotalMilliseconds
    if ($wait -gt 0) { Start-Sleep -Milliseconds ([int]$wait) }
    $taken = [DateTime]::UtcNow
    sqlcmd -S $instance -d $database -E -C -W -s '|' -Q $query | Out-File (Join-Path $out "sql-$t.txt")
    "$($taken.ToString('o')) snapshot $t" | Out-File (Join-Path $out 'sql-window.log') -Append
    if ($t -eq 'before') { $takenBefore = $taken } else { $takenAfter = $taken }
}

function Read-Snapshot([string] $file) {
    $q = @{}
    foreach ($line in Get-Content $file) {
        $c = $line.Split('|')
        if ($c.Count -ge 10 -and $c[0] -like '0x*') {
            $q[$c[0]] = [pscustomobject]@{ Entries = [int64]$c[1]; Ex = [int64]$c[2]; El = [int64]$c[3]; Wk = [int64]$c[4]; Lr = [int64]$c[5]; Lw = [int64]$c[6]; Created = $c[7]; Gen = $c[8]; Text = ($c[9..($c.Count - 1)] -join '|') }
        }
    }
    return $q
}
$qb = Read-Snapshot (Join-Path $out 'sql-before.txt')
$qa = Read-Snapshot (Join-Path $out 'sql-after.txt')
$minutes = ($takenAfter - $takenBefore).TotalMinutes
$rows = foreach ($k in $qa.Keys) {
    $x = $qa[$k]; $y = $qb[$k]
    $ex = $x.Ex - ($y ? $y.Ex : 0)
    if ($ex -le 0) { continue }
    $wk = $x.Wk - ($y ? $y.Wk : 0)
    [pscustomobject]@{
        Hash = $k; InBefore = [bool]$y; Created = $x.Created; Gen = $x.Gen
        PerMinute = [math]::Round($ex / $minutes, 1)
        CpuSecondsPerMinute = [math]::Round($wk / 1e6 / $minutes, 3)
        CpuMsPerEx = [math]::Round($wk / $ex / 1000, 4)
        ReadsPerEx = [math]::Round(($x.Lr - ($y ? $y.Lr : 0)) / $ex, 2)
        WritesPerEx = [math]::Round(($x.Lw - ($y ? $y.Lw : 0)) / $ex, 2)
        ElapsedMsPerEx = [math]::Round(($x.El - ($y ? $y.El : 0)) / $ex / 1000, 4)
        Text = ($x.Text -replace '\s+', ' ')
    }
}
$total = ($rows | Measure-Object -Property CpuSecondsPerMinute -Sum).Sum
@("window $($takenBefore.ToString('o')) .. $($takenAfter.ToString('o')) ($([math]::Round($minutes, 2)) min); all statements: $([math]::Round($total, 3)) CPU s/min",
  "InBefore False or a Created inside the window: the entry was compiled or recompiled in the window (its count is not the window's)", '') |
    Out-File (Join-Path $out 'sql-delta.txt')
$rows | Sort-Object CpuSecondsPerMinute -Descending | Format-List | Out-File (Join-Path $out 'sql-delta.txt') -Append
"$([DateTime]::UtcNow.ToString('o')) delta written: $(Join-Path $out 'sql-delta.txt')" | Out-File (Join-Path $out 'sql-window.log') -Append
