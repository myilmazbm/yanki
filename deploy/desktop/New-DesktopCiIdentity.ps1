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
    3. The update key: an ECDSA P-256 key made in memory. Its private half (PKCS#8, base64) goes to a file under
       RUNNER_TEMP for the update round's harness; it is never printed.
    4. For the later steps of the job (GITHUB_ENV), public values only:
         YANKI_UPDATE_KEYS                the update key's SubjectPublicKeyInfo (base64): compiled into the shell
         YANKI_UPDATE_SIGNERS             SHA-256 of the run's signer's SubjectPublicKeyInfo: compiled into the shell
         DESKTOP_CI_SIGNER                the run's signer's thumbprint (Sign-DesktopPackage.ps1, store mode)
         DESKTOP_CI_OTHER_SIGNER          the other signer's thumbprint
         DESKTOP_CI_ROOT                  the root's thumbprint (Remove-DesktopCiIdentity at the end)
         DESKTOP_UPDATE_KEY_FILE          the path of the private key file

    Refuses to run anywhere but a GitHub Actions runner (GITHUB_ACTIONS, RUNNER_TEMP, GITHUB_ENV set, elevated) and
    without -AcknowledgeThrowAwayRunner: it changes the machine's trusted roots.

.PARAMETER AcknowledgeThrowAwayRunner
    Confirms that this machine is a throw-away CI runner whose trusted roots may be changed.

.PARAMETER Remove
    The end of the run: removes the three certificates (and their keys), the root from LocalMachine\Root and the key
    file. The runner is discarded anyway; this keeps the job's own promise that nothing outlives it.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch] $AcknowledgeThrowAwayRunner,
    [switch] $Remove
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or -not $env:GITHUB_ENV) {
    throw 'This script runs on a GitHub Actions runner only.'
}
if (-not $AcknowledgeThrowAwayRunner) { throw 'It changes the trusted roots of this machine: pass -AcknowledgeThrowAwayRunner.' }
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run it elevated.' }

$folder = Join-Path $env:RUNNER_TEMP 'desktop-ci-identity'
$keyFile = Join-Path $folder 'update-key.p8.b64'

function Get-SpkiSha256 {
    param([Parameter(Mandatory)][Security.Cryptography.X509Certificates.X509Certificate2] $Certificate)
    # The shell pins the SHA-256 of the signing certificate's SubjectPublicKeyInfo DER (update/package.rs).
    $spki = $Certificate.PublicKey.ExportSubjectPublicKeyInfo()
    return ([Security.Cryptography.SHA256]::HashData($spki) | ForEach-Object { $_.ToString('x2') }) -join ''
}

if ($Remove) {
    foreach ($name in 'DESKTOP_CI_SIGNER', 'DESKTOP_CI_OTHER_SIGNER', 'DESKTOP_CI_ROOT') {
        $thumb = [Environment]::GetEnvironmentVariable($name)
        if (-not $thumb) { continue }
        foreach ($path in "Cert:\CurrentUser\My\$thumb", "Cert:\LocalMachine\Root\$thumb") {
            if ((Test-Path -LiteralPath $path) -and $PSCmdlet.ShouldProcess($path, 'Remove')) {
                Remove-Item -LiteralPath $path -DeleteKey -ErrorAction SilentlyContinue
                if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
            }
        }
    }
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    Write-Host 'The run signing identity is removed.'
    return
}

New-Item -ItemType Directory -Path $folder -Force | Out-Null
$notAfter = (Get-Date).AddDays(2)

# --- 1. The chain ---------------------------------------------------------------------------------------------------
$rootParams = @{
    Type              = 'Custom'
    Subject           = 'CN=Yanki CI throw-away root'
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
$signer = New-RunSigner 'CN=Yanki CI throw-away signer'
$other = New-RunSigner 'CN=Yanki CI throw-away other signer'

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
$ecdsa = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $spki = [Convert]::ToBase64String($ecdsa.ExportSubjectPublicKeyInfo())
    [IO.File]::WriteAllText($keyFile, [Convert]::ToBase64String($ecdsa.ExportPkcs8PrivateKey()))
}
finally { $ecdsa.Dispose() }

# --- 4. Public values for the later steps ----------------------------------------------------------------------------
$lines = @(
    "YANKI_UPDATE_KEYS=$spki",
    "YANKI_UPDATE_SIGNERS=$(Get-SpkiSha256 $signer)",
    "DESKTOP_CI_SIGNER=$($signer.Thumbprint)",
    "DESKTOP_CI_OTHER_SIGNER=$($other.Thumbprint)",
    "DESKTOP_CI_ROOT=$($root.Thumbprint)",
    "DESKTOP_UPDATE_KEY_FILE=$keyFile"
)
Add-Content -LiteralPath $env:GITHUB_ENV -Value $lines -Encoding utf8
Write-Host 'A throw-away signing identity exists for this run: a root trusted on this runner only, two code-signing certificates under it (keys not exportable), an update key in memory and in a file under RUNNER_TEMP. Nothing of it is printed, cached or uploaded.'
