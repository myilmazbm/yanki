<#
.SYNOPSIS
    Builds and signs the three desktop packages of the CI job's update round: version A (older), version B (the
    repository's) and B signed by another certificate. A GitHub-hosted runner only.

.DESCRIPTION
    Runs after New-DesktopCiIdentity.ps1, whose values it reads from the environment: YANKI_UPDATE_KEYS and
    YANKI_UPDATE_SIGNERS (compiled into both builds by cargo through build.rs and update.rs), DESKTOP_CI_SIGNER and
    DESKTOP_CI_OTHER_SIGNER (thumbprints in CurrentUser\My).

    1. Version A: the shell's version lowered in this checkout (Set-DesktopVersion.ps1 -BelowCurrent), built and
       signed by Build-DesktopMsi.ps1 with the run's signer; the three version files are restored with git right after,
       also when the build fails. A's binary really is older: the updater compares the version it was built with.
    2. Version B: the repository's version as committed, built and signed the same way.
    3. B signed by the other certificate (a copy, re-signed by Sign-DesktopPackage.ps1): validly signed under the same
       trusted root, but not by the pinned signer.
    4. Each package's signature is read back: status Valid (the run's root is trusted on this runner) and the expected
       signer.
    5. Writes DESKTOP_UPDATE_MSI_A, DESKTOP_UPDATE_MSI_B, DESKTOP_UPDATE_MSI_OTHER, DESKTOP_UPDATE_VERSION_A and
       DESKTOP_UPDATE_VERSION_B to GITHUB_ENV for the next steps (paths under -OutputDir, versions).

.PARAMETER OutputDir
    Where the packages go (a folder under RUNNER_TEMP; never uploaded).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:GITHUB_ENV) { throw 'This script runs on a GitHub Actions runner only.' }
foreach ($name in 'YANKI_UPDATE_KEYS', 'YANKI_UPDATE_SIGNERS', 'DESKTOP_CI_SIGNER', 'DESKTOP_CI_OTHER_SIGNER') {
    if (-not [Environment]::GetEnvironmentVariable($name)) { throw "$name is not set: run New-DesktopCiIdentity.ps1 first." }
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$versionFiles = @('Cargo.toml', 'Cargo.lock', 'tauri.conf.json') | ForEach-Object { "clients/apps/desktop/src-tauri/$_" }
$tauriConf = Join-Path $RepoRoot 'clients\apps\desktop\src-tauri\tauri.conf.json'
$build = Join-Path $PSScriptRoot 'Build-DesktopMsi.ps1'
$sign = Join-Path $PSScriptRoot 'Sign-DesktopPackage.ps1'

$versionB = (Get-Content -LiteralPath $tauriConf -Raw | ConvertFrom-Json).version
$dirs = @{ A = Join-Path $OutputDir 'a'; B = Join-Path $OutputDir 'b'; Other = Join-Path $OutputDir 'other' }
foreach ($d in $dirs.Values) { New-Item -ItemType Directory -Path $d -Force | Out-Null }

# --- 1. Version A ---------------------------------------------------------------------------------------------------
try {
    $versionA = & (Join-Path $PSScriptRoot 'Set-DesktopVersion.ps1') -BelowCurrent
    Write-Host "Version A: $versionA (lowered in this checkout only), version B: $versionB."
    & $build -OutputDir $dirs.A -CertificateThumbprint $env:DESKTOP_CI_SIGNER
}
finally {
    & git -C $RepoRoot checkout -- @versionFiles
    if ($LASTEXITCODE -ne 0) { throw "git checkout of the version files failed ($LASTEXITCODE)." }
}
if ((Get-Content -LiteralPath $tauriConf -Raw | ConvertFrom-Json).version -ne $versionB) { throw 'The version files were not restored.' }

# --- 2. Version B ---------------------------------------------------------------------------------------------------
& $build -OutputDir $dirs.B -CertificateThumbprint $env:DESKTOP_CI_SIGNER

$msiA = Join-Path $dirs.A "Yanki.Desktop-$versionA.msi"
$msiB = Join-Path $dirs.B "Yanki.Desktop-$versionB.msi"
$msiOther = Join-Path $dirs.Other "Yanki.Desktop-$versionB.msi"

# --- 3. B signed by somebody else -----------------------------------------------------------------------------------
Copy-Item -LiteralPath $msiB -Destination $msiOther -Force
& $sign -Path $msiOther -CertificateThumbprint $env:DESKTOP_CI_OTHER_SIGNER

# --- 4. Read the signatures back ------------------------------------------------------------------------------------
foreach ($pair in @(@($msiA, $env:DESKTOP_CI_SIGNER), @($msiB, $env:DESKTOP_CI_SIGNER), @($msiOther, $env:DESKTOP_CI_OTHER_SIGNER))) {
    $sig = Get-AuthenticodeSignature -LiteralPath $pair[0]
    $signer = if ($sig.SignerCertificate) { $sig.SignerCertificate.Thumbprint } else { '' }
    if ([string]$sig.Status -ne 'Valid' -or $signer -ne $pair[1].ToUpperInvariant()) {
        throw "$(Split-Path -Leaf $pair[0]) in $(Split-Path -Leaf (Split-Path -Parent $pair[0])): signature $($sig.Status), not by the expected signer."
    }
}
if ((Get-FileHash -LiteralPath $msiOther).Hash -eq (Get-FileHash -LiteralPath $msiB).Hash) { throw 'The re-signed copy is identical to B.' }
Write-Host 'Three signed packages: A and B by the run''s signer, B again by the other signer; every signature Valid on this runner.'

# --- 5. For the next steps ------------------------------------------------------------------------------------------
Add-Content -LiteralPath $env:GITHUB_ENV -Encoding utf8 -Value @(
    "DESKTOP_UPDATE_MSI_A=$msiA",
    "DESKTOP_UPDATE_MSI_B=$msiB",
    "DESKTOP_UPDATE_MSI_OTHER=$msiOther",
    "DESKTOP_UPDATE_VERSION_A=$versionA",
    "DESKTOP_UPDATE_VERSION_B=$versionB"
)
