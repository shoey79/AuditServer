-- ============================================================
-- Audit Log Server - Database Setup (step 1 of 3)
-- SQL Server 2019 / 2022 (Express is sufficient)
--
-- REQUIRED SCRIPTING VARIABLE
--   APP_ACCOUNT  The Windows account the two IIS application pools
--                run as, in DOMAIN\Account form (for a gMSA include
--                the trailing $, e.g. DOMAIN\svc-audit$).
--
-- Run as a sysadmin login, in either of two ways:
--
--   sqlcmd -S .\SQLEXPRESS -E -v APP_ACCOUNT="DOMAIN\svc-audit" -i 01_CreateDatabase.sql
--
--   SSMS: Query > SQLCMD Mode, then put this line first and execute:
--         :setvar APP_ACCOUNT "DOMAIN\svc-audit"
--
-- Run 02_PurgeAccess.sql and 03_SerialEpochs.sql afterwards.
-- ============================================================

USE [master];
GO

IF NOT EXISTS (SELECT name FROM sys.databases WHERE name = 'AuditLogDB')
BEGIN
    CREATE DATABASE [AuditLogDB]
    COLLATE SQL_Latin1_General_CP1_CI_AS;
    PRINT 'Database AuditLogDB created.';
END
GO

USE [AuditLogDB];
GO

-- ============================================================
-- SCHEMA
-- ============================================================

IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = 'audit')
    EXEC('CREATE SCHEMA [audit]');
GO

-- ============================================================
-- MAIN AUDIT EVENTS TABLE
-- ============================================================

IF NOT EXISTS (
    SELECT * FROM sys.tables
    WHERE name = 'Events' AND schema_id = SCHEMA_ID('audit'))
BEGIN
    CREATE TABLE [audit].[Events]
    (
        -- DB surrogate key — auto-incrementing, never reused
        [EventID]     BIGINT           IDENTITY(1,1) NOT NULL,

        -- Serial from the sending application (1 to infinity)
        [Serial]      BIGINT           NOT NULL,

        -- Event datetime as supplied by sending app (GMT+0 / UTC)
        -- Format received: YYYY-MM-DD HH:MM:SS
        [EventTime]   DATETIME2(0)     NOT NULL,

        -- Short category e.g. "User Login", "Clock Changed"
        [Type]        NVARCHAR(100)    NOT NULL,

        -- Full description e.g. "Time Sync OK"
        [Description] NVARCHAR(500)    NOT NULL,

        -- User account or system that performed the action
        [Initiator]   NVARCHAR(256)    NOT NULL,

        -- Raw metadata — XML or JSON, stored as plain text.
        -- No schema enforcement; either format accepted.
        [Metadata]    NVARCHAR(MAX)    NULL,

        -- Housekeeping
        [ReceivedAt]  DATETIME2(0)     NOT NULL
            CONSTRAINT DF_Events_ReceivedAt DEFAULT SYSUTCDATETIME(),
        [SourceIP]    NVARCHAR(45)     NULL,
        [BatchID]     UNIQUEIDENTIFIER NULL,

        CONSTRAINT PK_Events PRIMARY KEY CLUSTERED ([EventID] ASC)
    );
    PRINT 'Table audit.Events created.';
END
GO

-- ============================================================
-- UPLOAD BATCHES — one row per JSON payload received
-- ============================================================

IF NOT EXISTS (
    SELECT * FROM sys.tables
    WHERE name = 'UploadBatches' AND schema_id = SCHEMA_ID('audit'))
BEGIN
    CREATE TABLE [audit].[UploadBatches]
    (
        [BatchID]        UNIQUEIDENTIFIER NOT NULL
            CONSTRAINT DF_Batch_ID DEFAULT NEWSEQUENTIALID(),
        [UploadedAt]     DATETIME2(0)     NOT NULL
            CONSTRAINT DF_Batch_UploadedAt DEFAULT SYSUTCDATETIME(),
        [UploadedByUser] NVARCHAR(256)    NULL,
        [SourceIP]       NVARCHAR(45)     NULL,
        [RowCount]       INT              NOT NULL DEFAULT 0,
        [FileName]       NVARCHAR(260)    NULL,
        [Status]         NVARCHAR(50)     NOT NULL DEFAULT 'Pending',
        [ErrorMessage]   NVARCHAR(MAX)    NULL,
        CONSTRAINT PK_UploadBatches PRIMARY KEY ([BatchID])
    );
    PRINT 'Table audit.UploadBatches created.';
