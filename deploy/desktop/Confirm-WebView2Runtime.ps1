<#
.SYNOPSIS
    Says which WebView2 Runtime this machine has and fails when it has none; on a GitHub Actions runner it can first
    install Microsoft's Evergreen Runtime with Microsoft's own bootstrapper.

.DESCRIPTION
    Reads the runtime's `pv` value where the vendor's page "Distribute your app and the WebView2 Runtime" (section
    "Detect if a WebView2 Runtime is already installed") says to look on 64-bit Windows: HKLM
    SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5} for a per-machine runtime
    and the same key under HKCU for a per-user one; a value that is empty or 0.0.0.0 counts as absent. The desktop
    package refuses to install without it, and the shell cannot start.

    Without -InstallIfMissing it only reads. With it, and only on a GitHub Actions runner in an elevated process, a
    missing per-machine runtime is installed the way the same page says ("Online-only deployment"): the Evergreen
    Bootstrapper, downloaded from Microsoft's address that the "Get the Link" button of the WebView2 download page
    (developer.microsoft.com/microsoft-edge/webview2, "Evergreen Bootstrapper") gives, run as
    `MicrosoftEdgeWebview2Setup.exe /silent /install` from an elevated process (a per-machine installation). The
    downloaded file must carry a valid Authenticode signature by Microsoft Corporation before it runs. The runtime is
    then read again and its version printed. This concerns a test machine only: the product never carries or installs
    the runtime (K6).

.PARAMETER RequireMachine
    Only a per-machine runtime counts (the rehearsal installs per machine as well, and a per-machine installation
    accepts only that one).

.PARAMETER InstallIfMissing
    On a GitHub Actions runner only: install the Evergreen Runtime per machine when no per-machine runtime is there.
#>
[CmdletBinding()]
param(
    [switch] $RequireMachine,
    [switch] $InstallIfMissing
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Microsoft's address of the Evergreen Bootstrapper (the download page's "Get the Link").
$BootstrapperUrl = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703'

$client = 'Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
function Get-Pv {
    param([Parameter(Mandatory)][string] $Key)
    $item = Get-ItemProperty -LiteralPath $Key -ErrorAction SilentlyContinue
    $value = if ($item -and $item.PSObject.Properties['pv']) { [string]$item.pv } else { '' }
    if ($value -and $value -ne '0.0.0.0') { return $value }
    return $null
}
function Get-Runtime {
    return [pscustomobject]@{
        Machine = Get-Pv "HKLM:\SOFTWARE\WOW6432Node\$client"
        User    = Get-Pv "HKCU:\Software\$client"
    }
}
function Show-Runtime {
    param([Parameter(Mandatory)] $Runtime, [Parameter(Mandatory)][string] $When)
    $m = if ($Runtime.Machine) { $Runtime.Machine } else { 'none' }
    $u = if ($Runtime.User) { $Runtime.User } else { 'none' }
    Write-Host "WebView2 Runtime ($When): per machine $m, per user $u."
}

$runtime = Get-Runtime
Show-Runtime $runtime 'found'

if ($InstallIfMissing -and -not $runtime.Machine) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP) {
        throw '-InstallIfMissing installs software: it runs on a GitHub Actions runner only.'
    }
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'A per-machine installation needs an elevated process.'
    }
    $folder = Join-Path $env:RUNNER_TEMP 'webview2-bootstrapper'
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    $setup = Join-Path $folder 'MicrosoftEdgeWebview2Setup.exe'
    Write-Host "Installing the Evergreen WebView2 Runtime per machine with Microsoft's bootstrapper ($BootstrapperUrl)."
    Invoke-WebRequest -Uri $BootstrapperUrl -OutFile $setup -UseBasicParsing
    $sig = Get-AuthenticodeSignature -LiteralPath $setup
    $subject = if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { '' }
    if ([string]$sig.Status -ne 'Valid' -or $subject -notmatch '(^|,\s*)O=Microsoft Corporation(,|$)') {
        throw "The downloaded bootstrapper is not validly signed by Microsoft (status $($sig.Status), signer '$subject'); it was not run."
    }
    $p = Start-Process -FilePath $setup -ArgumentList '/silent', '/install' -Wait -PassThru
    Write-Host "The bootstrapper ended with $($p.ExitCode)."
    Remove-Item -LiteralPath $folder -Recurse -Force
    $runtime = Get-Runtime
    Show-Runtime $runtime 'after the installation'
    if ($p.ExitCode -ne 0) { throw "The WebView2 bootstrapper failed ($($p.ExitCode))." }
}

if ($RequireMachine -and -not $runtime.Machine) { throw 'No per-machine WebView2 Runtime on this machine.' }
if (-not $runtime.Machine -and -not $runtime.User) { throw 'No WebView2 Runtime on this machine.' }
