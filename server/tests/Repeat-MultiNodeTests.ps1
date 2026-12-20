<#
.SYNOPSIS
    Runs the integration tests that start two or more nodes N times under a runner's constraints and prints a table.

.DESCRIPTION
    A two-node test that passes on a fast workstation every time can still lose a race on the CI runner, whose four
    processors are shared by every test collection at once. This script repeats the multi-node tests the way the
    runner starves them: several workers in parallel, each round a separate `dotnet test` process tree started at the
    lowest priority (Idle) and bound to one logical processor of its own (each worker its own processor; children
    inherit both). The runtime of a round is told the runner's processor count (DOTNET_PROCESSOR_COUNT, default 4) and
    xUnit runs one test at a time as the CI step does (xUnit.MaxParallelThreads=1): bound to one processor, .NET would
    otherwise count one processor and give its thread pool a single thread to start from, which the runner (four
    processors, four) never has; a test whose fake blocks a pool thread on purpose then waits for the pool to grow, and
    every node of the process falls silent with it. The processor itself stays one and starved.
    It never retries a round and never hides a failure: the exit code is 1 when any test failed in any
    round, and the table lists every test with its runs and failures, the failures first.

    Next to each round a stall probe runs at the same priority on the same processor and writes down every wake-up
    that came 0.5 s or more late. Each failed round in the table carries the longest stall the probe saw while that test
    ran, e.g. "round-012 (2.8)": a timing bound that failed during a stall of seconds says that a busier process held the
    processor (at Idle priority any normal one does), which the CI runner does not do; a failure with no stall is the
    test's or the product's.

    Run it from anywhere; it builds the integration tests once first (unless -NoBuild). Everything a node of the
    suite listens on is loopback. Needs LocalDB as the integration tests do; the rounds share it.

.PARAMETER Rounds
    Rounds in all (default 30), shared out over the workers.

.PARAMETER Workers
    Rounds that run at the same time (default 4), each on its own processor.

.PARAMETER Filter
    The `dotnet test` filter. Default: the classes that start two or more nodes (MultiNodeFilter below).

.PARAMETER ProcessorCount
    The processor count each round's runtime is told (default 4, the CI runner's): its thread pool's minimum and its
    garbage collector follow it.

.PARAMETER RoundTimeoutMinutes
    A round still running after this long is killed with its process tree and counted as a hung round (default 15).

.PARAMETER OutputDirectory
    Where each round's log and TRX file go (default: a new folder under the user's TEMP).

.PARAMETER NoBuild
    Use the build that is there.

.EXAMPLE
    pwsh -NoProfile -File server/tests/Repeat-MultiNodeTests.ps1 -Rounds 30 -Workers 4

