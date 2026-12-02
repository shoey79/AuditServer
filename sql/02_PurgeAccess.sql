-- ============================================================
-- Audit Log Server - Purge account access (step 2 of 3)
--
-- The retention purge runs as a Windows scheduled task (see
-- scripts/Register-PurgeTask.ps1). The account that task runs as
-- needs permission to execute the purge procedure and nothing else.
--
-- REQUIRED SCRIPTING VARIABLE
--   PURGE_ACCOUNT  Windows account the scheduled task runs as, in
--                  DOMAIN\Account form (gMSA: include the trailing $).
--                  Use a different account from the web applications.
--
-- Run as a sysadmin login, after 01_CreateDatabase.sql:
--   sqlcmd -S .\SQLEXPRESS -E -v PURGE_ACCOUNT="DOMAIN\svc-audit-purge" -i 02_PurgeAccess.sql
--
--   SSMS: Query > SQLCMD Mode, then put this line first and execute:
--         :setvar PURGE_ACCOUNT "DOMAIN\svc-audit-purge"
--
-- Safe to re-run. If you run the purge as a sysadmin account instead,
-- this step is not needed.
-- ============================================================

USE [master];
GO

IF NOT EXISTS (
    SELECT * FROM sys.server_principals WHERE name = '$(PURGE_ACCOUNT)')
BEGIN
    CREATE LOGIN [$(PURGE_ACCOUNT)] FROM WINDOWS;
    PRINT 'Login $(PURGE_ACCOUNT) created.';
END
GO

USE [AuditLogDB];
GO

IF NOT EXISTS (
    SELECT * FROM sys.database_principals WHERE name = '$(PURGE_ACCOUNT)')
BEGIN
    CREATE USER [$(PURGE_ACCOUNT)] FOR LOGIN [$(PURGE_ACCOUNT)];
    PRINT 'User $(PURGE_ACCOUNT) created in AuditLogDB.';
END
GO

GRANT EXECUTE ON [audit].[usp_PurgeExpiredEvents] TO [$(PURGE_ACCOUNT)];
GO

PRINT '=== Purge access configured ===';
GO
