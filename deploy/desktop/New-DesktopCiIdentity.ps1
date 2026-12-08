<#
.SYNOPSIS
    Makes the throw-away signing identity of one CI run of the desktop job: a code-signing chain and an update key that
    exist only on this runner and die with it. A GitHub-hosted runner only.

.DESCRIPTION
    docs/m4-plan.md K3 (a test certificate in M4; the production key and certificate are never in the repository or in
    CI) and T5, T6. Nothing here reads a secret: every value is made on the runner, now.

    1. A root certificate (CA, path length 0) and, signed by it, two code-signing certificates: the run's signer and
       "another signer" (validly signed and trusted, but not pinned by the build: the update round's refusal of a
       package signed by somebody else). New-SelfSignedCertificate, CurrentUser\My, keys not exportable.
    2. The root's public certificate is added to LocalMachine\Root: the one trust the Authenticode check needs
       (WinVerifyTrust follows the chain to a trusted root; the machine store is the one an elevated process adds to
       without a confirmation dialog). The root's private key is then deleted: nothing more can be issued under it.
    3. The update key: an ECDSA P-256 key made by Windows (Microsoft Software Key Storage Provider) in CurrentUser\My
       with a self-issued certificate around it, not exportable: found by its thumbprint the way an operator's key on a
       token is found, and used only through `yanki updates sign --thumbprint` (UpdateSigningKey.cs,
       WindowsCertificateSigningKey). Its private half never leaves the key store; the script checks that the key's
       export policy allows no export.
    4. For the later steps of the job (GITHUB_ENV), public values only:
         YANKI_UPDATE_KEYS                the update key's SubjectPublicKeyInfo (base64): compiled into the shell
         YANKI_UPDATE_SIGNERS             SHA-256 of the run's signer's SubjectPublicKeyInfo: compiled into the shell
         DESKTOP_CI_SIGNER                the run's signer's thumbprint (Sign-DesktopPackage.ps1, store mode)
         DESKTOP_CI_OTHER_SIGNER          the other signer's thumbprint
         DESKTOP_CI_ROOT                  the root's thumbprint (removed at the end)
         DESKTOP_CI_UPDATE_KEY            the update key's certificate thumbprint (`yanki updates sign --thumbprint`)

    Refuses to run anywhere but a GitHub Actions runner (GITHUB_ACTIONS, RUNNER_TEMP, GITHUB_ENV set, elevated) and
    without -AcknowledgeThrowAwayRunner: it changes the machine's trusted roots.

.PARAMETER AcknowledgeThrowAwayRunner
    Confirms that this machine is a throw-away CI runner whose trusted roots may be changed.

.PARAMETER Remove
    The end of the run: removes the four certificates (and their keys) and the root from LocalMachine\Root. The runner
    is discarded anyway; this keeps the job's own promise that nothing outlives it. It finds them by the thumbprints
    in GITHUB_ENV and by the run's id in their subjects (GITHUB_RUN_ID, GITHUB_RUN_ATTEMPT), so a creating step that
    failed before it wrote GITHUB_ENV leaves nothing behind either; it ends with an error while one of them is still
    there, and says when it found none.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch] $AcknowledgeThrowAwayRunner,
    [switch] $Remove
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or -not $env:GITHUB_ENV -or -not $env:GITHUB_RUN_ID) {
    throw 'This script runs on a GitHub Actions runner only.'
}
if (-not $AcknowledgeThrowAwayRunner) { throw 'It changes the trusted roots of this machine: pass -AcknowledgeThrowAwayRunner.' }
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run it elevated.' }

function Get-SpkiSha256 {
    param([Parameter(Mandatory)][Security.Cryptography.X509Certificates.X509Certificate2] $Certificate)
    # The shell pins the SHA-256 of the signing certificate's SubjectPublicKeyInfo DER (update/package.rs).
    $spki = $Certificate.PublicKey.ExportSubjectPublicKeyInfo()
    return ([Security.Cryptography.SHA256]::HashData($spki) | ForEach-Object { $_.ToString('x2') }) -join ''
}