END
GO

-- ============================================================
-- INDEXES
-- ============================================================

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Events_EventTime')
    CREATE NONCLUSTERED INDEX [IX_Events_EventTime]
        ON [audit].[Events] ([EventTime] ASC)
        INCLUDE ([EventID], [Serial], [Type], [Initiator], [Description]);

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Events_Type')
    CREATE NONCLUSTERED INDEX [IX_Events_Type]
        ON [audit].[Events] ([Type] ASC)
        INCLUDE ([EventID], [EventTime], [Initiator]);

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Events_Initiator')
    CREATE NONCLUSTERED INDEX [IX_Events_Initiator]
        ON [audit].[Events] ([Initiator] ASC)
        INCLUDE ([EventID], [EventTime], [Type]);

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Events_Serial')
    CREATE NONCLUSTERED INDEX [IX_Events_Serial]
        ON [audit].[Events] ([Serial] ASC);

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Events_ReceivedAt')
    CREATE NONCLUSTERED INDEX [IX_Events_ReceivedAt]
        ON [audit].[Events] ([ReceivedAt] ASC);
GO

-- ============================================================
-- STORED PROCEDURE: Insert batch from JSON
-- ============================================================
-- Expected JSON element:
-- {
--   "Serial":      12345,
--   "Time":        "2025-06-01 14:32:00",
--   "Type":        "User Login",
--   "Description": "Time Sync OK",
--   "Initiator":   "DOMAIN\\jdoe",
--   "Metadata":    "<event>...</event>"  or  "{\"key\":\"value\"}"
-- }
-- ============================================================

CREATE OR ALTER PROCEDURE [audit].[usp_InsertEventBatch]
    @JsonPayload NVARCHAR(MAX),
    @UploadedBy  NVARCHAR(256) = NULL,
    @SourceIP    NVARCHAR(45)  = NULL,
    @FileName    NVARCHAR(260) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @BatchID    UNIQUEIDENTIFIER = NEWID();
    DECLARE @RowCount   INT              = 0;
    DECLARE @ErrMsg     NVARCHAR(MAX);

    INSERT INTO [audit].[UploadBatches]
        ([BatchID],[UploadedByUser],[SourceIP],[FileName],[Status])
    VALUES
        (@BatchID, @UploadedBy, @SourceIP, @FileName, 'Pending');

    BEGIN TRY
        BEGIN TRANSACTION;

        INSERT INTO [audit].[Events]
            ([Serial],[EventTime],[Type],[Description],
             [Initiator],[Metadata],[SourceIP],[BatchID])
        SELECT
            ISNULL(TRY_CAST(j.[Serial] AS BIGINT), 0),
            TRY_CAST(j.[Time]        AS DATETIME2(0)),
            ISNULL(j.[Type],         'UNKNOWN'),
            ISNULL(j.[Description],  ''),
            ISNULL(j.[Initiator],    'UNKNOWN'),
            j.[Metadata],
            @SourceIP,
            @BatchID
        FROM OPENJSON(@JsonPayload)
        WITH (
            [Serial]      NVARCHAR(20)   '$.Serial',
            [Time]        NVARCHAR(30)   '$.Time',
            [Type]        NVARCHAR(100)  '$.Type',
            [Description] NVARCHAR(500)  '$.Description',
            [Initiator]   NVARCHAR(256)  '$.Initiator',
            [Metadata]    NVARCHAR(MAX)  '$.Metadata'
        ) AS j
        -- Skip rows where datetime is invalid
        WHERE TRY_CAST(j.[Time] AS DATETIME2(0)) IS NOT NULL
        -- Skip rows whose Serial already exists in the database.
        -- This prevents duplicates when the sending application
        -- re-submits previously uploaded records.
        AND NOT EXISTS (
            SELECT 1
            FROM [audit].[Events] ex
            WHERE ex.[Serial] = TRY_CAST(j.[Serial] AS BIGINT)
        );

        SET @RowCount = @@ROWCOUNT;

        UPDATE [audit].[UploadBatches]
           SET [Status]   = 'Success',
               [RowCount] = @RowCount
         WHERE [BatchID]  = @BatchID;

        COMMIT TRANSACTION;

        SELECT @BatchID  AS BatchID,
               @RowCount AS RowsInserted,
               'Success' AS Status;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        SET @ErrMsg = ERROR_MESSAGE();
        UPDATE [audit].[UploadBatches]
           SET [Status]       = 'Failed',
               [ErrorMessage] = @ErrMsg
         WHERE [BatchID] = @BatchID;
        THROW;
    END CATCH
