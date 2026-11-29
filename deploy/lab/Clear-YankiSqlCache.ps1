<#
.SYNOPSIS
    The SQL-side cold-cache step of the M2 data run (docs/load-tools.md, "§1.3 madde 5"): prints exactly what it runs,
    then runs it. Never part of the load tool.

.DESCRIPTION
    Run on the machine that reaches SQL, right before 'yanki-cluster data --phase history-cold'. Windows
    authentication only (no password on the command line or in a file). The statements, in this order:

        USE [<database>];
        SELECT CASE WHEN OBJECT_ID(N'yanki_seed.state') IS NULL THEN 0 ELSE 1 END;   -- stops unless 1
        SELECT SUM(num_of_reads), SUM(num_of_bytes_read) FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL);
        CHECKPOINT;
        DBCC DROPCLEANBUFFERS;

    The second statement checks that the database carries yanki-seed's marker table (yanki_seed.state); without it the
    script stops before anything else runs: a database that yanki-seed did not create is not a load database.
    DBCC DROPCLEANBUFFERS empties the buffer pool of the whole instance (every database on it) and needs sysadmin.
    With -ReadsOnly only the read counter is printed (after the run: the difference divided by the run's history
    requests is the physical reads per request). -WhatIf prints and runs nothing.

.EXAMPLE
    powershell -NoProfile -File Clear-YankiSqlCache.ps1 -Server sql01.corp.example -Database yanki_load
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $true)] [string] $Server,
    [Parameter(Mandatory = $true)] [ValidatePattern('^[A-Za-z0-9_]{1,100}$')] [string] $Database,
    [switch] $ReadsOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$reads = 'SELECT SUM(num_of_reads) AS reads, SUM(num_of_bytes_read) AS bytes_read FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL);'
$marker = "SELECT CASE WHEN OBJECT_ID(N'yanki_seed.state') IS NULL THEN 0 ELSE 1 END;"
$statements = @("USE [$Database];", $marker, $reads)
if (-not $ReadsOnly) {
    $statements += 'CHECKPOINT;', 'DBCC DROPCLEANBUFFERS;'
}

Write-Output "Server: $Server  Database: $Database"
Write-Output 'Statements, in order:'
$statements | ForEach-Object { Write-Output "  $_" }

$what = if ($ReadsOnly) { 'read the I/O counter' } else { 'CHECKPOINT and DBCC DROPCLEANBUFFERS (the whole instance)' }
if (-not $PSCmdlet.ShouldProcess("$Server / $Database", $what)) {
    return
}

$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Data Source'] = $Server
$builder['Initial Catalog'] = 'master'
$builder['Integrated Security'] = $true
$builder['Connect Timeout'] = 15
$connection = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
try {
    $connection.Open()
    foreach ($statement in $statements) {
        $command = $connection.CreateCommand()
        $command.CommandText = $statement
        $command.CommandTimeout = 600
        if ($statement -eq $marker) {
            if ([int] $command.ExecuteScalar() -ne 1) {
                throw "Database $Database has no yanki_seed.state table: not a yanki-seed load database. Nothing was run."
            }

            Write-Output "Done: $statement"
        }
        elseif ($statement -eq $reads) {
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
        else {
            [void] $command.ExecuteNonQuery()
            Write-Output "Done: $statement"
        }

        $command.Dispose()
    }
}
finally {
    $connection.Dispose()
}