# Every certificate of this run carries the run's id in its subject (GitHub sets GITHUB_RUN_ID and GITHUB_RUN_ATTEMPT
# for each run): the removal finds them by it even when the creating step failed before it wrote GITHUB_ENV, and it
# never touches a certificate of anybody else.
$runTag = "run-$($env:GITHUB_RUN_ID)-$($env:GITHUB_RUN_ATTEMPT)"
function Get-RunCertificate {
    return @(Get-ChildItem -LiteralPath 'Cert:\CurrentUser\My', 'Cert:\LocalMachine\Root' |
            Where-Object { $_.Subject -like "CN=Yanki CI throw-away * $runTag" })
}

if ($Remove) {
    $paths = [Collections.Generic.List[string]]::new()
    foreach ($name in 'DESKTOP_CI_SIGNER', 'DESKTOP_CI_OTHER_SIGNER', 'DESKTOP_CI_ROOT', 'DESKTOP_CI_UPDATE_KEY') {
        $thumb = [Environment]::GetEnvironmentVariable($name)
        if (-not $thumb) { continue }
        $paths.Add("Cert:\CurrentUser\My\$thumb"); $paths.Add("Cert:\LocalMachine\Root\$thumb")
    }
    # A creating step that failed before writing GITHUB_ENV leaves certificates nothing points to: find them by subject.
    foreach ($certificate in Get-RunCertificate) { $paths.Add($certificate.PSPath) }
    $removed = 0
    foreach ($path in $paths) {
        if ((Test-Path -LiteralPath $path) -and $PSCmdlet.ShouldProcess($path, 'Remove')) {
            Remove-Item -LiteralPath $path -DeleteKey -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
            $removed++
        }
    }
    # @(): PowerShell unrolls the array a function returns, so "none left" arrives as $null, which has no Count under
    # strict mode (nor does a single certificate in Windows PowerShell 5.1).
    if (-not $WhatIfPreference -and @(Get-RunCertificate).Count -gt 0) {
        throw 'A throw-away certificate of this run survived its removal.'
    }
    if ($removed -eq 0) { Write-Host 'No certificate of this run was found: there was nothing to remove.' }
    else { Write-Host "The run signing identity is removed ($removed certificate(s))." }
    return
}

$notAfter = (Get-Date).AddDays(2)

# --- 1. The chain ---------------------------------------------------------------------------------------------------
$rootParams = @{
    Type              = 'Custom'
    Subject           = "CN=Yanki CI throw-away root $runTag"
    KeyAlgorithm      = 'RSA'
    KeyLength         = 3072
    HashAlgorithm     = 'SHA256'
    KeyUsage          = @('CertSign', 'CRLSign', 'DigitalSignature')
    KeyExportPolicy   = 'NonExportable'
    Extension         = @([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $true, 0, $true))
    # Windows intersects the extended key usages along a chain: the root allows code signing (and nothing else).
    TextExtension     = @('2.5.29.37={text}1.3.6.1.5.5.7.3.3')
    NotAfter          = $notAfter
    CertStoreLocation = 'Cert:\CurrentUser\My'
}
$root = New-SelfSignedCertificate @rootParams

function New-RunSigner {
    param([Parameter(Mandatory)][string] $Subject)
    $leafParams = @{
        Type              = 'CodeSigningCert'
        Subject           = $Subject
        Signer            = $root
        KeyAlgorithm      = 'RSA'
        KeyLength         = 3072
        HashAlgorithm     = 'SHA256'
        KeyExportPolicy   = 'NonExportable'
        NotAfter          = $notAfter
        CertStoreLocation = 'Cert:\CurrentUser\My'
    }
    return New-SelfSignedCertificate @leafParams
}
$signer = New-RunSigner "CN=Yanki CI throw-away signer $runTag"
$other = New-RunSigner "CN=Yanki CI throw-away other signer $runTag"

