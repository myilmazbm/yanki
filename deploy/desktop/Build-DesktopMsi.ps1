<#
.SYNOPSIS
    Builds the Yanki desktop shell (product build) and packages it into artifacts\Yanki.Desktop-<version>.msi with WiX v6.

.DESCRIPTION
    1. `cargo build --release` in clients\apps\desktop\src-tauri, without the test feature (-SkipCargo reuses the
       binary that is already in target\release). The product binary is built, never started.
    2. Copies yanki-desktop.exe to artifacts\desktop\stage and checks that it is a product build: the switches only
       the test build has (cargo feature test-run) must not be in it.
    3. With a certificate (-CertificateThumbprint or -CertificateFile): signs the staged binary with
       Sign-DesktopPackage.ps1 BEFORE it is packaged, so the package carries the signed binary.
    4. Compiles Yanki.Desktop.wxs into artifacts\Yanki.Desktop-<version>.msi (dotnet tool `wix`, the repository's
       tool manifest, no WiX extension).
    5. With a certificate: signs the package, then verifies both signatures (Sign-DesktopPackage.ps1).

    The version is the shell's own (clients\apps\desktop\src-tauri\Cargo.toml, package.version), never a parameter:
    the updater compares the version a manifest names with the version the running binary was built with, so the
    package and the binary inside it must say the same. tauri.conf.json must carry the same version.

    LICENSE (installed as LICENSE.txt) and THIRD-PARTY-NOTICES.md are packaged next to the binary; the build stops
    when either is missing. Next to them goes THIRD-PARTY-NOTICES-rust-std.html: the notices of the Rust standard
    library linked into the binary and of what it is built from, copied unchanged at build time from the toolchain
    that builds yanki-desktop.exe (`share/doc/rust/COPYRIGHT-library.html` under `rustc --print sysroot`, asked in the
    shell's folder, where cargo builds). The build stops when rustc is not found, when that file is missing, or when
    the binary was not built by that toolchain (the binary names its toolchain's commit, `rustc -vV` names the
    toolchain's; they must be equal). Everything is written under <repo>\artifacts, which is git-ignored. Nothing is
    installed and no certificate is created, imported or trusted by this script.

.PARAMETER OutputDir
    Where the .msi is written. Defaults to <repo>\artifacts.

.PARAMETER SkipCargo
    Reuse clients\apps\desktop\src-tauri\target\release\yanki-desktop.exe instead of building it. The Rust standard
    library's notices are then taken from the toolchain that rustc selects in the shell's folder NOW, which need not
    be the one that built the binary earlier (a toolchain updated or switched since). The build therefore compares the
    commit the binary names with that toolchain's commit and stops when they differ: the caller either builds again
    without -SkipCargo or selects the toolchain that built the binary (for example with a rustup override). When they
    are equal, the file is that toolchain's own, the same file a build without -SkipCargo would have shipped.

.PARAMETER RehearsalVersion
    Package the same binary under this LOWER ProductVersion into artifacts\rehearsal\, as the older package the
    rehearsal of Test-DesktopMsi.ps1 updates from and refuses to downgrade to (-OlderMsiPath). Such a package is
    never shipped: its binary says the shell's own version, not the package's.

.PARAMETER CertificateThumbprint
    Sign with the certificate of this SHA-1 thumbprint from the My store of -CertificateStore (a production key on a
    token or in the store). Passed to Sign-DesktopPackage.ps1.

.PARAMETER CertificateStore
    CurrentUser (default) or LocalMachine.

.PARAMETER CertificateFile
    Sign with the certificate and key in this PFX file (a throw-away test certificate on a build machine).

.PARAMETER CertificatePassword
    Password of -CertificateFile.

.PARAMETER TimestampUrl
    RFC 3161 timestamp server. Without it the signatures carry no timestamp.

.PARAMETER SignToolPath
    signtool.exe to use; defaults to the newest x64 signtool of the Windows 10/11 SDK.

.PARAMETER AllowUntrustedRoot
    Accept signatures whose certificate does not chain to a root this machine trusts (a throw-away test certificate,
    K3). The signer must still be the named certificate.

.EXAMPLE
    .\deploy\desktop\Build-DesktopMsi.ps1
    Build and package, unsigned.

.EXAMPLE
    .\deploy\desktop\Build-DesktopMsi.ps1 -CertificateFile C:\build\test-signing.pfx -CertificatePassword (Read-Host -AsSecureString) -AllowUntrustedRoot
    Build, sign the binary, package, sign the package (a throw-away test certificate, K3).
#>
[CmdletBinding(SupportsShouldProcess = $true, DefaultParameterSetName = 'Unsigned')]
param(
    [string] $OutputDir,

    [switch] $SkipCargo,

    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $RehearsalVersion,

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

    [Parameter(ParameterSetName = 'Store')]
    [Parameter(ParameterSetName = 'File')]
    [string] $TimestampUrl,

    [Parameter(ParameterSetName = 'Store')]
    [Parameter(ParameterSetName = 'File')]
    [string] $SignToolPath,

    [Parameter(ParameterSetName = 'Store')]
    [Parameter(ParameterSetName = 'File')]
    [switch] $AllowUntrustedRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$ShellDir = Join-Path $RepoRoot 'clients\apps\desktop\src-tauri'
$WxsPath = Join-Path $PSScriptRoot 'Yanki.Desktop.wxs'
$SignScript = Join-Path $PSScriptRoot 'Sign-DesktopPackage.ps1'
$ExeName = 'yanki-desktop.exe'
# Present only in the test build (cargo feature test-run, config.rs); short switches are compiled into integer
# compares, so the check looks for long ones.
$TestBuildMarkers = @('--test-browser-arg', '--test-policy-url', '--test-own-proxy')

function Invoke-Native {
    param(
        [Parameter(Mandatory)][string] $FilePath,
        [Parameter(Mandatory)][string[]] $Arguments,
        [string] $WorkingDirectory = $RepoRoot
    )
    Write-Verbose "$FilePath $($Arguments -join ' ')"
    Push-Location $WorkingDirectory
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "$FilePath $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }
}

# --- Version: the shell's own ---------------------------------------------------------------------------------
$cargoToml = Get-Content -LiteralPath (Join-Path $ShellDir 'Cargo.toml') -Raw
$packageSection = [regex]::Match($cargoToml, '(?ms)^\[package\]\s*$(.*?)(^\[|\z)')
$versionMatch = [regex]::Match($packageSection.Groups[1].Value, '(?m)^version\s*=\s*"([^"]+)"')
if (-not $versionMatch.Success) { throw 'package.version not found in Cargo.toml.' }
$Version = $versionMatch.Groups[1].Value
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)$' -or [int]$Matches[1] -gt 255 -or [int]$Matches[2] -gt 255 -or [int]$Matches[3] -gt 65535) {
    throw "Cargo.toml version '$Version' is not an MSI ProductVersion (<major>.<minor>.<build>, 255.255.65535 at most, no pre-release part)."
}
$tauriVersion = (Get-Content -LiteralPath (Join-Path $ShellDir 'tauri.conf.json') -Raw | ConvertFrom-Json).version
if ($tauriVersion -ne $Version) {
    throw "tauri.conf.json version '$tauriVersion' differs from Cargo.toml version '$Version'; they must be the same."
}
Write-Verbose "Version: $Version"
$PackageVersion = $Version
if ($RehearsalVersion) {
    if ([version]$RehearsalVersion -ge [version]$Version) {
        throw "-RehearsalVersion $RehearsalVersion must be lower than the shell's version $Version."
    }
    $PackageVersion = $RehearsalVersion
}

if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'artifacts' }
$StageDir = Join-Path $RepoRoot 'artifacts\desktop\stage'

