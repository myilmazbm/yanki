# Runs yanki-searchbench pinned to one fixed processor set, writing stdout and stderr to a log. The server GC is
# told the set before start (heap count and heap affinity), and the process affinity is set right after start, so
# every thread of the tool runs on the set. Usage: run-pinned.ps1 -Exe <path> -Log <path> <tool arguments>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$Log,
    [long]$Mask = 4293918720, # 0xFFF00000: processors 20-31
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest
)

$count = [Convert]::ToString($Mask, 2).Replace('0', '').Length
$env:DOTNET_GCHeapCount = '{0:X}' -f $count
$env:DOTNET_GCHeapAffinitizeMask = '{0:X}' -f $Mask
$arguments = ($Rest | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
$err = "$Log.err"
"# $((Get-Date).ToUniversalTime().ToString('o')) affinity 0x$('{0:X}' -f $Mask) ($count processors): $arguments" | Out-File -FilePath $Log -Encoding utf8
$p = Start-Process -FilePath $Exe -ArgumentList $arguments -NoNewWindow -PassThru -RedirectStandardOutput "$Log.out" -RedirectStandardError $err
$p.ProcessorAffinity = [IntPtr]$Mask
$p.WaitForExit()
Get-Content "$Log.out", $err | Out-File -FilePath $Log -Append -Encoding utf8
Remove-Item "$Log.out", $err
"# exit $($p.ExitCode) at $((Get-Date).ToUniversalTime().ToString('o'))" | Out-File -FilePath $Log -Append -Encoding utf8
exit $p.ExitCode
