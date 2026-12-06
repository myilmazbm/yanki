<#
.SYNOPSIS
    Sets the desktop shell's version in the three files that carry it, for a CI build of an older package.

.DESCRIPTION
    The desktop package's version is the shell's own (Build-DesktopMsi.ps1): Cargo.toml [package] version,
    tauri.conf.json "version", and the shell's own entry in Cargo.lock (cargo build --locked refuses a lock file that
    names another version). The CI job's real update round needs two installable versions whose binaries really
    differ: version A is the repository's version lowered by this script in the runner's checkout and built first,
    version B is the repository's version as committed. The edit is never committed; the job restores the files with
    `git checkout` before it builds B.

    Writes the three files in place (their line endings kept) and prints the version it set. Nothing else is touched.

.PARAMETER Version
    The version to set (MAJOR.MINOR.BUILD within the MSI's limits 255.255.65535).

.PARAMETER BelowCurrent
    Set a version lower than the current one instead: BUILD - 1 when BUILD > 0, else MINOR - 1 with BUILD 65535,
    else MAJOR - 1 with 255.65535. Fails when the current version is 0.0.0.

.EXAMPLE
    ./deploy/desktop/Set-DesktopVersion.ps1 -BelowCurrent
#>
[CmdletBinding(SupportsShouldProcess = $true, DefaultParameterSetName = 'Below')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Exact')]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,

    [Parameter(Mandatory, ParameterSetName = 'Below')]
    [switch] $BelowCurrent
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ShellDir = (Resolve-Path (Join-Path $PSScriptRoot '..\..\clients\apps\desktop\src-tauri')).Path
$files = @{
    Toml  = Join-Path $ShellDir 'Cargo.toml'
    Lock  = Join-Path $ShellDir 'Cargo.lock'
    Tauri = Join-Path $ShellDir 'tauri.conf.json'
}
$text = @{}
foreach ($k in $files.Keys) { $text[$k] = [IO.File]::ReadAllText($files[$k]) }

$tomlPattern = '(?ms)(^\[package\]\s*$.*?^version\s*=\s*")([^"]+)(")'
$current = [regex]::Match($text.Toml, $tomlPattern)
if (-not $current.Success) { throw 'package.version not found in Cargo.toml.' }
$old = $current.Groups[2].Value
if ($old -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "Cargo.toml version '$old' is not MAJOR.MINOR.BUILD." }
$parts = @([int]$Matches[1], [int]$Matches[2], [int]$Matches[3])

if ($BelowCurrent) {
    if ($parts[2] -gt 0) { $new = '{0}.{1}.{2}' -f $parts[0], $parts[1], ($parts[2] - 1) }
    elseif ($parts[1] -gt 0) { $new = '{0}.{1}.65535' -f $parts[0], ($parts[1] - 1) }
    elseif ($parts[0] -gt 0) { $new = '{0}.255.65535' -f ($parts[0] - 1) }
    else { throw 'The current version is 0.0.0; there is no lower one.' }
}
else {
    $new = $Version
}
$check = $new.Split('.') | ForEach-Object { [int]$_ }
if ($check[0] -gt 255 -or $check[1] -gt 255 -or $check[2] -gt 65535) { throw "$new is beyond the MSI's limits (255.255.65535)." }

$lockPattern = '(?m)(^name = "yanki-desktop"\r?\nversion = ")' + [regex]::Escape($old) + '(")'
$tauriPattern = '("version"\s*:\s*")' + [regex]::Escape($old) + '(")'
foreach ($pair in @(@('Lock', $lockPattern), @('Tauri', $tauriPattern))) {
    $count = [regex]::Matches($text[$pair[0]], $pair[1]).Count
    if ($count -ne 1) { throw "$($files[$pair[0]]): expected one version $old of the shell, found $count." }
}

$text.Toml = [regex]::new($tomlPattern).Replace($text.Toml, "`${1}$new`${3}", 1)
$text.Lock = [regex]::new($lockPattern).Replace($text.Lock, "`${1}$new`${2}", 1)
$text.Tauri = [regex]::new($tauriPattern).Replace($text.Tauri, "`${1}$new`${2}", 1)
if (($text.Tauri | ConvertFrom-Json).version -ne $new) { throw 'tauri.conf.json: the top-level version did not change.' }

foreach ($k in $files.Keys) {
    if ($PSCmdlet.ShouldProcess($files[$k], "Set the shell's version $old -> $new")) {
        [IO.File]::WriteAllText($files[$k], $text[$k], [Text.UTF8Encoding]::new($false))
    }
}
Write-Output $new