# --- 1. Product binary ------------------------------------------------------------------------------------------
if (-not $SkipCargo) {
    if ($PSCmdlet.ShouldProcess($ShellDir, 'cargo build --release (product build, no test feature)')) {
        Invoke-Native cargo @('build', '--release', '--locked') -WorkingDirectory $ShellDir
    }
}
$builtExe = Join-Path $ShellDir "target\release\$ExeName"
if (-not (Test-Path -LiteralPath $builtExe)) { throw "$builtExe not found. Build without -SkipCargo." }

$builtVersion = (Get-Item -LiteralPath $builtExe).VersionInfo.ProductVersion
if ($builtVersion -ne $Version) {
    throw "$builtExe says version '$builtVersion', Cargo.toml '$Version'. Build again without -SkipCargo."
}

# --- 2. Stage and check ------------------------------------------------------------------------------------------
if ($PSCmdlet.ShouldProcess($StageDir, 'Stage the product binary')) {
    if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
    Copy-Item -LiteralPath $builtExe -Destination $StageDir
}
$stagedExe = Join-Path $StageDir $ExeName

$bytes = [IO.File]::ReadAllBytes($stagedExe)
$text = [Text.Encoding]::ASCII.GetString($bytes)
foreach ($marker in $TestBuildMarkers) {
    if ($text.Contains($marker)) {
        throw "$builtExe contains '$marker': it is a test build (feature test-run). Build the product binary without it."
    }
}
# The standard library's panic locations name the commit of the toolchain that compiled it: /rustc/<commit-hash>/.
$exeToolchains = @([regex]::Matches($text, '/rustc/([0-9a-f]{40})/') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
$bytes = $null; $text = $null

# --- 2b. The Rust standard library's notices ---------------------------------------------------------------------
# The toolchain that builds the binary carries the notices of the standard library linked into it and of what that is
# built from (`share/doc/rust/COPYRIGHT-library.html` under `rustc --print sysroot`, part of rustup's rustc component).
# It is shipped unchanged as THIRD-PARTY-NOTICES-rust-std.html (THIRD-PARTY-NOTICES.md, "The desktop application:
# what is not a crate"). rustc is asked in the shell's folder, the folder cargo builds in, so a rustup override there
# applies to both; and its commit must be the one the binary names, so -SkipCargo cannot pair the binary with the
# notices of another toolchain.
if (-not (Get-Command rustc -CommandType Application -ErrorAction SilentlyContinue)) {
    throw 'rustc not found: the package ships the notices file of the Rust toolchain that built yanki-desktop.exe.'
}
Push-Location $ShellDir
try {
    $rustcInfo = @(& rustc -vV)
    if ($LASTEXITCODE -ne 0) { throw "rustc -vV failed with exit code $LASTEXITCODE." }
    $sysroot = @(& rustc --print sysroot)[0]
    if ($LASTEXITCODE -ne 0) { throw "rustc --print sysroot failed with exit code $LASTEXITCODE." }
}
finally {
    Pop-Location
}
$commitLine = @($rustcInfo | Where-Object { $_ -match '^commit-hash:\s*([0-9a-f]{40})\s*$' })
if ($commitLine.Count -ne 1) {
    throw "rustc -vV names no commit hash; the build cannot tell whether this toolchain built $builtExe."
}
$rustcCommit = ([regex]::Match($commitLine[0], '[0-9a-f]{40}')).Value
if ($exeToolchains.Count -ne 1 -or $exeToolchains[0] -ne $rustcCommit) {
    throw ("$builtExe was built by the Rust toolchain of commit(s) '$($exeToolchains -join ', ')', but rustc in $ShellDir " +
        "is commit $rustcCommit. The package ships the notices of the toolchain that built the binary: build again " +
        'without -SkipCargo, or select that toolchain.')
}
$rustStdNoticesSource = Join-Path $sysroot.Trim() 'share\doc\rust\COPYRIGHT-library.html'
if (-not (Test-Path -LiteralPath $rustStdNoticesSource -PathType Leaf)) {
    throw "$rustStdNoticesSource not found: the Rust toolchain that built yanki-desktop.exe must carry the standard library's notices; the package ships them."
}
$rustStdNoticesFile = Join-Path $StageDir 'THIRD-PARTY-NOTICES-rust-std.html'
if ($PSCmdlet.ShouldProcess($rustStdNoticesFile, "Copy the standard library's notices of the building toolchain")) {
    Copy-Item -LiteralPath $rustStdNoticesSource -Destination $rustStdNoticesFile
}
Write-Verbose "Rust standard library notices: $rustStdNoticesSource (toolchain commit $rustcCommit)"

$licenseFile = Join-Path $RepoRoot 'LICENSE'
$noticesFile = Join-Path $RepoRoot 'THIRD-PARTY-NOTICES.md'
$iconFile = Join-Path $ShellDir 'icons\icon.ico'
foreach ($required in @($licenseFile, $noticesFile, $iconFile)) {
    if (-not (Test-Path -LiteralPath $required)) { throw "$required not found; the package carries it." }
}

# --- 3. Sign the binary (optional) -------------------------------------------------------------------------------
$signArgs = $null
if ($PSCmdlet.ParameterSetName -ne 'Unsigned') {
    $signArgs = @{}
    if ($PSCmdlet.ParameterSetName -eq 'Store') {
        $signArgs.CertificateThumbprint = $CertificateThumbprint
        $signArgs.CertificateStore = $CertificateStore
    }
    else {
        $signArgs.CertificateFile = $CertificateFile
        if ($CertificatePassword) { $signArgs.CertificatePassword = $CertificatePassword }
    }
    if ($TimestampUrl) { $signArgs.TimestampUrl = $TimestampUrl }
    if ($SignToolPath) { $signArgs.SignToolPath = $SignToolPath }
    if ($AllowUntrustedRoot) { $signArgs.AllowUntrustedRoot = $true }
    if ($PSCmdlet.ShouldProcess($stagedExe, 'Sign the binary')) {
        & $SignScript -Path $stagedExe @signArgs
    }
}

# --- 4. Package --------------------------------------------------------------------------------------------------
if ($RehearsalVersion) { $OutputDir = Join-Path $OutputDir 'rehearsal' }
if (-not (Test-Path -LiteralPath $OutputDir)) {
    if ($PSCmdlet.ShouldProcess($OutputDir, 'Create output directory')) {
        New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    }
}
$msiPath = Join-Path $OutputDir "Yanki.Desktop-$PackageVersion.msi"

if ($PSCmdlet.ShouldProcess('wix', 'dotnet tool restore')) {
    Invoke-Native dotnet @('tool', 'restore')
}

$wixArgs = @(
    'wix', 'build',
    '-arch', 'x64',
    '-nologo',
    '-d', "ExePath=$stagedExe",
    '-d', "ProductVersion=$PackageVersion",
    '-d', "LicenseFile=$licenseFile",
    '-d', "NoticesFile=$noticesFile",
    '-d', "RustStdNoticesFile=$rustStdNoticesFile",
    '-d', "IconFile=$iconFile",
    '-out', $msiPath, $WxsPath
)
if ($PSCmdlet.ShouldProcess($msiPath, 'wix build')) {
    Invoke-Native dotnet $wixArgs
}

# --- 5. Sign the package (optional) ------------------------------------------------------------------------------
if ($signArgs -and $PSCmdlet.ShouldProcess($msiPath, 'Sign the package')) {
    & $SignScript -Path $msiPath @signArgs
}

if (Test-Path -LiteralPath $msiPath) {
    $item = Get-Item -LiteralPath $msiPath
    Write-Host ("MSI: {0} ({1:N1} MB)" -f $item.FullName, ($item.Length / 1MB))
    Write-Output $item.FullName
}
