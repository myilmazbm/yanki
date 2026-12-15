<#
.SYNOPSIS
    Puts the pinned, verified livekit-server.exe into a folder for the web flows' media rig.

.DESCRIPTION
    The flows never download anything: they take the media server's path from YANKIE2E_LIVEKIT
    (clients/apps/web/e2e/README.md). This script makes that file. It is a thin wrapper around the
    product's own deploy/livekit/Get-LiveKit.ps1, so the version and the SHA-256 are pinned in one
    place (that script's default -Version and $PinnedSha256) and cannot drift from what an
    installation gets: the archive comes from the official GitHub release, its SHA-256 must match
    the release's checksums.txt and the pin, and a mismatch stops before anything is unpacked.

    -SourceDir takes an archive fetched earlier (no network access); the files there are only read.
    Nothing is installed: the binary is copied into -Folder, the download cache is
    -Folder\download, and the unpacked archive is removed again.

.PARAMETER Folder
    Where livekit-server.exe is placed (created if missing). Outside the checkout.

.PARAMETER SourceDir
    A folder that already holds livekit_<version>_windows_amd64.zip; nothing is downloaded.

.EXAMPLE
    pwsh -NoProfile -File clients/apps/web/e2e/rig/fetch-livekit.ps1 -Folder $env:RUNNER_TEMP\livekit
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Folder,
    [string] $SourceDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$getLiveKit = Join-Path $PSScriptRoot '..\..\..\..\..\deploy\livekit\Get-LiveKit.ps1'
if (-not (Test-Path -LiteralPath $getLiveKit)) { throw "deploy/livekit/Get-LiveKit.ps1 not found next to this checkout." }

$Folder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Folder)
$download = Join-Path $Folder 'download'
$arguments = @{ InstallDir = $Folder; DownloadDir = $download }
if ($SourceDir) {
    $arguments.SourceDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SourceDir)
}

# The pinned version is Get-LiveKit.ps1's default; -Version is never passed from here.
& $getLiveKit @arguments

# The unpacked archive is not needed once the binary is copied (the archive stays as the cache).
Get-ChildItem -LiteralPath $download -Directory -Filter 'extract-*' -ErrorAction SilentlyContinue |
    Remove-Item -Recurse -Force

$exe = Join-Path $Folder 'livekit-server.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "livekit-server.exe is not in $Folder." }
Write-Host ''
Write-Host "YANKIE2E_LIVEKIT=$exe"
