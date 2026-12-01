<#
.SYNOPSIS
    Publishes the Yanki host and builds the per-machine Yanki Server MSI with WiX v6.

.DESCRIPTION
    Runs `dotnet publish` for server/src/Yanki.Server (win-x64, self-contained, single file),
    restores the local WiX dotnet tool and then compiles deploy/windows/msi/Yanki.Server.wxs into artifacts/Yanki.Server-<version>.msi.

    The web application is part of the package: the publish takes the build output of clients/apps/web
    (clients/apps/web/dist, or -WebDist) into the folder web next to yanki.exe and fails when it is missing;
    build it first (pnpm -C clients --filter @yanki/web build). The package carries that folder as the web
    build made it, its precompressed .br and .gz copies included: compression is the web build's work, so a
    plain publish, the MSI and Install-Yanki.ps1 carry the same files. Source maps never ship (the publish
    leaves them out, and this script refuses a publish folder that has one). -SkipWeb builds an API-only
    package.

    The repository's LICENSE (installed as LICENSE.txt) and THIRD-PARTY-NOTICES.md are packaged next to the host;
    the script stops when either is missing.

    Everything is written under <repo>/artifacts, which is git-ignored.

.PARAMETER Version
    MSI ProductVersion. Defaults to VersionPrefix from server/Directory.Build.props.
    Must be <major>.<minor>.<build> with major/minor <= 255 and build <= 65535.

.PARAMETER PublishDir
    Directory harvested into the MSI. Defaults to <repo>/artifacts/publish.

.PARAMETER OutputDir
    Where the .msi is written. Defaults to <repo>/artifacts.

.PARAMETER SkipPublish
    Reuse an existing publish output instead of running `dotnet publish` again.

.PARAMETER WebDist
    Build output of the web application. Defaults to <repo>/clients/apps/web/dist.

.PARAMETER SkipWeb
    Publish and package without the web application (the node serves the API only).

.EXAMPLE
    .\Build-Msi.ps1
    Publish and build artifacts\Yanki.Server-0.1.0.msi.

.EXAMPLE
    .\Build-Msi.ps1 -Version 1.2.3 -SkipPublish
    Re-package an already published tree under a different version.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,

    [string] $PublishDir,

    [string] $OutputDir,

    [switch] $SkipPublish,

    [string] $WebDist,

    [switch] $SkipWeb
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$WxsPath = Join-Path $PSScriptRoot 'Yanki.Server.wxs'
$ExeName = 'yanki.exe'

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

if (-not $Version) {
    $propsPath = Join-Path $RepoRoot 'server\Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath)) {
        throw "Cannot infer version: $propsPath not found. Pass -Version explicitly."
    }
    $props = [xml](Get-Content -LiteralPath $propsPath -Raw)
    $node = $props.SelectSingleNode('//PropertyGroup/VersionPrefix')
    if (-not $node) { throw "VersionPrefix not found in $propsPath. Pass -Version explicitly." }
    $Version = $node.InnerText.Trim()
    Write-Verbose "Version inferred from Directory.Build.props: $Version"
}

if (-not $PublishDir) { $PublishDir = Join-Path $RepoRoot 'artifacts\publish' }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'artifacts' }

if (-not $SkipPublish) {
    # The web folder is rebuilt by every publish: a previous build's hashed files must not ship again.
    $publishedWeb = Join-Path $PublishDir 'web'
    if ((Test-Path -LiteralPath $publishedWeb) -and $PSCmdlet.ShouldProcess($publishedWeb, 'Remove the previous web folder')) {
        Remove-Item -LiteralPath $publishedWeb -Recurse -Force
    }

    $webArguments = if ($SkipWeb) {
        @('-p:YankiWeb=skip')
    }
    elseif ($WebDist) {
        @('-p:YankiWeb=require', "-p:YankiWebDist=$((Resolve-Path -LiteralPath $WebDist).Path)")
    }
    else {
        @('-p:YankiWeb=require')
    }

    if ($PSCmdlet.ShouldProcess($PublishDir, 'dotnet publish Yanki.Server (win-x64, self-contained, single file)')) {
        Invoke-Native dotnet (@(
            'publish', 'server/src/Yanki.Server',
            '-c', 'Release',
            '-r', 'win-x64',
            '--self-contained',
            '-p:PublishSingleFile=true',
            "-p:Version=$Version",
            '-o', $PublishDir,
            '-m:1', '-p:NodeReuse=false'
        ) + $webArguments)
    }
}

