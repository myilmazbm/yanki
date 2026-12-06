<#
.SYNOPSIS
    Authenticode-signs the desktop binary or the desktop package with the certificate the caller names, then verifies
    that the file carries exactly that signer.

.DESCRIPTION
    Build-DesktopMsi.ps1 calls it twice: first for yanki-desktop.exe (before it is packaged), then for the .msi. It can
    also be run by hand on either file.

    The certificate is named by the caller, one of two ways, and nothing else is ever used:
      * -CertificateThumbprint: a certificate in the My store of the current user or of the machine
        (-CertificateStore), as a production key on a token or in the store would be. signtool is given the store
        and the SHA-1 thumbprint (/s My [/sm] /sha1); it is never given /a (automatic choice) or a subject name.
      * -CertificateFile: a PFX file with its password, as a throw-away test certificate on a build machine would be
        (K3). signtool is given the file and the thumbprint of the one certificate in it that has a private key
        (/f /sha1).

    What the script does not do: it creates no certificate and no key, imports nothing into a certificate store,
    trusts nothing, writes no key file and no response file, and never opens a store for writing (the store mode
    reads the certificate through the Cert: drive). The PFX is read in memory with an ephemeral key set, only to learn
    the thumbprint of its certificate. The password reaches signtool on its command line (/p): run the file mode only
    on a build machine.

    After signing, the signature of the file is read back (Get-AuthenticodeSignature) and must be intact and made by
    the named certificate. A certificate that does not chain to a trusted root (a throw-away test certificate on a
    build machine that does not trust it) is accepted only with -AllowUntrustedRoot; the hash must match either way.
    With -TimestampUrl the signature is timestamped (RFC 3161, SHA-256).

.PARAMETER Path
    The files to sign (yanki-desktop.exe, Yanki.Desktop-<v>.msi).

.PARAMETER CertificateThumbprint
    SHA-1 thumbprint of the signing certificate in the My store.

.PARAMETER CertificateStore
    CurrentUser (default) or LocalMachine.

.PARAMETER CertificateFile
    PFX file holding the signing certificate and its private key.

.PARAMETER CertificatePassword
    Password of the PFX file.

.PARAMETER TimestampUrl
    RFC 3161 timestamp server (http or https). Optional.

.PARAMETER AllowUntrustedRoot
    Accept a signature whose chain ends in an untrusted root (a test certificate). The signer must still be the named
    certificate and the hash must still match.

.PARAMETER SignToolPath
    signtool.exe to use. Defaults to the newest x64 signtool of the Windows 10/11 SDK.

.EXAMPLE
    .\Sign-DesktopPackage.ps1 -Path ..\..\artifacts\Yanki.Desktop-0.1.0.msi -CertificateThumbprint 0123...ABCD -TimestampUrl http://timestamp.corp.example
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory)]
    [string[]] $Path,

    [Parameter(Mandatory, ParameterSetName = 'Store')]
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string] $CertificateThumbprint,

    [Parameter(ParameterSetName = 'Store')]
    [ValidateSet('CurrentUser', 'LocalMachine')]
    [string] $CertificateStore = 'CurrentUser',

    [Parameter(Mandatory, ParameterSetName = 'File')]
    [string] $CertificateFile,

    [Parameter(ParameterSetName = 'File')]
    [securestring] $CertificatePassword,

    [ValidatePattern('^https?://')]
    [string] $TimestampUrl,

    [switch] $AllowUntrustedRoot,

    [string] $SignToolPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$CodeSigningEku = '1.3.6.1.5.5.7.3.3'

function Find-SignTool {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path -LiteralPath $kits)) { return $null }
    $candidates = @(Get-ChildItem -LiteralPath $kits -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
        Where-Object { Test-Path -LiteralPath $_ })
    if ($candidates.Count -gt 0) { return $candidates[0] }
    return $null
}

