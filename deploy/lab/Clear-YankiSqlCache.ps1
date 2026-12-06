<#
.SYNOPSIS
    The SQL-side cold-cache step of the M2 data run (docs/load-tools.md, section 1.3, item 5): prints exactly what it runs,
    then runs it. Never part of the load tool.

.DESCRIPTION
    Run on the machine that reaches SQL, right before 'yanki-cluster data --phase history-cold'. Windows
    authentication only (no password on the command line or in a file).

    The default step is database scoped: only the pages of <database> leave the buffer pool, every other database on
    the instance keeps its cache (a server shared with other projects stays as it was). The statements, in order:

        USE [<database>];
        SELECT CASE WHEN OBJECT_ID(N'yanki_seed.state') IS NULL THEN 0 ELSE 1 END;   -- stops unless 1
        SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID(N'<database>');   -- pages before
        CHECKPOINT;
        USE [master];
        ALTER DATABASE [<database>] SET OFFLINE WITH ROLLBACK IMMEDIATE;
        ALTER DATABASE [<database>] SET ONLINE;
        SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID(N'<database>');   -- pages after
        SELECT SUM(num_of_reads), SUM(num_of_bytes_read) FROM sys.dm_io_virtual_file_stats(DB_ID(N'<database>'), NULL);

    The marker check comes first: without yanki-seed's marker table (yanki_seed.state) the script stops before
    anything else runs, since a database that yanki-seed did not create is not a load database. SET OFFLINE WITH
    ROLLBACK IMMEDIATE ends every session in that database (stop the node before the step and start it after).
    The step needs ALTER on the database and VIEW SERVER STATE. The file read counter starts again when the database
    comes back online.

    -WholeInstance replaces OFFLINE/ONLINE with DBCC DROPCLEANBUFFERS, which empties the buffer pool of the whole
    instance (every database on it) and needs sysadmin. It is for a dedicated SQL Server only, never for a server
    that other projects use.

    -ReadsOnly prints the database's pages in the buffer pool and the read counter and changes nothing: right before
    the run (node started) both go into the record, the counter as the run's starting point; after the run the
    difference of the counter divided by the run's history requests is the physical reads per request. -WhatIf
    prints and runs nothing.

.PARAMETER WholeInstance
    Empty the buffer pool of the whole instance (DBCC DROPCLEANBUFFERS). Dedicated SQL Server only.

.EXAMPLE
    powershell -NoProfile -File Clear-YankiSqlCache.ps1 -Server sql01.corp.example -Database yanki_load

.EXAMPLE
    powershell -NoProfile -File Clear-YankiSqlCache.ps1 -Server sql01.corp.example -Database yanki_load -ReadsOnly
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $true)] [string] $Server,
    [Parameter(Mandatory = $true)] [ValidatePattern('^[A-Za-z0-9_]{1,100}$')] [string] $Database,
    [switch] $ReadsOnly,
    [switch] $WholeInstance
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($ReadsOnly -and $WholeInstance) {
    throw '-ReadsOnly and -WholeInstance exclude each other.'
}

$marker = "SELECT CASE WHEN OBJECT_ID(N'yanki_seed.state') IS NULL THEN 0 ELSE 1 END;"
$pages = "SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID(N'$Database');"
$reads = "SELECT SUM(num_of_reads) AS reads, SUM(num_of_bytes_read) AS bytes_read FROM sys.dm_io_virtual_file_stats(DB_ID(N'$Database'), NULL);"

# Each step: the statement and how its result is shown (Marker, Pages, Reads, or Run).
$steps = [System.Collections.Generic.List[object]]::new()
function Add-Step([string] $Sql, [string] $Kind) { $steps.Add([pscustomobject]@{ Sql = $Sql; Kind = $Kind }) }
Add-Step "USE [$Database];" 'Run'
Add-Step $marker 'Marker'
Add-Step $pages 'Pages'
if ($ReadsOnly) {
    Add-Step $reads 'Reads'
}
elseif ($WholeInstance) {
    Add-Step 'CHECKPOINT;' 'Run'
    Add-Step 'DBCC DROPCLEANBUFFERS;' 'Run'
    Add-Step $pages 'Pages'
    Add-Step $reads 'Reads'
}
else {
    Add-Step 'CHECKPOINT;' 'Run'
    Add-Step 'USE [master];' 'Run'
    Add-Step "ALTER DATABASE [$Database] SET OFFLINE WITH ROLLBACK IMMEDIATE;" 'Offline'
    Add-Step "ALTER DATABASE [$Database] SET ONLINE;" 'Online'
    Add-Step $pages 'Pages'
    Add-Step $reads 'Reads'
}

