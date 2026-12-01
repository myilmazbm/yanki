# Samples machine load every few seconds while search measurements run (docs/m3-measurements.md section 2).
# Writes CSV lines: UTC time, total CPU %, mean CPU % of the measurement's processor set, mean CPU % of the other
# processors, free physical memory (GB), CPU of this tool's processes and of build/test processes of other work
# (dotnet, MSBuild, compiler server, node, test hosts, SQL Server) and of everything else, in percent of the whole
# machine. Process names are not written: only these three sums.
param(
    [Parameter(Mandatory = $true)][string]$Out,
    [int]$First = 20,
    [int]$Last = 31,
    [int]$Seconds = 15
)

$build = @('dotnet', 'MSBuild', 'VBCSCompiler', 'node', 'testhost', 'sqlservr', 'pnpm', 'esbuild', 'vitest')
if (-not (Test-Path $Out)) {
    'utc,total,set,others_set,free_gb,tool,build_test,rest' | Out-File -FilePath $Out -Encoding ascii
}

$cores = [Environment]::ProcessorCount
while ($true) {
    $cpu = Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor
    $total = ($cpu | Where-Object Name -eq '_Total').PercentProcessorTime
    $each = $cpu | Where-Object Name -ne '_Total'
    $set = ($each | Where-Object { [int]$_.Name -ge $First -and [int]$_.Name -le $Last } | Measure-Object PercentProcessorTime -Average).Average
    $others = ($each | Where-Object { [int]$_.Name -lt $First -or [int]$_.Name -gt $Last } | Measure-Object PercentProcessorTime -Average).Average
    $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
    $tool = 0.0; $bt = 0.0; $rest = 0.0
    foreach ($p in Get-CimInstance Win32_PerfFormattedData_PerfProc_Process) {
        if ($p.Name -eq '_Total' -or $p.Name -eq 'Idle') { continue }
        $name = $p.Name -replace '#\d+$', ''
        $share = $p.PercentProcessorTime / $cores
        if ($name -eq 'yanki-searchbench') { $tool += $share }
        elseif ($build -contains $name) { $bt += $share }
        else { $rest += $share }
    }
    [string]::Format([cultureinfo]::InvariantCulture, '{0:yyyy-MM-ddTHH:mm:ssZ},{1},{2:F0},{3:F0},{4:F1},{5:F1},{6:F1},{7:F1}', (Get-Date).ToUniversalTime(), $total, $set, $others, $free, $tool, $bt, $rest) |
        Out-File -FilePath $Out -Append -Encoding ascii
    Start-Sleep -Seconds $Seconds
}
