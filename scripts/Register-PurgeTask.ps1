<#
.SYNOPSIS
    Registers the weekly audit retention purge as a Windows scheduled task.
.DESCRIPTION
    Run from an elevated PowerShell prompt. The task runs RunPurge.ps1 every
    Sunday at 02:00 (change -At to suit). SQL Server Express has no SQL Server
    Agent, which is why a scheduled task is used.

    Run as a group Managed Service Account (no password needed):
        .\Register-PurgeTask.ps1 -TaskAccount 'DOMAIN\svc-audit-purge$' -LogDirectory 'C:\AuditServer\Logs'

    Run as an ordinary account (you are prompted for its password):
        .\Register-PurgeTask.ps1 -TaskAccount 'DOMAIN\svc-audit-purge' -Credential

    The account must already have been granted access with sql\02_PurgeAccess.sql
    and must have the "Log on as a batch job" right.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$TaskAccount,
    [switch]$Credential,
    [string]$ScriptPath = (Join-Path $PSScriptRoot "RunPurge.ps1"),
    [string]$LogDirectory = (Join-Path $env:ProgramData "AuditServer\Logs"),
    [string]$SqlInstance = ".\SQLEXPRESS",
    [string]$TaskName   = "AuditLog Retention Purge",
    [string]$At         = "02:00"
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $ScriptPath)) { throw "Script not found: $ScriptPath" }

$action = New-ScheduledTaskAction -Execute "powershell.exe" `
    -Argument ('-NonInteractive -ExecutionPolicy Bypass -File "{0}" -SqlInstance "{1}" -LogDirectory "{2}"' -f $ScriptPath, $SqlInstance, $LogDirectory)

$trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Sunday -At $At

$settings = New-ScheduledTaskSettingsSet `
    -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Hours 1) `
    -ExecutionTimeLimit (New-TimeSpan -Hours 2)

if ($Credential) {
    $cred = Get-Credential -UserName $TaskAccount -Message "Password for the purge task account"
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
        -Settings $settings -User $TaskAccount `
        -Password $cred.GetNetworkCredential().Password -RunLevel Highest | Out-Null
}
else {
    $principal = New-ScheduledTaskPrincipal -UserId $TaskAccount `
        -LogonType Password -RunLevel Highest
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
        -Settings $settings -Principal $principal | Out-Null
}

Write-Host "Scheduled task '$TaskName' registered for $TaskAccount (Sundays at $At)."
Write-Host "Test it now with: Start-ScheduledTask -TaskName '$TaskName'"
