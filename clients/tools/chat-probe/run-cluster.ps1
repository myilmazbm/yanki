<#
.SYNOPSIS
    Brings up a small local cluster, runs yanki-chat-probe against it and tears the cluster down.

.DESCRIPTION
    The correctness smoke of the real client against the real server (docs/client-core.md, real engine and real server).
    A fresh run secret is generated for this run only; it lives in this process's environment and in the
    children's, and is never printed or written. SQL is the cluster's default LocalDB instance unless
    YANKILOAD_CONNECTION names another one (yanki-cluster's rule). The cluster is removed in every case.

    Prerequisites: the server solution is built (-Configuration) and the probe is built
    (pnpm --filter @yanki/chat-probe build).

.EXAMPLE
    ./run-cluster.ps1 -Report probe.json
    ./run-cluster.ps1 -ProbeArgs '--fault', 'drop-peer-message'
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',
    [ValidateRange(2, 3)]
    [int] $Nodes = 3,
    [ValidateRange(2, 1000)]
    [int] $Users = 20,
    [string] $Name = 'probe',
    [string] $Report,
    [string[]] $ProbeArgs = @()
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$cluster = Join-Path $repo "server\tools\Yanki.Cluster\bin\$Configuration\net10.0\yanki-cluster.exe"
$probe = Join-Path $PSScriptRoot 'dist\chat-probe.mjs'
foreach ($file in $cluster, $probe) {
    if (-not (Test-Path $file)) { throw "Not built: $file" }
}

$bytes = [byte[]]::new(36)
[System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
$env:YANKILOAD_RUN_SECRET = [Convert]::ToBase64String($bytes)
$root = Join-Path $env:LOCALAPPDATA "yanki-e2e\$Name"

$code = 4
try {
    # A small plan: the probe needs two seeded users; the seed's DMs and groups give the cold /sync real rows.
    # No processor masks: this is a correctness run, not a measurement (and a CI runner has few cores).
    & $cluster up --name $Name --nodes $Nodes --users $Users --affinity none `
        --seed:messages 500 --seed:groups 10 --seed:channels 1 --seed:channel-max 20 --seed:channels-1k 0
    if ($LASTEXITCODE -ne 0) { throw "yanki-cluster up exited with $LASTEXITCODE" }

    $arguments = @($probe, '--cluster', $root, '--cluster-tool', $cluster) + $ProbeArgs
    if ($Report) { $arguments += @('--report', $Report) }
    & node @arguments
    $code = $LASTEXITCODE
    Write-Host "yanki-chat-probe exited with $code"
}
finally {
    & $cluster down --name $Name
    Remove-Item Env:YANKILOAD_RUN_SECRET
}
exit $code