END
GO

-- ============================================================
-- STORED PROCEDURE: Search / retrieve events
-- ============================================================

CREATE OR ALTER PROCEDURE [audit].[usp_SearchEvents]
    @EventID      BIGINT        = NULL,
    @Serial       BIGINT        = NULL,
    @Type         NVARCHAR(100) = NULL,
    @Initiator    NVARCHAR(256) = NULL,
    @Description  NVARCHAR(500) = NULL,
    @Metadata     NVARCHAR(500) = NULL,
    @DateTimeFrom DATETIME2(0)  = NULL,
    @DateTimeTo   DATETIME2(0)  = NULL,
    @SortField    NVARCHAR(20)  = 'Serial',
    @SortDesc     BIT           = 1,
    @PageNumber   INT           = 1,
    @PageSize     INT           = 100
AS
BEGIN
    SET NOCOUNT ON;

    IF @PageSize   > 1000 SET @PageSize   = 1000;
    IF @PageNumber < 1    SET @PageNumber = 1;

    -- Validate SortField against whitelist to prevent SQL injection
    IF @SortField NOT IN
        ('Serial','EventTime','Type','Initiator','Description','EventID')
        SET @SortField = 'Serial';

    -- When searching by EventID or Serial, ignore date range filters.
    -- These are exact unique lookups — requiring a date range would
    -- prevent results unless the caller happened to know the date.
    DECLARE @EffectiveDateFrom DATETIME2(0) =
        CASE WHEN @EventID IS NOT NULL OR @Serial IS NOT NULL
             THEN NULL ELSE @DateTimeFrom END;

    DECLARE @EffectiveDateTo DATETIME2(0) =
        CASE WHEN @EventID IS NOT NULL OR @Serial IS NOT NULL
             THEN NULL ELSE @DateTimeTo END;

    SELECT
        e.[EventID],
        e.[Serial],
        e.[EventTime],
        e.[Type],
        e.[Description],
        e.[Initiator],
        e.[Metadata],
        e.[ReceivedAt],
        e.[SourceIP],
        e.[BatchID],
        COUNT(*) OVER() AS TotalCount
    FROM [audit].[Events] e
    WHERE
        (@EventID      IS NULL OR e.[EventID]     =     @EventID)
    AND (@Serial       IS NULL OR e.[Serial]      =     @Serial)
    AND (@Type         IS NULL OR e.[Type]        LIKE '%' + @Type        + '%')
    AND (@Initiator    IS NULL OR e.[Initiator]   LIKE '%' + @Initiator   + '%')
    AND (@Description  IS NULL OR e.[Description] LIKE '%' + @Description + '%')
    AND (@Metadata     IS NULL OR e.[Metadata]    LIKE '%' + @Metadata    + '%')
    AND (@EffectiveDateFrom IS NULL OR e.[EventTime] >= @EffectiveDateFrom)
    AND (@EffectiveDateTo   IS NULL OR e.[EventTime] <= @EffectiveDateTo)
    ORDER BY
        CASE WHEN @SortField = 'Serial'      AND @SortDesc = 1 THEN e.[Serial]      END DESC,
        CASE WHEN @SortField = 'Serial'      AND @SortDesc = 0 THEN e.[Serial]      END ASC,
        CASE WHEN @SortField = 'EventTime'   AND @SortDesc = 1 THEN e.[EventTime]   END DESC,
        CASE WHEN @SortField = 'EventTime'   AND @SortDesc = 0 THEN e.[EventTime]   END ASC,
        CASE WHEN @SortField = 'Type'        AND @SortDesc = 1 THEN e.[Type]        END DESC,
        CASE WHEN @SortField = 'Type'        AND @SortDesc = 0 THEN e.[Type]        END ASC,
        CASE WHEN @SortField = 'Initiator'   AND @SortDesc = 1 THEN e.[Initiator]   END DESC,
        CASE WHEN @SortField = 'Initiator'   AND @SortDesc = 0 THEN e.[Initiator]   END ASC,
        CASE WHEN @SortField = 'Description' AND @SortDesc = 1 THEN e.[Description] END DESC,
        CASE WHEN @SortField = 'Description' AND @SortDesc = 0 THEN e.[Description] END ASC,
        CASE WHEN @SortField = 'EventID'     AND @SortDesc = 1 THEN e.[EventID]     END DESC,
        CASE WHEN @SortField = 'EventID'     AND @SortDesc = 0 THEN e.[EventID]     END ASC,
        e.[Serial] DESC
    OFFSET (@PageNumber - 1) * @PageSize ROWS
    FETCH NEXT @PageSize ROWS ONLY;
