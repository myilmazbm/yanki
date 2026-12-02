# Samples processor load (per logical processor, 1 s) and the CPU of the run's processes (5 s) until -StopFile
# exists or -Seconds pass. Writes one JSON line per sample to -Out. Locale-free (NtQuerySystemInformation).
# Used by wave-diagnostic.ps1; the pair runs of docs/m3-measurements.md section 4 read the same samples.
#
# Every 5 s the line also names the processes at >= 0.2 logical processors (name, pid, mask; no paths). With -NameForeign
# a process that is not one of -Names, runs at >= 1 logical processor and can reach -Watch also gets the first 200
# characters of its command line and its parent, so a disturbance can be named exactly. A command line can carry a user's
# folder or an argument that should not leave the machine: the output stays in the run's folder and is not committed.
param(
    [Parameter(Mandatory)] [string] $Out,
    [string] $StopFile = '',
    [int] $Seconds = 3600,
    [string[]] $Names = @('yanki', 'yanki-wsload', 'sqlservr'),
    [string] $Watch = '',                                  # the processors on which foreign work is judged (empty: all)
    [switch] $NameForeign
)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CpuTimes {
    [StructLayout(LayoutKind.Sequential)]
    struct SPPI { public long Idle; public long Kernel; public long User; public long Dpc; public long Interrupt; public int Count; }
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int c, IntPtr b, int l, out int r);
    public static long[] Read(int n) {
        int size = Marshal.SizeOf(typeof(SPPI));
        IntPtr buffer = Marshal.AllocHGlobal(size * n);
        try {
            int ret; int status = NtQuerySystemInformation(8, buffer, size * n, out ret);
            if (status != 0) throw new InvalidOperationException("NtQuerySystemInformation " + status);
            var result = new long[n * 2];
            for (int i = 0; i < n; i++) {
                var s = (SPPI)Marshal.PtrToStructure(buffer + i * size, typeof(SPPI));
                result[2 * i] = s.Idle; result[2 * i + 1] = s.Kernel + s.User;
            }
            return result;
        } finally { Marshal.FreeHGlobal(buffer); }
    }
}
'@
$n = [Environment]::ProcessorCount
$watchMask = if ($Watch) { [Convert]::ToInt64($Watch.Replace('0x', ''), 16) } elseif ($n -lt 63) { ([int64]1 -shl $n) - 1 } else { [int64]-1 }
$prev = [CpuTimes]::Read($n)
$procPrev = @{}
$writer = [System.IO.StreamWriter]::new($Out, $true)
$writer.AutoFlush = $true
$clock = [Diagnostics.Stopwatch]::StartNew()
$tick = 0
try {
    while ($clock.Elapsed.TotalSeconds -lt $Seconds -and -not ($StopFile -and (Test-Path $StopFile))) {
        Start-Sleep -Milliseconds (1000 - ($clock.ElapsedMilliseconds % 1000))
        $now = [CpuTimes]::Read($n)
        $busy = New-Object double[] $n
        for ($i = 0; $i -lt $n; $i++) {
            $total = $now[2 * $i + 1] - $prev[2 * $i + 1]
            $idle = $now[2 * $i] - $prev[2 * $i]
            $busy[$i] = if ($total -gt 0) { [math]::Round(100.0 * ($total - $idle) / $total, 1) } else { 0 }
        }
        $prev = $now
        $line = [ordered]@{ t = [DateTime]::UtcNow.ToString('o'); busy = $busy }
        $tick++
        if ($tick % 5 -eq 0) {
            $procs = @()
            foreach ($p in Get-Process -Name $Names -ErrorAction SilentlyContinue) {
                try {
                    $cpu = $p.TotalProcessorTime.TotalSeconds
                    $key = "$($p.Id)"
                    $wall = $clock.Elapsed.TotalSeconds
                    if ($procPrev.ContainsKey($key)) {
                        $d = $procPrev[$key]
                        $procs += [ordered]@{ name = $p.ProcessName; pid = $p.Id; mask = ('0x{0:X}' -f [int64]$p.ProcessorAffinity); lp = [math]::Round(($cpu - $d[0]) / ($wall - $d[1]), 2) }
                    }
                    $procPrev[$key] = @($cpu, $wall)
                } catch { }
            }
            $line.procs = $procs
            # Every process's CPU over the last 5 s: the largest ones, to name what else ran (names only, no paths).
            $top = @()
            $now5 = @{}
            foreach ($q in Get-Process -ErrorAction SilentlyContinue) {
                try { $now5["$($q.Id)"] = @($q.ProcessName, $q.TotalProcessorTime.TotalSeconds, [int64]$q.ProcessorAffinity) } catch { }
            }
            if ($script:allPrev) {
                foreach ($k in $now5.Keys) {
                    if ($script:allPrev.ContainsKey($k)) {
                        $lp = ($now5[$k][1] - $script:allPrev[$k][1]) / 5.0
                        if ($lp -ge 0.2) {
                            $entry = [ordered]@{ name = $now5[$k][0]; pid = [int]$k; lp = [math]::Round($lp, 2); mask = ('0x{0:X}' -f $now5[$k][2]) }
                            if ($NameForeign -and $lp -ge 1.0 -and $Names -notcontains $now5[$k][0] -and
                                ($now5[$k][2] -band $watchMask) -ne 0) {
                                try {
                                    $w = Get-CimInstance Win32_Process -Filter "ProcessId=$k"
                                    $cl = [string]$w.CommandLine
                                    $entry.cmd = $cl.Substring(0, [math]::Min(200, $cl.Length))
                                    $entry.parent = (Get-Process -Id $w.ParentProcessId -ErrorAction SilentlyContinue).ProcessName
                                    $entry.parentPid = [int]$w.ParentProcessId
                                } catch { }
                            }
                            $top += $entry
                        }
                    }
                }
            }
            $script:allPrev = $now5
            $line.top = @($top | Sort-Object { $_.lp } -Descending | Select-Object -First 8)
        }
        $writer.WriteLine(($line | ConvertTo-Json -Compress -Depth 4))
    }
} finally { $writer.Dispose() }