.NOTES
    PowerShell 7. Changes nothing outside the output folder and the build output.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 1000)] [int] $Rounds = 30,
    [ValidateRange(1, 16)] [int] $Workers = 4,
    [string] $Filter,
    [ValidateRange(1, 64)] [int] $ProcessorCount = 4,
    [ValidateRange(1, 120)] [int] $RoundTimeoutMinutes = 15,
    [string] $OutputDirectory,
    [switch] $NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The classes of Yanki.IntegrationTests that start two or more nodes (a SeamCluster or SearchNodes of two or more,
# the mesh kit, two processes, a relay with its inner node). A new multi-node class is added here.
$MultiNodeClasses = @(
    'Yanki.IntegrationTests.Cluster.MeshFailureTests',
    'Yanki.IntegrationTests.Cluster.MeshSessionPresenceTests',
    'Yanki.IntegrationTests.Calls.CallNodeTests',
    'Yanki.IntegrationTests.Integration.ConcurrentMixSeamTests',
    'Yanki.IntegrationTests.Integration.M3MeshSeamTests',
    'Yanki.IntegrationTests.Integration.MultiNodeSeamTests',
    'Yanki.IntegrationTests.Integration.TwoProcessSmokeTests',
    'Yanki.IntegrationTests.Push.PushAcrossNodesTests',
    'Yanki.IntegrationTests.Push.PushRelayNodeTests',
    'Yanki.IntegrationTests.Search.MeshSearchTests',
    'Yanki.IntegrationTests.Search.SearchEndToEndTests',
    'Yanki.IntegrationTests.Files.Uploads.UploadTwoNodeTests',
    'Yanki.IntegrationTests.Admin.AdminFileEndpointTests',
    'Yanki.IntegrationTests.Identity.Integration.IdentitySeamTests',
    'Yanki.IntegrationTests.Host.NodeLoggerOwnershipTests'
)
if (-not $Filter) {
    $Filter = ($MultiNodeClasses | ForEach-Object { "FullyQualifiedName~$_." }) -join '|'
}

$serverRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $serverRoot 'tests/Yanki.IntegrationTests'
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('yanki-multinode-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path

$processors = [Environment]::ProcessorCount
if ($Workers * 2 -ge $processors) {
    throw "Workers ($Workers) need processors 2 to $($Workers * 2) (one each, every other one); this machine has $processors."
}

if (-not $NoBuild) {
    Write-Host "Building $project ..."
    & dotnet build $project -m:1 -p:NodeReuse=false --nologo -v:q
    if ($LASTEXITCODE -ne 0) {
        throw "The build failed (exit $LASTEXITCODE)."
    }
}

# The stall probe: a small process at the round's priority on the round's processor that wakes every 50 ms and writes
# down every wake-up that came 0.5 s or more late (its end, UTC, and how late in ms). At Idle priority any busier
# process of normal priority on that processor holds the round up, for seconds at most (Windows then lifts a starved
# thread); a timing bound that fails while the probe saw such a stall is the machine, not the test.
$probe = Join-Path $OutputDirectory 'stall-probe.ps1'
Set-Content -LiteralPath $probe -Encoding utf8 -Value @'
param([string] $Out)
$watch = [System.Diagnostics.Stopwatch]::StartNew()
$last = 0
while ($true) {
    Start-Sleep -Milliseconds 50
    $now = $watch.ElapsedMilliseconds
    $late = $now - $last - 50
    if ($late -ge 500) {
        Add-Content -LiteralPath $Out -Value ('{0:o} {1}' -f [DateTimeOffset]::UtcNow, $late)
    }
    $last = $now
}
'@
$shell = (Get-Process -Id $PID).Path

Write-Host "Rounds: $Rounds, workers: $Workers (Idle priority, one processor each, the runtime told $ProcessorCount), output: $OutputDirectory"
$started = Get-Date

$results = 1..$Workers | ForEach-Object -ThrottleLimit $Workers -Parallel {
    $worker = $_
    $count = $using:Workers
    # Every other logical processor from 2 up (not 0, which the system favours; not the sibling of a core in use).
    $mask = [long]1 -shl (2 * $worker)
    for ($round = $worker; $round -le $using:Rounds; $round += $count) {
        $name = 'round-{0:D3}' -f $round
        $dir = Join-Path $using:OutputDirectory $name
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
        $log = Join-Path $dir 'test.log'
        $stalls = Join-Path $dir 'stalls.txt'
        $probeInfo = [System.Diagnostics.ProcessStartInfo]::new($using:shell, ('-NoProfile -NonInteractive -File "{0}" -Out "{1}"' -f $using:probe, $stalls))
        $probeInfo.UseShellExecute = $false
        $probeInfo.CreateNoWindow = $true
        $prober = [System.Diagnostics.Process]::Start($probeInfo)
        $prober.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::Idle
        $prober.ProcessorAffinity = [IntPtr]$mask
        # start /low /affinity creates the process tree at Idle priority on one processor (no window: /b); /wait gives
        # its exit code. The processor count is set for this round's tree only, and xUnit runs one test at a time as
        # the CI step does. The arguments are one raw string, so the filter's '|' stays inside its quotes.
        $command = 'set "DOTNET_PROCESSOR_COUNT={5}" & start "" /b /wait /low /affinity {0:X} dotnet test "{1}" --no-build --nologo --filter "{2}" --results-directory "{3}" --logger "trx;LogFileName=round.trx" -- xUnit.MaxParallelThreads=1 > "{4}" 2>&1' -f $mask, $using:project, $using:Filter, $dir, $log, $using:ProcessorCount
        $info = [System.Diagnostics.ProcessStartInfo]::new('cmd.exe', '/d /s /c "' + $command + '"')
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $process = [System.Diagnostics.Process]::Start($info)
        $roundStart = Get-Date
        $hung = -not $process.WaitForExit([int]($using:RoundTimeoutMinutes * 60000))
        if ($hung) {
            $process.Kill($true)
            $process.WaitForExit()
        }

        $prober.Kill($true)
        $prober.WaitForExit()
        $stallList = @()
        if (Test-Path $stalls) {
            $stallList = @(Get-Content -LiteralPath $stalls | ForEach-Object {
                    $end, $ms = $_ -split ' '
                    $until = [DateTimeOffset]::Parse($end, [Globalization.CultureInfo]::InvariantCulture)
                    [pscustomobject]@{ From = $until.AddMilliseconds(-[double]$ms); Until = $until; Ms = [double]$ms }
                })
        }

        # The TRX file is the record (start does not hand the exit code on, and the console's language varies): a round
        # without one, or whose run did not complete, ended without a result.
        $tests = @()
        $completed = $false
        $trx = Join-Path $dir 'round.trx'
        if (Test-Path $trx) {
            [xml] $doc = Get-Content -Raw -LiteralPath $trx
            $completed = $doc.TestRun.ResultSummary.outcome -in 'Completed', 'Failed'
            $tests = @($doc.TestRun.Results.UnitTestResult | ForEach-Object {
                    $result = $_
                    $stall = 0
                    if ($result.outcome -eq 'Failed' -and $result.startTime -and $result.endTime) {
                        $from = [DateTimeOffset]::Parse($result.startTime, [Globalization.CultureInfo]::InvariantCulture)
                        $until = [DateTimeOffset]::Parse($result.endTime, [Globalization.CultureInfo]::InvariantCulture)
                        $stall = ($stallList | Where-Object { $_.Until -ge $from -and $_.From -le $until } | Measure-Object -Property Ms -Maximum).Maximum
                    }
                    [pscustomobject]@{ Test = $result.testName; Outcome = $result.outcome; StallMs = [double]$stall }
                })
        }

        $failed = @($tests | Where-Object Outcome -EQ 'Failed').Count
        $state = if ($hung) { 'hung, killed' } elseif (-not $completed) { 'no result' } else { 'completed' }
        $longest = ($stallList | Measure-Object -Property Ms -Maximum).Maximum
        Write-Host ('{0} worker {1}: {2}, {3} tests, {4} failed, {5:N0} s, longest stall {6:N1} s' -f $name, $worker, $state, $tests.Count, $failed, ((Get-Date) - $roundStart).TotalSeconds, ([double]$longest / 1000))
        [pscustomobject]@{ Round = $name; State = $state; Tests = $tests; Directory = $dir }
    }
}

$elapsed = (Get-Date) - $started
$broken = @($results | Where-Object State -NE 'completed')
$rows = $results | ForEach-Object { $round = $_; $_.Tests | ForEach-Object { [pscustomobject]@{ Test = $_.Test; Outcome = $_.Outcome; Round = $round.Round; StallMs = $_.StallMs } } } |
    Group-Object Test | ForEach-Object {
        # Each failed round with the longest stall the probe saw while the test ran (s), e.g. "round-012 (4.1)".
        $failedRounds = @($_.Group | Where-Object Outcome -EQ 'Failed' | ForEach-Object { '{0} ({1:N1})' -f $_.Round, ($_.StallMs / 1000) })
        [pscustomobject]@{
            Failed  = $failedRounds.Count
            Runs    = @($_.Group | Where-Object Outcome -In 'Passed', 'Failed').Count
            Skipped = @($_.Group | Where-Object Outcome -NotIn 'Passed', 'Failed').Count
            Test    = $_.Name
            Rounds  = ($failedRounds -join ' ')
        }
    } | Sort-Object @{ Expression = 'Failed'; Descending = $true }, Test

$rows | Format-Table -AutoSize -Wrap | Out-String -Width 400 | Write-Host
Write-Host ('{0} rounds in {1:hh\:mm\:ss} with {2} workers; tests that failed at least once: {3}; rounds that ended without a result: {4}' -f @($results).Count, $elapsed, $Workers, @($rows | Where-Object Failed -GT 0).Count, $broken.Count)
foreach ($round in $broken) {
    Write-Host "  $($round.Round): $($round.State), see $($round.Directory)"
}
Write-Host "Logs and TRX files: $OutputDirectory"
if (@($rows | Where-Object Failed -GT 0).Count -gt 0 -or $broken.Count -gt 0) {
    exit 1
}