if (-not (Test-Path -LiteralPath $PublishDir)) {
    throw "Publish directory not found: $PublishDir. Run without -SkipPublish first."
}
$PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path

if (-not (Test-Path -LiteralPath (Join-Path $PublishDir $ExeName))) {
    throw "Host executable $ExeName not found in $PublishDir."
}

$publishedWeb = Join-Path $PublishDir 'web'
if ($SkipWeb) {
    if (Test-Path -LiteralPath $publishedWeb) {
        throw "-SkipWeb was given but $publishedWeb exists. Publish again without -SkipPublish, or remove it."
    }
}
else {
    if (-not (Test-Path -LiteralPath (Join-Path $publishedWeb 'index.html'))) {
        throw "The web application is missing from $PublishDir (web\index.html). Build clients/apps/web, or pass -SkipWeb."
    }
    # A source map would hand out the application's source; the publish leaves them out, so one here is a
    # publish folder made some other way (-SkipPublish).
    # A precompressed copy of a map (x.map.br, x.map.gz) carries the same source.
    $maps = @(Get-ChildItem -LiteralPath $publishedWeb -Recurse -File | Where-Object { $_.Name -match '\.map(\.(br|gz))?$' })
    if ($maps.Count -gt 0) {
        throw "Source maps must not ship, but $($maps.Count) were found under $publishedWeb (first: $($maps[0].FullName)). Publish again without -SkipPublish."
    }
    $variants = @(Get-ChildItem -LiteralPath $publishedWeb -Recurse -File | Where-Object { $_.Extension -in '.br', '.gz' })
    if ($variants.Count -eq 0) {
        Write-Warning "The web application has no precompressed .br or .gz copies; the node will send every file uncompressed. Check the web build."
    }
    Write-Verbose "Web application: $(@(Get-ChildItem -LiteralPath $publishedWeb -Recurse -File).Count) files, $($variants.Count) precompressed copies."
}

if (-not (Test-Path -LiteralPath $OutputDir)) {
    if ($PSCmdlet.ShouldProcess($OutputDir, 'Create output directory')) {
        New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    }
}
$msiPath = Join-Path $OutputDir "Yanki.Server-$Version.msi"

# The project's licence and the third-party notices ship next to the host.
$licenseFile = Join-Path $RepoRoot 'LICENSE'
$noticesFile = Join-Path $RepoRoot 'THIRD-PARTY-NOTICES.md'
foreach ($required in @($licenseFile, $noticesFile)) {
    if (-not (Test-Path -LiteralPath $required)) { throw "$required not found; the MSI ships it." }
}

if ($PSCmdlet.ShouldProcess('wix', 'dotnet tool restore')) {
    Invoke-Native dotnet @('tool', 'restore')
}

# WIX1149 warns that the MsiServiceConfig / MsiServiceConfigFailureActions tables are
# documented as unreliable. Measured on Windows Server 2025 (lab VM, 2026-11-25):
#   * MsiServiceConfig (ServiceConfig DelayedAutoStart="yes") works; the package keeps it.
#   * MsiServiceConfigFailureActions does not: restart actions fail with
#     "Failed to change current configuration of failure action ... Error: 5" and
#     error 1939, rolling the install back. The package therefore has no
#     ServiceConfigFailureActions; the custom action ConfigureServiceRecovery runs
#     sc.exe failure instead (see Yanki.Server.wxs).
# The warning is still raised for ServiceConfig, hence -sw1149.
$wixArgs = @(
    'wix', 'build',
    '-arch', 'x64',
    '-nologo',
    '-sw1149',
    '-d', "PublishDir=$PublishDir",
    '-d', "ExeName=$ExeName",
    '-d', "ProductVersion=$Version",
    '-d', "LicenseFile=$licenseFile",
    '-d', "NoticesFile=$noticesFile",
    '-out', $msiPath, $WxsPath
)

if ($PSCmdlet.ShouldProcess($msiPath, 'wix build')) {
    Invoke-Native dotnet $wixArgs
    $item = Get-Item -LiteralPath $msiPath
    Write-Host ("MSI: {0} ({1:N1} MB)" -f $item.FullName, ($item.Length / 1MB))
    Write-Output $item.FullName
}