Write-Output "Server: $Server  Database: $Database"
Write-Output 'Statements, in order:'
$steps | ForEach-Object { Write-Output "  $($_.Sql)" }

$what = if ($ReadsOnly) { 'read the I/O counter and the pages in the buffer pool' }
elseif ($WholeInstance) { 'CHECKPOINT and DBCC DROPCLEANBUFFERS (the whole instance; dedicated server only)' }
else { "CHECKPOINT, then $Database offline and online again (ends its sessions; only its pages leave the buffer pool)" }
# -ReadsOnly changes nothing, so it does not ask (ConfirmImpact High would otherwise prompt and, without a console, fail).
if ($ReadsOnly) {
    if ($WhatIfPreference) {
        return
    }
}
elseif (-not $PSCmdlet.ShouldProcess("$Server / $Database", $what)) {
    return
}

$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Data Source'] = $Server
$builder['Initial Catalog'] = 'master'
$builder['Integrated Security'] = $true
$builder['Connect Timeout'] = 15
$builder['Pooling'] = $false
$connection = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
$pagesSeen = 0
# Set once OFFLINE succeeded and cleared once ONLINE did: a failure in between must not leave the load database
# offline on a shared server (the finally block below tries again on a new connection).
$offline = $false
try {
    $connection.Open()
    foreach ($step in $steps) {
        $command = $connection.CreateCommand()
        $command.CommandText = $step.Sql
        $command.CommandTimeout = 600
        switch ($step.Kind) {
            'Marker' {
                if ([int] $command.ExecuteScalar() -ne 1) {
                    throw "Database $Database has no yanki_seed.state table: not a yanki-seed load database. Nothing was run."
                }

                Write-Output "Done: $($step.Sql)"
            }
            'Pages' {
                $label = if ($pagesSeen -eq 0) { 'before' } else { 'after' }
                if ($ReadsOnly) { $label = 'now' }
                $pagesSeen++
                Write-Output ("Pages of {0} in the buffer pool ({1}): {2} ({3:u})" -f $Database, $label, $command.ExecuteScalar(), (Get-Date).ToUniversalTime())
            }
            'Reads' {
                $reader = $command.ExecuteReader()
                try {
                    if ($reader.Read()) {
                        Write-Output ("Reads so far: {0} reads, {1} bytes ({2:u})" -f $reader.GetValue(0), $reader.GetValue(1), (Get-Date).ToUniversalTime())
                    }
                }
                finally {
                    $reader.Dispose()
                }
            }
            default {
                [void] $command.ExecuteNonQuery()
                if ($step.Kind -eq 'Offline') { $offline = $true }
                if ($step.Kind -eq 'Online') { $offline = $false }
                Write-Output "Done: $($step.Sql)"
            }
        }

        $command.Dispose()
    }
}
finally {
    $connection.Dispose()
    if ($offline) {
        # ONLINE did not run or failed (timeout, transient error, lost connection): one more try on a new connection.
        $state = 'unknown'
        $retry = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
        try {
            $retry.Open()
            $command = $retry.CreateCommand()
            $command.CommandTimeout = 600
            $command.CommandText = "ALTER DATABASE [$Database] SET ONLINE;"
            [void] $command.ExecuteNonQuery()
            $command.CommandText = "SELECT state_desc FROM sys.databases WHERE name = N'$Database';"
            $state = [string] $command.ExecuteScalar()
            Write-Output "Retried: ALTER DATABASE [$Database] SET ONLINE; state now $state"
        }
        catch {
            Write-Warning "Retrying SET ONLINE failed: $($_.Exception.Message)"
        }
        finally {
            $retry.Dispose()
        }

        if ($state -ne 'ONLINE') {
            Write-Warning "DATABASE $Database ON $Server MAY STILL BE OFFLINE (state: $state). Bring it back with: ALTER DATABASE [$Database] SET ONLINE;"
        }
    }
}