function Test-CodeSigningCertificate {
    param([Parameter(Mandatory)][Security.Cryptography.X509Certificates.X509Certificate2] $Certificate)
    if (-not $Certificate.HasPrivateKey) { throw "Certificate $($Certificate.Thumbprint) has no private key here." }
    $ekus = @($Certificate.Extensions | Where-Object { $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
    if ($ekus -notcontains $CodeSigningEku) { throw "Certificate $($Certificate.Thumbprint) is not a code-signing certificate (no EKU $CodeSigningEku)." }
    $now = Get-Date
    if ($now -lt $Certificate.NotBefore -or $now -gt $Certificate.NotAfter) {
        throw "Certificate $($Certificate.Thumbprint) is not valid now ($($Certificate.NotBefore) to $($Certificate.NotAfter))."
    }
}

if (-not $SignToolPath) { $SignToolPath = Find-SignTool }
if (-not $SignToolPath -or -not (Test-Path -LiteralPath $SignToolPath)) {
    throw 'signtool.exe not found. Install the Windows SDK signing tools or pass -SignToolPath.'
}

$files = foreach ($p in $Path) {
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "File not found: $p" }
    (Resolve-Path -LiteralPath $p).Path
}

# --- The named certificate, read only ----------------------------------------------------------------------------
$plainPassword = $null
if ($PSCmdlet.ParameterSetName -eq 'Store') {
    $thumbprint = $CertificateThumbprint.ToUpperInvariant()
    $certPath = "Cert:\$CertificateStore\My\$thumbprint"
    if (-not (Test-Path -LiteralPath $certPath)) { throw "No certificate $thumbprint in $CertificateStore\My." }
    Test-CodeSigningCertificate (Get-Item -LiteralPath $certPath)
    $selection = @('/s', 'My', '/sha1', $thumbprint)
    if ($CertificateStore -eq 'LocalMachine') { $selection = @('/sm') + $selection }
}
else {
    if (-not (Test-Path -LiteralPath $CertificateFile -PathType Leaf)) { throw "Certificate file not found: $CertificateFile" }
    $CertificateFile = (Resolve-Path -LiteralPath $CertificateFile).Path
    if ($CertificatePassword) {
        $plainPassword = [Runtime.InteropServices.Marshal]::PtrToStringBSTR(
            [Runtime.InteropServices.Marshal]::SecureStringToBSTR($CertificatePassword))
    }
    # In memory only: EphemeralKeySet keeps the private key out of every key store.
    $collection = New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
    $collection.Import($CertificateFile, $plainPassword, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    $withKey = @($collection | Where-Object { $_.HasPrivateKey })
    if ($withKey.Count -ne 1) { throw "$CertificateFile must hold exactly one certificate with a private key (found $($withKey.Count))." }
    Test-CodeSigningCertificate $withKey[0]
    $thumbprint = $withKey[0].Thumbprint.ToUpperInvariant()
    foreach ($c in $collection) { $c.Dispose() }
    $selection = @('/f', $CertificateFile, '/sha1', $thumbprint)
    if ($null -ne $plainPassword) { $selection += @('/p', $plainPassword) }
}
Write-Verbose "Signer: $thumbprint ($($PSCmdlet.ParameterSetName))"

# --- Sign and verify each file -----------------------------------------------------------------------------------
foreach ($file in $files) {
    if (-not $PSCmdlet.ShouldProcess($file, "Authenticode-sign with certificate $thumbprint")) { continue }
    $arguments = @('sign', '/fd', 'SHA256') + $selection
    if ($TimestampUrl) { $arguments += @('/tr', $TimestampUrl, '/td', 'SHA256') }
    $arguments += $file
    & $SignToolPath @arguments | Out-Null
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        # The arguments are not echoed: in the file mode they carry the password.
        throw "signtool sign failed for $file (exit code $code)."
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($null -eq $signature.SignerCertificate) { throw "$file carries no signature after signing ($($signature.Status))." }
    $signer = $signature.SignerCertificate.Thumbprint.ToUpperInvariant()
    if ($signer -ne $thumbprint) { throw "$file is signed by $signer, not by the named certificate $thumbprint." }
    $acceptable = @('Valid')
    if ($AllowUntrustedRoot) { $acceptable += @('UnknownError', 'NotTrusted') }
    if ($acceptable -notcontains [string]$signature.Status) {
        throw "$file signature status is $($signature.Status): $($signature.StatusMessage)"
    }
    if ($TimestampUrl -and $null -eq $signature.TimeStamperCertificate) { throw "$file has no timestamp although -TimestampUrl was given." }
    Write-Host ("signed: {0} (signer {1}, status {2}{3})" -f $file, $signer, $signature.Status,
        $(if ($signature.TimeStamperCertificate) { ', timestamped' } else { '' }))
}
$plainPassword = $null
