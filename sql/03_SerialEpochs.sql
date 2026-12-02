-- ============================================================
-- Audit Log Server - Serial Epochs (step 3 of 3)
--
-- PURPOSE
--   When a sending device is factory reset its Serial counter restarts
--   at 1. Duplicate checking on Serial alone would then discard every
--   new event as a "duplicate" of old history.
--
--   This script adds a "serial epoch". Each epoch is an independent
--   run of serial numbers. Duplicate checking only applies WITHIN the
--   current epoch, so after a reset the device can send 1, 2, 3...
--   again, while every record from earlier epochs is kept and remains
--   searchable in the viewer.
--
-- HOW TO APPLY
--   Requires the APP_ACCOUNT scripting variable (see 01_CreateDatabase.sql):
--     sqlcmd -S .\SQLEXPRESS -E -v APP_ACCOUNT="DOMAIN\svc-audit" -i 03_SerialEpochs.sql
--   In SSMS use Query > SQLCMD Mode and a :setvar APP_ACCOUNT line first.
--   Run once against the live database AFTER 01_CreateDatabase.sql. It is safe to re-run.
--   Existing records are assigned to Epoch 1.
--
--   NOTE: this script supersedes usp_InsertEventBatch and
--   usp_SearchEvents as defined in 01_CreateDatabase.sql. Do NOT
--   re-run 01_CreateDatabase.sql on a live database afterwards, or
--   those two procedures will revert to their pre-epoch versions.
--   For a fresh install run 01 first, then this script.
--
-- FAILBACK PROCEDURE (after the defunct primary is factory reset)
--   1. Factory reset and reconfigure the device.
--   2. Before it sends (or straight after its first send):
--        EXEC [audit].[usp_StartNewSerialEpoch]
--             @Reason = N'Failback - primary factory reset';
--   3. The device sends from Serial 1 into the new epoch.
--      Anything it sent before step 2 was rejected as a duplicate;
--      use the device's "submit all records" AFTER step 2 to recover
--      it. Only do that from the reset device (see caveats in
--      SETUP_GUIDE.txt, Step 13).
-- ============================================================

USE [AuditLogDB];
GO

-- ============================================================
-- 1. Epoch table
-- ============================================================

IF NOT EXISTS (
    SELECT * FROM sys.tables
    WHERE name = 'SerialEpochs' AND schema_id = SCHEMA_ID('audit'))
BEGIN
    CREATE TABLE [audit].[SerialEpochs]
    (
        [EpochID]   INT           IDENTITY(1,1) NOT NULL,
        [StartedAt] DATETIME2(0)  NOT NULL
            CONSTRAINT DF_SerialEpochs_StartedAt DEFAULT SYSUTCDATETIME(),
        [StartedBy] NVARCHAR(256) NULL
            CONSTRAINT DF_SerialEpochs_StartedBy DEFAULT SUSER_SNAME(),
        [Reason]    NVARCHAR(500) NULL,
        [IsCurrent] BIT           NOT NULL
            CONSTRAINT DF_SerialEpochs_IsCurrent DEFAULT 0,
        CONSTRAINT PK_SerialEpochs PRIMARY KEY CLUSTERED ([EpochID])
    );
    PRINT 'Table audit.SerialEpochs created.';
END
GO

-- Seed Epoch 1 to represent everything stored so far
IF NOT EXISTS (SELECT 1 FROM [audit].[SerialEpochs])
BEGIN
    INSERT INTO [audit].[SerialEpochs]
        ([StartedAt],[StartedBy],[Reason],[IsCurrent])
    SELECT
        ISNULL(MIN([ReceivedAt]), SYSUTCDATETIME()),
        N'initial',
        N'Original serial sequence',
        1
    FROM [audit].[Events];
    PRINT 'Epoch 1 created.';
END
GO

-- ============================================================
-- 2. Events.EpochID
-- Existing rows are placed in Epoch 1 by the column default.
-- (On a very large table this rewrites the data on Express and
--  may take a short while.)
-- ============================================================

IF COL_LENGTH('audit.Events', 'EpochID') IS NULL
BEGIN
    ALTER TABLE [audit].[Events]
        ADD [EpochID] INT NOT NULL
            CONSTRAINT DF_Events_EpochID DEFAULT 1;
    PRINT 'Column audit.Events.EpochID added.';
END
GO

IF NOT EXISTS (
    SELECT * FROM sys.foreign_keys WHERE name = 'FK_Events_SerialEpochs')