# --- 2. Trust the root, then delete its private key -----------------------------------------------------------------
# The public part only. X509Certificate2(byte[]) rather than X509CertificateLoader (.NET 9, PowerShell 7.5 and later):
# the runner image's pwsh may still be 7.4 (.NET 8).
$public = [Security.Cryptography.X509Certificates.X509Certificate2]::new([byte[]] $root.RawData)
$store = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$store.Open('ReadWrite')
try { $store.Add($public) } finally { $store.Close() }
Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($root.Thumbprint)" -DeleteKey

foreach ($leaf in $signer, $other) {
    $chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
    $chain.ChainPolicy.RevocationMode = 'NoCheck'
    $chain.ChainPolicy.ApplicationPolicy.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3')) | Out-Null
    if (-not $chain.Build($leaf)) {
        throw "The run's code-signing chain is not trusted: $(($chain.ChainStatus | ForEach-Object { $_.StatusInformation.Trim() }) -join '; ')"
    }
}

# --- 3. The update key ----------------------------------------------------------------------------------------------
# A key Windows holds and never hands out, behind a self-issued certificate (the shell compiles in the key, not the
# certificate: UpdateSigningKey.cs). The curve is named in the certificate (CurveExport CurveName), so its
# SubjectPublicKeyInfo is the P-256 form the shell parses.
$updateParams = @{
    Type              = 'Custom'
    Subject           = "CN=Yanki CI throw-away update key $runTag"
    KeyAlgorithm      = 'ECDSA_nistP256'
    CurveExport       = 'CurveName'
    Provider          = 'Microsoft Software Key Storage Provider'
    KeyUsage          = @('DigitalSignature')
    KeyExportPolicy   = 'NonExportable'
    HashAlgorithm     = 'SHA256'
    NotAfter          = $notAfter
    CertStoreLocation = 'Cert:\CurrentUser\My'
}
$updateKey = New-SelfSignedCertificate @updateParams
$ecdsa = [Security.Cryptography.X509Certificates.ECDsaCertificateExtensions]::GetECDsaPrivateKey($updateKey)
try {
    if ($ecdsa -isnot [Security.Cryptography.ECDsaCng]) { throw "The update key is not a CNG key ($($ecdsa.GetType().Name))." }
    if ($ecdsa.KeySize -ne 256) { throw "The update key is $($ecdsa.KeySize) bits, not P-256." }
    $policy = $ecdsa.Key.ExportPolicy
    if ($policy -ne [Security.Cryptography.CngExportPolicies]::None) { throw "The update key can be exported ($policy)." }
}
finally { $ecdsa.Dispose() }
$spki = [Convert]::ToBase64String($updateKey.PublicKey.ExportSubjectPublicKeyInfo())
Write-Host 'The update key is held by Windows in CurrentUser\My (CNG, P-256, export policy None).'

# --- 4. Public values for the later steps ----------------------------------------------------------------------------
$lines = @(
    "YANKI_UPDATE_KEYS=$spki",
    "YANKI_UPDATE_SIGNERS=$(Get-SpkiSha256 $signer)",
    "DESKTOP_CI_SIGNER=$($signer.Thumbprint)",
    "DESKTOP_CI_OTHER_SIGNER=$($other.Thumbprint)",
    "DESKTOP_CI_ROOT=$($root.Thumbprint)",
    "DESKTOP_CI_UPDATE_KEY=$($updateKey.Thumbprint)"
)
Add-Content -LiteralPath $env:GITHUB_ENV -Value $lines -Encoding utf8
Write-Host 'A throw-away signing identity exists for this run: a root trusted on this runner only, two code-signing certificates under it and an update key held by Windows (no key exportable). Nothing of it is printed, cached or uploaded.'
