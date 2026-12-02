<#
.SYNOPSIS
    Runs the audit retention purge and writes a dated log file.
.DESCRIPTION
    Calls [audit].[usp_PurgeExpiredEvents] through sqlcmd. Intended to be run
    by a scheduled task (see Register-PurgeTask.ps1). Compatible with
    Windows PowerShell 5.1. The log file name is built with an explicit date
    format, so it is not affected by regional settings.
#>
param(
    [string]$SqlInstance     = ".\SQLEXPRESS",
    [string]$Database        = "AuditLogDB",
    [int]   $RetentionYears  = 5,
    [string]$LogDirectory    = (Join-Path $env:ProgramData "AuditServer\Logs")
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $LogDirectory)) {
    New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
}

$logFile = Join-Path $LogDirectory ("purge_{0}.log" -f (Get-Date -Format "yyyyMMdd"))

"Purge started: {0}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss") | Out-File $logFile

$query = "EXEC [audit].[usp_PurgeExpiredEvents] @RetentionYears={0}" -f $RetentionYears
& sqlcmd -S $SqlInstance -d $Database -E -b -Q $query *>> $logFile
$exit = $LASTEXITCODE

"Purge finished: {0} (sqlcmd exit code {1})" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $exit |
    Out-File $logFile -Append

exit $exit