BEGIN
    ALTER TABLE [audit].[Events] WITH CHECK
        ADD CONSTRAINT FK_Events_SerialEpochs
        FOREIGN KEY ([EpochID]) REFERENCES [audit].[SerialEpochs]([EpochID]);
END
GO

-- Supports the per-epoch duplicate check and epoch filtering
IF NOT EXISTS (
    SELECT * FROM sys.indexes
    WHERE name = 'IX_Events_Epoch_Serial'
      AND object_id = OBJECT_ID('audit.Events'))
    CREATE NONCLUSTERED INDEX [IX_Events_Epoch_Serial]
        ON [audit].[Events] ([EpochID] ASC, [Serial] ASC);
GO

-- ============================================================
-- 3. Insert procedure — duplicate check now scoped to the
--    current epoch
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

    DECLARE @BatchID  UNIQUEIDENTIFIER = NEWID();
    DECLARE @RowCount INT              = 0;
    DECLARE @ErrMsg   NVARCHAR(MAX);
    DECLARE @EpochID  INT;

    INSERT INTO [audit].[UploadBatches]
        ([BatchID],[UploadedByUser],[SourceIP],[FileName],[Status])
    VALUES
        (@BatchID, @UploadedBy, @SourceIP, @FileName, 'Pending');

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Read the current epoch and hold the lock until this batch
        -- commits, so a reset cannot happen part-way through a batch.
        SELECT TOP (1) @EpochID = [EpochID]
        FROM [audit].[SerialEpochs] WITH (HOLDLOCK)
        WHERE [IsCurrent] = 1
        ORDER BY [EpochID] DESC;

        IF @EpochID IS NULL
            THROW 50001, N'No current serial epoch is defined in audit.SerialEpochs.', 1;

        INSERT INTO [audit].[Events]
            ([EpochID],[Serial],[EventTime],[Type],[Description],
             [Initiator],[Metadata],[SourceIP],[BatchID])
        SELECT
            @EpochID,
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
        WHERE TRY_CAST(j.[Time] AS DATETIME2(0)) IS NOT NULL
        -- Skip rows whose Serial already exists IN THE CURRENT EPOCH.
        -- The same serial in an earlier epoch is a different event.
        AND NOT EXISTS (
            SELECT 1
            FROM [audit].[Events] ex
            WHERE ex.[EpochID] = @EpochID
              AND ex.[Serial]  = TRY_CAST(j.[Serial] AS BIGINT)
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
-- 4. Reset procedure — run by an administrator after a factory
--    reset. Closes the current epoch and opens a new one.
--    Nothing is deleted or modified in audit.Events.
--    NOT granted to the application service account.
-- ============================================================

CREATE OR ALTER PROCEDURE [audit].[usp_StartNewSerialEpoch]
    @Reason NVARCHAR(500) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @OldEpoch     INT;
    DECLARE @NewEpoch     INT;
    DECLARE @OldRows      BIGINT;
    DECLARE @OldMaxSerial BIGINT;

    SELECT TOP (1) @OldEpoch = [EpochID]
    FROM [audit].[SerialEpochs]
    WHERE [IsCurrent] = 1
    ORDER BY [EpochID] DESC;

    SELECT @OldRows      = COUNT_BIG(*),
           @OldMaxSerial = MAX([Serial])
    FROM [audit].[Events]
    WHERE [EpochID] = @OldEpoch;

    -- Guard against running the reset twice by mistake and creating
    -- an empty epoch.
    IF ISNULL(@OldRows, 0) = 0
        THROW 50002, N'The current epoch contains no events, so there is nothing to separate. No change made.', 1;

    BEGIN TRANSACTION;

    -- Lock the epoch rows so uploads wait until the switch is complete
    SELECT TOP (1) @OldEpoch = [EpochID]
    FROM [audit].[SerialEpochs] WITH (UPDLOCK, HOLDLOCK)
    WHERE [IsCurrent] = 1
    ORDER BY [EpochID] DESC;

    UPDATE [audit].[SerialEpochs]
       SET [IsCurrent] = 0
     WHERE [IsCurrent] = 1;

    INSERT INTO [audit].[SerialEpochs] ([StartedBy],[Reason],[IsCurrent])
    VALUES (SUSER_SNAME(), @Reason, 1);

    SET @NewEpoch = SCOPE_IDENTITY();

    COMMIT TRANSACTION;

    SELECT @OldEpoch     AS PreviousEpochID,
           @OldRows      AS PreviousEpochEvents,
           @OldMaxSerial AS PreviousEpochMaxSerial,
           @NewEpoch     AS NewEpochID;
END
GO

-- ============================================================
-- 5. Epoch list (used by the viewer filter dropdown)
-- ============================================================

CREATE OR ALTER PROCEDURE [audit].[usp_ListEpochs]
AS
BEGIN
    SET NOCOUNT ON;

    SELECT [EpochID],[StartedAt],[StartedBy],[Reason],[IsCurrent]
    FROM [audit].[SerialEpochs]
    ORDER BY [EpochID] DESC;
END
GO

-- ============================================================
-- 6. Search procedure — adds @EpochID filter and EpochID column
-- ============================================================

CREATE OR ALTER PROCEDURE [audit].[usp_SearchEvents]
    @EventID      BIGINT        = NULL,
    @Serial       BIGINT        = NULL,
    @Type         NVARCHAR(100) = NULL,
    @Initiator    NVARCHAR(256) = NULL,
    @Description  NVARCHAR(500) = NULL,
    @Metadata     NVARCHAR(500) = NULL,
    @EpochID      INT           = NULL,   -- NULL = all epochs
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

    -- Validate SortField against a whitelist to prevent injection
    IF @SortField NOT IN
        ('Serial','EventTime','Type','Initiator','Description',
         'EventID','EpochID')
        SET @SortField = 'Serial';

    -- Exact EventID / Serial lookups ignore the date range
    DECLARE @EffectiveDateFrom DATETIME2(0) =
        CASE WHEN @EventID IS NOT NULL OR @Serial IS NOT NULL
             THEN NULL ELSE @DateTimeFrom END;

    DECLARE @EffectiveDateTo DATETIME2(0) =
        CASE WHEN @EventID IS NOT NULL OR @Serial IS NOT NULL
             THEN NULL ELSE @DateTimeTo END;

    SELECT
        e.[EventID],
        e.[EpochID],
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
    AND (@EpochID      IS NULL OR e.[EpochID]     =     @EpochID)
    AND (@Type         IS NULL OR e.[Type]        LIKE '%' + @Type        + '%')
    AND (@Initiator    IS NULL OR e.[Initiator]   LIKE '%' + @Initiator   + '%')
    AND (@Description  IS NULL OR e.[Description] LIKE '%' + @Description + '%')
    AND (@Metadata     IS NULL OR e.[Metadata]    LIKE '%' + @Metadata    + '%')
    AND (@EffectiveDateFrom IS NULL OR e.[EventTime] >= @EffectiveDateFrom)
    AND (@EffectiveDateTo   IS NULL OR e.[EventTime] <= @EffectiveDateTo)
    ORDER BY
        -- Serial numbers only make sense within an epoch, so when
        -- sorting by Serial the epoch is the leading sort key
        -- (newest epoch first when descending).
        CASE WHEN @SortField IN ('Serial','EpochID') AND @SortDesc = 1 THEN e.[EpochID] END DESC,
        CASE WHEN @SortField IN ('Serial','EpochID') AND @SortDesc = 0 THEN e.[EpochID] END ASC,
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
        e.[EventID] DESC
    OFFSET (@PageNumber - 1) * @PageSize ROWS
    FETCH NEXT @PageSize ROWS ONLY;
END
GO

-- ============================================================
-- 7. Permissions for the application service account
--    (usp_StartNewSerialEpoch is deliberately NOT granted)
-- ============================================================

IF DATABASE_PRINCIPAL_ID(N'$(APP_ACCOUNT)') IS NOT NULL
BEGIN
    GRANT EXECUTE ON [audit].[usp_InsertEventBatch] TO [$(APP_ACCOUNT)];
    GRANT EXECUTE ON [audit].[usp_SearchEvents]     TO [$(APP_ACCOUNT)];
    GRANT EXECUTE ON [audit].[usp_ListEpochs]       TO [$(APP_ACCOUNT)];
    DENY SELECT, INSERT, UPDATE, DELETE
        ON [audit].[SerialEpochs] TO [$(APP_ACCOUNT)];
END
GO

PRINT '=== Serial epoch setup complete ===';
GO

-- ------------------------------------------------------------
-- Useful checks (run manually)
--
--   -- List epochs
--   EXEC [audit].[usp_ListEpochs];
--
--   -- Events per epoch
--   SELECT EpochID, COUNT_BIG(*) AS Events,
--          MIN(Serial) AS MinSerial, MAX(Serial) AS MaxSerial,
--          MIN(EventTime) AS FirstEvent, MAX(EventTime) AS LastEvent
--   FROM [audit].[Events] GROUP BY EpochID ORDER BY EpochID;
-- ------------------------------------------------------------
