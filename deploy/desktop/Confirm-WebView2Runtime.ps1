<#
.SYNOPSIS
    Says which WebView2 Runtime this machine has and fails when it has none.

.DESCRIPTION
    Reads the runtime's `pv` value where the vendor's page "Distribute your app and the WebView2 Runtime" (section
    "Detect if a WebView2 Runtime is already installed") says to look on 64-bit Windows: HKLM
    SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5} for a per-machine runtime
    and the same key under HKCU for a per-user one; a value that is empty or 0.0.0.0 counts as absent. The desktop
    package refuses to install without it (K6, the same rule), and the shell cannot start.

    Reads only: it installs nothing (K6: WebView2 is Microsoft's to distribute, not ours).

.PARAMETER RequireMachine
    Only a per-machine runtime counts (the rehearsal installs per machine as well, and a per-machine installation
    accepts only that one).
#>
[CmdletBinding()]
param([switch] $RequireMachine)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$client = 'Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
function Get-Pv {
    param([Parameter(Mandatory)][string] $Key)
    $item = Get-ItemProperty -LiteralPath $Key -ErrorAction SilentlyContinue
    $value = if ($item -and $item.PSObject.Properties['pv']) { [string]$item.pv } else { '' }
    if ($value -and $value -ne '0.0.0.0') { return $value }
    return $null
}
$machine = Get-Pv "HKLM:\SOFTWARE\WOW6432Node\$client"
$user = Get-Pv "HKCU:\Software\$client"
Write-Host "WebView2 Runtime: per machine $(if ($machine) { $machine } else { 'none' }), per user $(if ($user) { $user } else { 'none' })."
if ($RequireMachine -and -not $machine) { throw 'No per-machine WebView2 Runtime on this machine.' }
if (-not $machine -and -not $user) { throw 'No WebView2 Runtime on this machine.' }