END
GO

-- ============================================================
-- STORED PROCEDURE: 5-year retention purge (batched)
-- ============================================================

CREATE OR ALTER PROCEDURE [audit].[usp_PurgeExpiredEvents]
    @RetentionYears INT = 5,
    @BatchSize      INT = 5000
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Cutoff       DATETIME2(0) =
        DATEADD(YEAR, -@RetentionYears, SYSUTCDATETIME());
    DECLARE @Deleted      INT = 1;
    DECLARE @TotalDeleted INT = 0;

    PRINT 'Purging events with EventTime < ' +
        CAST(@Cutoff AS NVARCHAR(30));

    WHILE @Deleted > 0
    BEGIN
        DELETE TOP (@BatchSize)
          FROM [audit].[Events]
         WHERE [EventTime] < @Cutoff;

        SET @Deleted      = @@ROWCOUNT;
        SET @TotalDeleted = @TotalDeleted + @Deleted;

        IF @Deleted > 0
            WAITFOR DELAY '00:00:01';
    END

    DELETE FROM [audit].[UploadBatches]
     WHERE [UploadedAt] <
           DATEADD(YEAR, -@RetentionYears, SYSUTCDATETIME());

    PRINT 'Purge complete. Rows deleted: ' +
        CAST(@TotalDeleted AS NVARCHAR(20));

    SELECT @TotalDeleted AS TotalRowsDeleted,
           @Cutoff       AS CutoffDate;
END
GO

-- ============================================================
-- SECURITY: $(APP_ACCOUNT)
-- EXECUTE only on stored procedures — no direct table access
-- ============================================================

IF NOT EXISTS (
    SELECT * FROM sys.server_principals WHERE name = '$(APP_ACCOUNT)')
BEGIN
    CREATE LOGIN [$(APP_ACCOUNT)] FROM WINDOWS;
    PRINT 'Login $(APP_ACCOUNT) created.';
END
GO

IF NOT EXISTS (
    SELECT * FROM sys.database_principals WHERE name = '$(APP_ACCOUNT)')
BEGIN
    CREATE USER [$(APP_ACCOUNT)] FOR LOGIN [$(APP_ACCOUNT)];
    PRINT 'User $(APP_ACCOUNT) created in AuditLogDB.';
END
GO

GRANT EXECUTE ON [audit].[usp_InsertEventBatch] TO [$(APP_ACCOUNT)];
GRANT EXECUTE ON [audit].[usp_SearchEvents]     TO [$(APP_ACCOUNT)];

DENY SELECT ON [audit].[Events]         TO [$(APP_ACCOUNT)];
DENY INSERT ON [audit].[Events]         TO [$(APP_ACCOUNT)];
DENY DELETE ON [audit].[Events]         TO [$(APP_ACCOUNT)];
GO

PRINT '=== Database setup complete ===';
GO
