-- =============================================================================
-- Sharding POC #3 - Branch 2 (App-Level Tx) Idempotent SQL Patch (V122)
-- =============================================================================
-- Apply Part 1 to the Control DB.
-- Apply Part 2 to every Shard DB (V122 Hyperscale DBs).
-- For single-DB testing, you can apply both Part 1 and Part 2 to the same DB
-- (each part writes a distinct marker in dbo.Parameters).
-- Safe to re-run (idempotent).
--
-- IMPORTANT: Shipped schema files under Features/Schema/Sql/** are NOT altered.
-- The app verifies the dbo.Parameters patch markers once per DB (cached) before
-- enabling AppLevelTx writes or search rewrites.
-- =============================================================================


-- =============================================================================
-- PART 1: CONTROL DB DDL (Global Transaction Registry + Visibility Watermark)
-- =============================================================================

IF OBJECT_ID(N'dbo.Parameters', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Parameters
    (
        Id     varchar(100)   NOT NULL,
        Date   datetime       NULL,
        Number float          NULL,
        Bigint bigint         NULL,
        Char   varchar(4000)  NULL,
        Binary varbinary(max) NULL,

        CONSTRAINT PKC_Parameters_Id PRIMARY KEY CLUSTERED (Id) WITH (IGNORE_DUP_KEY = ON)
    );
END
GO

-- Same 0..79999 cyclic uniquifier range as dbo.ResourceSurrogateIdUniquifierSequence
-- so Control DB global transaction IDs match MergeResourcesBeginTransaction's
-- datediff_big(millisecond, '0001-01-01', sysUTCdatetime()) * 80000 + uniquifier format.
IF NOT EXISTS (SELECT 1 FROM sys.sequences WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactionUniquifierSequence'))
BEGIN
    CREATE SEQUENCE dbo.GlobalTransactionUniquifierSequence
        AS int
        START WITH 0
        INCREMENT BY 1
        MINVALUE 0
        MAXVALUE 79999
        CYCLE
        CACHE 1000000;
END
GO

-- Drop obsolete v1 singleton state table if upgrading from an earlier POC patch
-- (boundary is computed directly from dbo.GlobalTransactions via filtered index seek).
IF OBJECT_ID(N'dbo.GlobalTransactionState', N'U') IS NOT NULL
BEGIN
    DROP TABLE dbo.GlobalTransactionState;
END
GO

IF OBJECT_ID(N'dbo.GlobalTransactions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.GlobalTransactions
    (
        TransactionId    bigint          NOT NULL,
        ResourceCount    int             NOT NULL CONSTRAINT DF_GlobalTransactions_ResourceCount DEFAULT (1),
        State            tinyint         NOT NULL, -- 0 = InProgress, 1 = Committed (unfinalized), 2 = Aborted (unfinalized), 3 = Finalized
        ShardCount       int             NOT NULL CONSTRAINT DF_GlobalTransactions_ShardCount DEFAULT (1),
        ShardIds         varchar(1000)   NULL,     -- Comma-separated zero-based shard IDs touched by this transaction
        CreatedUtc       datetime2(7)    NOT NULL CONSTRAINT DF_GlobalTransactions_CreatedUtc DEFAULT (sysutcdatetime()),
        LeaseExpiresUtc  datetime2(7)    NOT NULL,
        CompletedUtc     datetime2(7)    NULL,
        FinalizedUtc     datetime2(7)    NULL,
        FailureReason    nvarchar(1000)  NULL,

        CONSTRAINT PK_GlobalTransactions PRIMARY KEY CLUSTERED (TransactionId)
    );
END
ELSE
BEGIN
    IF COL_LENGTH(N'dbo.GlobalTransactions', N'ResourceCount') IS NULL
        ALTER TABLE dbo.GlobalTransactions ADD ResourceCount int NOT NULL CONSTRAINT DF_GlobalTransactions_ResourceCount DEFAULT (1);
    IF COL_LENGTH(N'dbo.GlobalTransactions', N'ShardIds') IS NULL
        ALTER TABLE dbo.GlobalTransactions ADD ShardIds varchar(1000) NULL;
    IF COL_LENGTH(N'dbo.GlobalTransactions', N'FinalizedUtc') IS NULL
        ALTER TABLE dbo.GlobalTransactions ADD FinalizedUtc datetime2(7) NULL;
END
GO

-- Drop obsolete v1 indexes if present.
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactions') AND name = N'IX_GlobalTransactions_InProgress')
    DROP INDEX IX_GlobalTransactions_InProgress ON dbo.GlobalTransactions;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactions') AND name = N'IX_GlobalTransactions_Aborted')
    DROP INDEX IX_GlobalTransactions_Aborted ON dbo.GlobalTransactions;
GO

-- Single-row seek for MIN(TransactionId) among visibility-blocking transactions (InProgress or Aborted-not-yet-finalized).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactions') AND name = N'IX_GlobalTransactions_Blocking')
BEGIN
    CREATE NONCLUSTERED INDEX IX_GlobalTransactions_Blocking
        ON dbo.GlobalTransactions (TransactionId)
        WHERE State IN (0, 2);
END
GO

-- Fast lease-expiry scan for stale InProgress transactions.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactions') AND name = N'IX_GlobalTransactions_LeaseExpires')
BEGIN
    CREATE NONCLUSTERED INDEX IX_GlobalTransactions_LeaseExpires
        ON dbo.GlobalTransactions (LeaseExpiresUtc, TransactionId)
        WHERE State = 0;
END
GO

-- Fast crash-recovery sweeper lookup for Committed/Aborted transactions awaiting shard finalization.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactions') AND name = N'IX_GlobalTransactions_Unfinalized')
BEGIN
    CREATE NONCLUSTERED INDEX IX_GlobalTransactions_Unfinalized
        ON dbo.GlobalTransactions (State, TransactionId)
        INCLUDE (ShardIds)
        WHERE State IN (1, 2);
END
GO

-- Fast retention cleanup of Finalized rows.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GlobalTransactions') AND name = N'IX_GlobalTransactions_FinalizedRetention')
BEGIN
    CREATE NONCLUSTERED INDEX IX_GlobalTransactions_FinalizedRetention
        ON dbo.GlobalTransactions (FinalizedUtc, TransactionId)
        WHERE State = 3;
END
GO

-- Atomically allocates a global TransactionId using the same timestamp*80000+uniquifier
-- scheme as MergeResourcesBeginTransaction and inserts the InProgress row under a
-- Shared applock so GetGlobalTransactionVisibility (Exclusive applock) can never
-- observe a gap between ID allocation and row visibility.
CREATE OR ALTER PROCEDURE dbo.BeginGlobalTransaction
    @Count                   int           = 1,
    @ShardCount              int           = 1,
    @ShardIds                varchar(1000) = NULL,
    @LeaseSeconds            int           = 300,
    @TransactionId           bigint        OUTPUT,
    @SequenceRangeFirstValue int           = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    IF @Count < 1 OR @Count > 79999
        THROW 50400, 'Count must be between 1 and 79999.', 1;

    IF @ShardCount < 1
        THROW 50400, 'ShardCount must be >= 1.', 1;

    IF @LeaseSeconds < 1
        THROW 50400, 'LeaseSeconds must be >= 1.', 1;

    DECLARE @LockResult int;
    DECLARE @FirstValueVar sql_variant;
    DECLARE @LastValueVar sql_variant;
    DECLARE @Now datetime2(7);

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC @LockResult = sp_getapplock
            @Resource = N'GlobalTxBoundary',
            @LockMode = 'Shared',
            @LockOwner = 'Transaction',
            @LockTimeout = 30000;

        IF @LockResult < 0
            THROW 50409, 'Failed to acquire GlobalTxBoundary shared lock.', 1;

        SET @FirstValueVar = NULL;
        WHILE @FirstValueVar IS NULL
        BEGIN
            EXECUTE sys.sp_sequence_get_range
                @sequence_name = N'dbo.GlobalTransactionUniquifierSequence',
                @range_size = @Count,
                @range_first_value = @FirstValueVar OUTPUT,
                @range_last_value = @LastValueVar OUTPUT;

            SET @SequenceRangeFirstValue = CONVERT(int, @FirstValueVar);
            IF @SequenceRangeFirstValue > CONVERT(int, @LastValueVar)
                SET @FirstValueVar = NULL;
        END

        SET @Now = sysutcdatetime();
        SET @TransactionId = DATEDIFF_BIG(millisecond, '0001-01-01', @Now) * 80000 + @SequenceRangeFirstValue;

        INSERT INTO dbo.GlobalTransactions (TransactionId, ResourceCount, State, ShardCount, ShardIds, CreatedUtc, LeaseExpiresUtc)
        VALUES (@TransactionId, @Count, 0, @ShardCount, @ShardIds, @Now, DATEADD(second, @LeaseSeconds, @Now));

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

-- Renews the lease on an active InProgress transaction (heartbeat for long shard writes).
-- Throws 50409 if the transaction is no longer InProgress (e.g., already expired/aborted).
CREATE OR ALTER PROCEDURE dbo.RenewGlobalTransactionLease
    @TransactionId bigint,
    @LeaseSeconds  int = 300
AS
BEGIN
    SET NOCOUNT ON;

    IF @LeaseSeconds < 1
        THROW 50400, 'LeaseSeconds must be >= 1.', 1;

    UPDATE dbo.GlobalTransactions
    SET LeaseExpiresUtc = DATEADD(second, @LeaseSeconds, sysutcdatetime())
    WHERE TransactionId = @TransactionId
      AND State = 0;

    IF @@ROWCOUNT = 0
        THROW 50409, 'Global transaction lease could not be renewed because the transaction is no longer InProgress.', 1;
END
GO

-- Marks a global transaction Committed (1) or Aborted (2).
-- Fails with 50409 if attempting to commit an already-aborted/expired transaction
-- or abort an already-committed transaction.
-- Sets @CanFinalizeNow = 1 when shard finalization can proceed immediately:
--   * For Aborted (2): always 1 (compensate shards right away to unblock boundary).
--   * For Committed (1): 1 only when no older InProgress/Aborted tx keeps boundary < @TransactionId.
CREATE OR ALTER PROCEDURE dbo.CompleteGlobalTransaction
    @TransactionId  bigint,
    @State          tinyint,        -- 1 = Committed, 2 = Aborted
    @FailureReason  nvarchar(1000) = NULL,
    @CanFinalizeNow bit            = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    IF @State NOT IN (1, 2)
        THROW 50400, 'Invalid State. Expected 1 (Committed) or 2 (Aborted).', 1;

    DECLARE @Now datetime2(7) = sysutcdatetime();
    DECLARE @CurrentState tinyint;

    SET @CanFinalizeNow = 0;

    UPDATE dbo.GlobalTransactions
    SET State = @State,
        CompletedUtc = @Now,
        FailureReason = CASE WHEN @State = 2 THEN ISNULL(@FailureReason, FailureReason) ELSE NULL END
    WHERE TransactionId = @TransactionId
      AND State = 0;

    IF @@ROWCOUNT = 0
    BEGIN
        SELECT @CurrentState = State
        FROM dbo.GlobalTransactions
        WHERE TransactionId = @TransactionId;

        IF @CurrentState IS NULL
            THROW 50404, 'Global transaction not found.', 1;

        IF @State = 1 AND @CurrentState = 2
            THROW 50409, 'Global transaction was already aborted (e.g., lease expired) and cannot be committed.', 1;

        IF @State = 2 AND @CurrentState IN (1, 3)
            THROW 50409, 'Global transaction was already committed and cannot be aborted.', 1;

        -- Idempotent repeat of the same terminal transition:
        IF @CurrentState = 3
        BEGIN
            SET @CanFinalizeNow = 0;
            RETURN;
        END
    END

    IF @State = 2
    BEGIN
        SET @CanFinalizeNow = 1;
    END
    ELSE
    BEGIN
        -- Committed: only flip prior IsHistory = 0 rows immediately if no older blocking tx exists;
        -- otherwise leave old rows intact so readers at the older boundary still see them until the sweeper runs.
        SET @CanFinalizeNow = CASE
            WHEN EXISTS (
                SELECT 1
                FROM dbo.GlobalTransactions
                WHERE State IN (0, 2)
                  AND TransactionId < @TransactionId
            )
            THEN 0
            ELSE 1
        END;
    END
END
GO

-- Marks a Committed (1) or Aborted (2) transaction as Finalized (3) once all touched shards
-- have completed cleanup/compensation. Finalized transactions no longer block visibility
-- and become eligible for retention purging.
CREATE OR ALTER PROCEDURE dbo.MarkGlobalTransactionFinalized
    @TransactionId bigint
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.GlobalTransactions
    SET State = 3,
        FinalizedUtc = sysutcdatetime()
    WHERE TransactionId = @TransactionId
      AND State IN (1, 2);
END
GO

-- Returns a single scalar visibility boundary:
--   BoundaryTransactionId = MIN(TransactionId WHERE State IN (0, 2)) - 1
--   or 9223372036854775807 (long.MaxValue) when no InProgress or unfinalized Aborted tx exists.
-- Acquires an Exclusive applock on 'GlobalTxBoundary' so no BeginGlobalTransaction call
-- can be mid-allocation between sequence reservation and row insert.
CREATE OR ALTER PROCEDURE dbo.GetGlobalTransactionVisibility
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Now datetime2(7) = sysutcdatetime();
    DECLARE @LockResult int;
    DECLARE @MinBlocking bigint;
    DECLARE @BoundaryTransactionId bigint;

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC @LockResult = sp_getapplock
            @Resource = N'GlobalTxBoundary',
            @LockMode = 'Exclusive',
            @LockOwner = 'Transaction',
            @LockTimeout = 30000;

        IF @LockResult < 0
            THROW 50409, 'Failed to acquire GlobalTxBoundary exclusive lock.', 1;

        -- Expire any InProgress transactions whose lease has elapsed.
        -- They transition to State = 2 (Aborted, unfinalized) and continue blocking
        -- the boundary until the sweeper compensates their shard writes and marks them Finalized (3).
        UPDATE dbo.GlobalTransactions
        SET State = 2,
            CompletedUtc = @Now,
            FailureReason = ISNULL(FailureReason, N'Lease expired')
        WHERE State = 0
          AND LeaseExpiresUtc < @Now;

        SELECT @MinBlocking = MIN(TransactionId)
        FROM dbo.GlobalTransactions
        WHERE State IN (0, 2);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH

    SET @BoundaryTransactionId = ISNULL(@MinBlocking - 1, CAST(9223372036854775807 AS bigint));

    SELECT @BoundaryTransactionId AS BoundaryTransactionId;
END
GO

-- Returns transactions ready for shard finalization (crash recovery / deferred cleanup):
--   * All Aborted (State = 2) transactions (highest priority — unblocks visibility boundary).
--   * Committed (State = 1) transactions whose TransactionId <= current boundary.
CREATE OR ALTER PROCEDURE dbo.GetUnfinalizedGlobalTransactions
    @MaxCount int = 100
AS
BEGIN
    SET NOCOUNT ON;

    IF @MaxCount < 1
        THROW 50400, 'MaxCount must be >= 1.', 1;

    DECLARE @Now datetime2(7) = sysutcdatetime();
    DECLARE @LockResult int;
    DECLARE @MinBlocking bigint;
    DECLARE @Boundary bigint;

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC @LockResult = sp_getapplock
            @Resource = N'GlobalTxBoundary',
            @LockMode = 'Exclusive',
            @LockOwner = 'Transaction',
            @LockTimeout = 30000;

        IF @LockResult < 0
            THROW 50409, 'Failed to acquire GlobalTxBoundary exclusive lock.', 1;

        UPDATE dbo.GlobalTransactions
        SET State = 2,
            CompletedUtc = @Now,
            FailureReason = ISNULL(FailureReason, N'Lease expired')
        WHERE State = 0
          AND LeaseExpiresUtc < @Now;

        SELECT @MinBlocking = MIN(TransactionId)
        FROM dbo.GlobalTransactions
        WHERE State IN (0, 2);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH

    SET @Boundary = ISNULL(@MinBlocking - 1, CAST(9223372036854775807 AS bigint));

    SELECT TOP (@MaxCount)
        TransactionId,
        State,
        ShardIds
    FROM dbo.GlobalTransactions
    WHERE State = 2
       OR (State = 1 AND TransactionId <= @Boundary)
    ORDER BY
        CASE WHEN State = 2 THEN 0 ELSE 1 END,
        TransactionId ASC;
END
GO

-- Retention cleanup for Finalized (State = 3) rows to prevent unbounded table growth.
CREATE OR ALTER PROCEDURE dbo.PurgeFinalizedGlobalTransactions
    @RetentionMinutes int = 60,
    @BatchSize        int = 10000,
    @DeletedCount     int = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    IF @RetentionMinutes < 0
        THROW 50400, 'RetentionMinutes must be >= 0.', 1;

    IF @BatchSize < 1
        THROW 50400, 'BatchSize must be >= 1.', 1;

    DECLARE @Cutoff datetime2(7) = DATEADD(minute, -@RetentionMinutes, sysutcdatetime());

    DELETE TOP (@BatchSize)
    FROM dbo.GlobalTransactions
    WHERE State = 3
      AND FinalizedUtc < @Cutoff;

    SET @DeletedCount = @@ROWCOUNT;
END
GO

-- Record Control DB patch marker (verified once per DB by AppLevelTxPatchVerifier).
IF EXISTS (SELECT 1 FROM dbo.Parameters WHERE Id = 'Sharding.AppLevelTxPatch.Control')
    UPDATE dbo.Parameters
    SET Number = 2,
        Char = 'Branch2-AppLevelTx-Control-v2',
        Date = getUTCdate()
    WHERE Id = 'Sharding.AppLevelTxPatch.Control';
ELSE
    INSERT INTO dbo.Parameters (Id, Number, Char, Date)
    VALUES ('Sharding.AppLevelTxPatch.Control', 2, 'Branch2-AppLevelTx-Control-v2', getUTCdate());
GO


-- =============================================================================
-- PART 2: SHARD DB DDL (Apply to every V122 Shard DB)
-- =============================================================================

-- 2.1 Relax IX_Resource_ResourceTypeId_ResourceId from UNIQUE to NON-UNIQUE
--     and include TransactionId so visibility filters & key-only dedup stay covered.
IF EXISTS (
    SELECT 1
    FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.Resource')
      AND i.name = N'IX_Resource_ResourceTypeId_ResourceId'
      AND (
          i.is_unique = 1
          OR NOT EXISTS (
              SELECT 1
              FROM sys.index_columns ic
              JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id
                AND ic.index_id = i.index_id
                AND ic.is_included_column = 1
                AND c.name = N'TransactionId'
          )
      )
)
BEGIN
    DROP INDEX IX_Resource_ResourceTypeId_ResourceId ON dbo.Resource;

    IF EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N'PartitionScheme_ResourceTypeId')
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Resource_ResourceTypeId_ResourceId ON dbo.Resource
        (
            ResourceTypeId,
            ResourceId
        )
        INCLUDE
        (
            Version,
            IsDeleted,
            TransactionId
        )
        WHERE IsHistory = 0
        ON PartitionScheme_ResourceTypeId(ResourceTypeId);
    END
    ELSE
    BEGIN
        CREATE NONCLUSTERED INDEX IX_Resource_ResourceTypeId_ResourceId ON dbo.Resource
        (
            ResourceTypeId,
            ResourceId
        )
        INCLUDE
        (
            Version,
            IsDeleted,
            TransactionId
        )
        WHERE IsHistory = 0;
    END
END
GO

-- 2.2 Shard-side tracking table for deferred commit cleanup and abort compensation.
IF OBJECT_ID(N'dbo.GlobalTransactionWrites', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.GlobalTransactionWrites
    (
        TransactionId                  bigint       NOT NULL,
        ResourceTypeId                 smallint     NOT NULL,
        ResourceId                     varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL,
        ResourceSurrogateId            bigint       NOT NULL,
        Version                        int          NOT NULL,
        IsHistory                      bit          NOT NULL,
        IsDeleted                      bit          NOT NULL,
        KeepHistory                    bit          NOT NULL,
        HasVersionToCompare            bit          NOT NULL,
        IsResourceChangeCaptureEnabled bit          NOT NULL,

        CONSTRAINT PK_GlobalTransactionWrites PRIMARY KEY CLUSTERED (TransactionId, ResourceTypeId, ResourceSurrogateId)
    );
END
GO

-- 2.3 Register a Control-DB-allocated global TransactionId in the shard's dbo.Transactions
--     table so TransactionWatchdog, MergeResourcesCommitTransaction, HistoryTransactionId,
--     and GetResourcesByTransactionId continue to work natively.
CREATE OR ALTER PROCEDURE dbo.MergeResourcesBeginExternalTransaction
    @TransactionId bigint,
    @Count         int,
    @HeartbeatDate datetime = NULL
AS
BEGIN
    SET NOCOUNT ON;

    IF @Count < 1
        THROW 50400, 'Count must be >= 1.', 1;

    IF NOT EXISTS (SELECT 1 FROM dbo.Transactions WHERE SurrogateIdRangeFirstValue = @TransactionId)
    BEGIN
        INSERT INTO dbo.Transactions
               ( SurrogateIdRangeFirstValue,    SurrogateIdRangeLastValue,                        HeartbeatDate )
        VALUES ( @TransactionId,                @TransactionId + @Count - 1, ISNULL(@HeartbeatDate, getUTCdate()) );
    END
END
GO

-- 2.4 Patch dbo.MergeResources:
--     * Tolerates multiple IsHistory = 0 rows via OUTER APPLY TOP 1 ORDER BY ResourceSurrogateId DESC.
--     * When @IsAppLevelTx = 0 (default): behaves identically to V122 MergeResources.
--     * When @IsAppLevelTx = 1 (AppLevelTx mode):
--         - Leaves prior IsHistory = 0 rows and their search params intact during the write
--           (coexisting until dbo.FinalizeGlobalTransaction runs on commit).
--         - Records written keys in dbo.GlobalTransactionWrites so FinalizeGlobalTransaction
--           can either flip prior rows on commit or delete the new rows on abort.
--         - Defers ResourceChangeData capture until commit finalization so aborted writes
--           never leak change-feed entries.
CREATE OR ALTER PROCEDURE dbo.MergeResources
    @AffectedRows int = 0 OUT
   ,@RaiseExceptionOnConflict bit = 1
   ,@IsResourceChangeCaptureEnabled bit = 0
   ,@TransactionId bigint = NULL
   ,@SingleTransaction bit = 1
   ,@IsAppLevelTx bit = 0
   ,@Resources dbo.ResourceList READONLY
   ,@ResourceWriteClaims dbo.ResourceWriteClaimList READONLY
   ,@ReferenceSearchParams dbo.ReferenceSearchParamList READONLY
   ,@TokenSearchParams dbo.TokenSearchParamList READONLY
   ,@TokenTexts dbo.TokenTextList READONLY
   ,@StringSearchParams dbo.StringSearchParamList READONLY
   ,@UriSearchParams dbo.UriSearchParamList READONLY
   ,@NumberSearchParams dbo.NumberSearchParamList READONLY
   ,@QuantitySearchParams dbo.QuantitySearchParamList READONLY
   ,@DateTimeSearchParms dbo.DateTimeSearchParamList READONLY
   ,@VectorSearchParams dbo.VectorSearchParamList READONLY
   ,@ReferenceTokenCompositeSearchParams dbo.ReferenceTokenCompositeSearchParamList READONLY
   ,@TokenTokenCompositeSearchParams dbo.TokenTokenCompositeSearchParamList READONLY
   ,@TokenDateTimeCompositeSearchParams dbo.TokenDateTimeCompositeSearchParamList READONLY
   ,@TokenQuantityCompositeSearchParams dbo.TokenQuantityCompositeSearchParamList READONLY
   ,@TokenStringCompositeSearchParams dbo.TokenStringCompositeSearchParamList READONLY
   ,@TokenNumberNumberCompositeSearchParams dbo.TokenNumberNumberCompositeSearchParamList READONLY
AS
set nocount on
DECLARE @st datetime = getUTCdate()
       ,@SP varchar(100) = object_name(@@procid)
       ,@DummyTop bigint = 9223372036854775807
       ,@InitialTranCount int = @@trancount
       ,@IsRetry bit = 0

DECLARE @Mode varchar(200) = isnull((SELECT 'RT=['+convert(varchar,min(ResourceTypeId))+','+convert(varchar,max(ResourceTypeId))+'] Sur=['+convert(varchar,min(ResourceSurrogateId))+','+convert(varchar,max(ResourceSurrogateId))+'] V='+convert(varchar,max(Version))+' Rows='+convert(varchar,count(*)) FROM @Resources),'Input=Empty')
SET @Mode += ' E='+convert(varchar,@RaiseExceptionOnConflict)+' CC='+convert(varchar,@IsResourceChangeCaptureEnabled)+' IT='+convert(varchar,@InitialTranCount)+' T='+isnull(convert(varchar,@TransactionId),'NULL')+' ST='+convert(varchar,@SingleTransaction)+' AT='+convert(varchar,@IsAppLevelTx)

SET @AffectedRows = 0

BEGIN TRY
  IF @IsAppLevelTx = 1 AND @TransactionId IS NULL
    THROW 50400, '@TransactionId is required when @IsAppLevelTx = 1.', 1;

  DECLARE @Existing AS TABLE (ResourceTypeId smallint NOT NULL, SurrogateId bigint NOT NULL PRIMARY KEY (ResourceTypeId, SurrogateId))

  DECLARE @ResourceInfos AS TABLE
    (
       ResourceTypeId       smallint       NOT NULL
      ,SurrogateId          bigint         NOT NULL
      ,Version              int            NOT NULL
      ,KeepHistory          bit            NOT NULL
      ,PreviousVersion      int            NULL
      ,PreviousSurrogateId  bigint         NULL

      PRIMARY KEY (ResourceTypeId, SurrogateId)
    )

  DECLARE @PreviousSurrogateIds AS TABLE (TypeId smallint NOT NULL, SurrogateId bigint NOT NULL PRIMARY KEY (TypeId, SurrogateId), KeepHistory bit)

  -- perform retry check in transaction to hold locks
  IF @InitialTranCount = 0
  BEGIN
    IF EXISTS (SELECT *
                 FROM @Resources A JOIN dbo.Resource B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
              )
    BEGIN
      BEGIN TRANSACTION

      INSERT INTO @Existing
              (  ResourceTypeId,           SurrogateId )
        SELECT B.ResourceTypeId, B.ResourceSurrogateId
          FROM (SELECT TOP (@DummyTop) * FROM @Resources) A
               JOIN dbo.Resource B WITH (ROWLOCK, HOLDLOCK) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
          WHERE B.IsHistory = 0
            AND B.ResourceId = A.ResourceId
            AND B.Version = A.Version
          OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))

      IF @@rowcount = (SELECT count(*) FROM @Resources) SET @IsRetry = 1

      IF @IsRetry = 0 COMMIT TRANSACTION
    END
  END

  SET @Mode += ' R='+convert(varchar,@IsRetry)

  IF @SingleTransaction = 1 AND @@trancount = 0 BEGIN TRANSACTION

  IF @IsRetry = 0
  BEGIN
    INSERT INTO @ResourceInfos
            (  ResourceTypeId,           SurrogateId,   Version,   KeepHistory, PreviousVersion,   PreviousSurrogateId )
      SELECT A.ResourceTypeId, A.ResourceSurrogateId, A.Version, A.KeepHistory,       B.Version, B.ResourceSurrogateId
        FROM (SELECT TOP (@DummyTop) * FROM @Resources WHERE HasVersionToCompare = 1) A
             OUTER APPLY
             (
               SELECT TOP 1 R.Version, R.ResourceSurrogateId
                 FROM dbo.Resource R
                 WHERE R.ResourceTypeId = A.ResourceTypeId
                   AND R.ResourceId = A.ResourceId
                   AND R.IsHistory = 0
                 ORDER BY R.ResourceSurrogateId DESC
             ) B
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))

    IF @RaiseExceptionOnConflict = 1 AND EXISTS (SELECT * FROM @ResourceInfos WHERE (PreviousVersion IS NOT NULL AND Version <= PreviousVersion) OR (PreviousSurrogateId IS NOT NULL AND SurrogateId <= PreviousSurrogateId))
      THROW 50409, 'Resource has been recently updated or added, please compare the resource content in code for any duplicate updates', 1

    IF @IsAppLevelTx = 0
    BEGIN
      INSERT INTO @PreviousSurrogateIds (TypeId, SurrogateId, KeepHistory)
        SELECT B.ResourceTypeId, B.ResourceSurrogateId, convert(bit, max(convert(tinyint, A.KeepHistory)))
          FROM @Resources A
               JOIN dbo.Resource B
                 ON B.ResourceTypeId = A.ResourceTypeId
                AND B.ResourceId = A.ResourceId
                AND B.IsHistory = 0
          WHERE A.HasVersionToCompare = 1
          GROUP BY B.ResourceTypeId, B.ResourceSurrogateId

      IF @@rowcount > 0
      BEGIN
        UPDATE dbo.Resource
          SET IsHistory = 1
          WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId AND KeepHistory = 1)
        SET @AffectedRows += @@rowcount

        IF @IsResourceChangeCaptureEnabled = 1 AND NOT EXISTS (SELECT * FROM dbo.Parameters WHERE Id = 'InvisibleHistory.IsEnabled' AND Number = 0)
          UPDATE dbo.Resource
            SET IsHistory = 1
               ,RawResource = 0xF
               ,SearchParamHash = NULL
               ,HistoryTransactionId = @TransactionId
            WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId AND KeepHistory = 0)
        ELSE
          DELETE FROM dbo.Resource WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId AND KeepHistory = 0)
        SET @AffectedRows += @@rowcount

        DELETE FROM dbo.ResourceWriteClaim WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.ReferenceSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenText WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.StringSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.UriSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.NumberSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.QuantitySearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.DateTimeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.VectorSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.ReferenceTokenCompositeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenTokenCompositeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenDateTimeCompositeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenQuantityCompositeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenStringCompositeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
        DELETE FROM dbo.TokenNumberNumberCompositeSearchParam WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId)
        SET @AffectedRows += @@rowcount
      END
    END

    INSERT INTO dbo.Resource
           ( ResourceTypeId, ResourceId, Version, IsHistory, ResourceSurrogateId, IsDeleted, RequestMethod, RawResource, IsRawResourceMetaSet, SearchParamHash, TransactionId )
      SELECT ResourceTypeId, ResourceId, Version, IsHistory, ResourceSurrogateId, IsDeleted, RequestMethod, RawResource, IsRawResourceMetaSet, SearchParamHash, @TransactionId
        FROM @Resources
    SET @AffectedRows += @@rowcount

    IF @IsAppLevelTx = 1
    BEGIN
      INSERT INTO dbo.GlobalTransactionWrites
             ( TransactionId,  ResourceTypeId, ResourceId, ResourceSurrogateId, Version, IsHistory, IsDeleted, KeepHistory, HasVersionToCompare, IsResourceChangeCaptureEnabled )
        SELECT @TransactionId, ResourceTypeId, ResourceId, ResourceSurrogateId, Version, IsHistory, IsDeleted, KeepHistory, HasVersionToCompare, @IsResourceChangeCaptureEnabled
          FROM @Resources;
    END

    INSERT INTO dbo.ResourceWriteClaim
           ( ResourceSurrogateId, ClaimTypeId, ClaimValue )
      SELECT ResourceSurrogateId, ClaimTypeId, ClaimValue
        FROM @ResourceWriteClaims
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.ReferenceSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri, ReferenceResourceTypeId, ReferenceResourceId, ReferenceResourceVersion )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri, ReferenceResourceTypeId, ReferenceResourceId, ReferenceResourceVersion
        FROM @ReferenceSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, Code, CodeOverflow )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, Code, CodeOverflow
        FROM @TokenSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenText
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, Text )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, Text
        FROM @TokenTexts
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.StringSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, Text, TextOverflow, IsMin, IsMax )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, Text, TextOverflow, IsMin, IsMax
        FROM @StringSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.UriSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, Uri )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, Uri
        FROM @UriSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.NumberSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SingleValue, LowValue, HighValue )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SingleValue, LowValue, HighValue
        FROM @NumberSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.QuantitySearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, QuantityCodeId, SingleValue, LowValue, HighValue )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, QuantityCodeId, SingleValue, LowValue, HighValue
        FROM @QuantitySearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.DateTimeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, StartDateTime, EndDateTime, IsLongerThanADay, IsMin, IsMax )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, StartDateTime, EndDateTime, IsLongerThanADay, IsMin, IsMax
        FROM @DateTimeSearchParms
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.VectorSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, ChunkOrdinal, EmbeddingModelId, SourceTextHash, SourceTextCompressed, Embedding )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, ChunkOrdinal, EmbeddingModelId, SourceTextHash, SourceTextCompressed, CAST(Embedding AS vector(1536))
        FROM @VectorSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.ReferenceTokenCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri1, ReferenceResourceTypeId1, ReferenceResourceId1, ReferenceResourceVersion1, SystemId2, Code2, CodeOverflow2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri1, ReferenceResourceTypeId1, ReferenceResourceId1, ReferenceResourceVersion1, SystemId2, Code2, CodeOverflow2
        FROM @ReferenceTokenCompositeSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenTokenCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SystemId2, Code2, CodeOverflow2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SystemId2, Code2, CodeOverflow2
        FROM @TokenTokenCompositeSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenDateTimeCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, StartDateTime2, EndDateTime2, IsLongerThanADay2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, StartDateTime2, EndDateTime2, IsLongerThanADay2
        FROM @TokenDateTimeCompositeSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenQuantityCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, SystemId2, QuantityCodeId2, LowValue2, HighValue2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, SystemId2, QuantityCodeId2, LowValue2, HighValue2
        FROM @TokenQuantityCompositeSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenStringCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, Text2, TextOverflow2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, Text2, TextOverflow2
        FROM @TokenStringCompositeSearchParams
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenNumberNumberCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, LowValue2, HighValue2, SingleValue3, LowValue3, HighValue3, HasRange )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, LowValue2, HighValue2, SingleValue3, LowValue3, HighValue3, HasRange
        FROM @TokenNumberNumberCompositeSearchParams
    SET @AffectedRows += @@rowcount
  END
  ELSE
  BEGIN
    INSERT INTO dbo.ResourceWriteClaim
           ( ResourceSurrogateId, ClaimTypeId, ClaimValue )
      SELECT ResourceSurrogateId, ClaimTypeId, ClaimValue
        FROM (SELECT TOP (@DummyTop) * FROM @ResourceWriteClaims) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.ResourceWriteClaim C WHERE C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.ReferenceSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri, ReferenceResourceTypeId, ReferenceResourceId, ReferenceResourceVersion )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri, ReferenceResourceTypeId, ReferenceResourceId, ReferenceResourceVersion
        FROM (SELECT TOP (@DummyTop) * FROM @ReferenceSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.ReferenceSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, Code, CodeOverflow )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, Code, CodeOverflow
        FROM (SELECT TOP (@DummyTop) * FROM @TokenSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenText
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, Text )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, Text
        FROM (SELECT TOP (@DummyTop) * FROM @TokenTexts) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenText C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.StringSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, Text, TextOverflow, IsMin, IsMax )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, Text, TextOverflow, IsMin, IsMax
        FROM (SELECT TOP (@DummyTop) * FROM @StringSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.StringSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.UriSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, Uri )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, Uri
        FROM (SELECT TOP (@DummyTop) * FROM @UriSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.UriSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.NumberSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SingleValue, LowValue, HighValue )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SingleValue, LowValue, HighValue
        FROM (SELECT TOP (@DummyTop) * FROM @NumberSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.NumberSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.QuantitySearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, QuantityCodeId, SingleValue, LowValue, HighValue )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId, QuantityCodeId, SingleValue, LowValue, HighValue
        FROM (SELECT TOP (@DummyTop) * FROM @QuantitySearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.QuantitySearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.DateTimeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, StartDateTime, EndDateTime, IsLongerThanADay, IsMin, IsMax )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, StartDateTime, EndDateTime, IsLongerThanADay, IsMin, IsMax
        FROM (SELECT TOP (@DummyTop) * FROM @DateTimeSearchParms) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.DateTimeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.VectorSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, ChunkOrdinal, EmbeddingModelId, SourceTextHash, SourceTextCompressed, Embedding )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, ChunkOrdinal, EmbeddingModelId, SourceTextHash, SourceTextCompressed, CAST(Embedding AS vector(1536))
        FROM (SELECT TOP (@DummyTop) * FROM @VectorSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.VectorSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.ReferenceTokenCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri1, ReferenceResourceTypeId1, ReferenceResourceId1, ReferenceResourceVersion1, SystemId2, Code2, CodeOverflow2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri1, ReferenceResourceTypeId1, ReferenceResourceId1, ReferenceResourceVersion1, SystemId2, Code2, CodeOverflow2
        FROM (SELECT TOP (@DummyTop) * FROM @ReferenceTokenCompositeSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.ReferenceTokenCompositeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenTokenCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SystemId2, Code2, CodeOverflow2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SystemId2, Code2, CodeOverflow2
        FROM (SELECT TOP (@DummyTop) * FROM @TokenTokenCompositeSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenTokenCompositeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenDateTimeCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, StartDateTime2, EndDateTime2, IsLongerThanADay2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, StartDateTime2, EndDateTime2, IsLongerThanADay2
        FROM (SELECT TOP (@DummyTop) * FROM @TokenDateTimeCompositeSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenDateTimeCompositeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenQuantityCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, SystemId2, QuantityCodeId2, LowValue2, HighValue2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, SystemId2, QuantityCodeId2, LowValue2, HighValue2
        FROM (SELECT TOP (@DummyTop) * FROM @TokenQuantityCompositeSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenQuantityCompositeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenStringCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, Text2, TextOverflow2 )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, Text2, TextOverflow2
        FROM (SELECT TOP (@DummyTop) * FROM @TokenStringCompositeSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenStringCompositeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount

    INSERT INTO dbo.TokenNumberNumberCompositeSearchParam
           ( ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, LowValue2, HighValue2, SingleValue3, LowValue3, HighValue3, HasRange )
      SELECT ResourceTypeId, ResourceSurrogateId, SearchParamId, SystemId1, Code1, CodeOverflow1, SingleValue2, LowValue2, HighValue2, SingleValue3, LowValue3, HighValue3, HasRange
        FROM (SELECT TOP (@DummyTop) * FROM @TokenNumberNumberCompositeSearchParams) A
        WHERE EXISTS (SELECT * FROM @Existing B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.SurrogateId = A.ResourceSurrogateId)
          AND NOT EXISTS (SELECT * FROM dbo.TokenNumberNumberCompositeSearchParam C WHERE C.ResourceTypeId = A.ResourceTypeId AND C.ResourceSurrogateId = A.ResourceSurrogateId)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    SET @AffectedRows += @@rowcount
  END

  IF @IsResourceChangeCaptureEnabled = 1 AND @IsAppLevelTx = 0
    EXECUTE dbo.CaptureResourceIdsForChanges @Resources

  IF @TransactionId IS NOT NULL
    EXECUTE dbo.MergeResourcesCommitTransaction @TransactionId

  IF @InitialTranCount = 0 AND @@trancount > 0 COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@AffectedRows
END TRY
BEGIN CATCH
  IF @InitialTranCount = 0 AND @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error',@Start=@st;

  IF @RaiseExceptionOnConflict = 1 AND error_message() LIKE '%''dbo.Resource''%'
  BEGIN
    IF error_number() = 2601
      THROW 50409, 'Resource has been recently updated or added, please compare the resource content in code for any duplicate updates.', 1;
    ELSE IF error_number() = 2627
      THROW 50424, 'Cannot persit resource due to a conflict with duplicated keys. Check the volume of resource being submited for ingestion.', 1;
    ELSE
      THROW;
  END
  ELSE
    THROW;
END CATCH
GO

-- 2.5 Patch dbo.MergeResourcesAndSearchParams to accept and forward @IsAppLevelTx.
CREATE OR ALTER PROCEDURE dbo.MergeResourcesAndSearchParams
     @SearchParams dbo.SearchParamList READONLY
    ,@ReindexId bigint = NULL
    ,@IsResourceChangeCaptureEnabled bit = 0
    ,@TransactionId bigint = NULL
    ,@IsAppLevelTx bit = 0
    ,@Resources dbo.ResourceList READONLY
    ,@ResourceWriteClaims dbo.ResourceWriteClaimList READONLY
    ,@ReferenceSearchParams dbo.ReferenceSearchParamList READONLY
    ,@TokenSearchParams dbo.TokenSearchParamList READONLY
    ,@TokenTexts dbo.TokenTextList READONLY
    ,@StringSearchParams dbo.StringSearchParamList READONLY
    ,@UriSearchParams dbo.UriSearchParamList READONLY
    ,@NumberSearchParams dbo.NumberSearchParamList READONLY
    ,@QuantitySearchParams dbo.QuantitySearchParamList READONLY
    ,@DateTimeSearchParms dbo.DateTimeSearchParamList READONLY
    ,@VectorSearchParams dbo.VectorSearchParamList READONLY
    ,@ReferenceTokenCompositeSearchParams dbo.ReferenceTokenCompositeSearchParamList READONLY
    ,@TokenTokenCompositeSearchParams dbo.TokenTokenCompositeSearchParamList READONLY
    ,@TokenDateTimeCompositeSearchParams dbo.TokenDateTimeCompositeSearchParamList READONLY
    ,@TokenQuantityCompositeSearchParams dbo.TokenQuantityCompositeSearchParamList READONLY
    ,@TokenStringCompositeSearchParams dbo.TokenStringCompositeSearchParamList READONLY
    ,@TokenNumberNumberCompositeSearchParams dbo.TokenNumberNumberCompositeSearchParamList READONLY
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(200) = 'R='+convert(varchar,(SELECT count(*) FROM @Resources))+' SP='+convert(varchar,(SELECT count(*) FROM @SearchParams))+' AT='+convert(varchar,@IsAppLevelTx)
       ,@st datetime = getUTCdate()
       ,@Rows int = 0

BEGIN TRY
  SET TRANSACTION ISOLATION LEVEL SERIALIZABLE

  BEGIN TRANSACTION

  EXECUTE dbo.MergeSearchParams @SearchParams, @ReindexId

  IF EXISTS (SELECT * FROM @Resources)
    EXECUTE dbo.MergeResources
             @AffectedRows = @Rows OUTPUT
            ,@RaiseExceptionOnConflict = 1
            ,@IsResourceChangeCaptureEnabled = @IsResourceChangeCaptureEnabled
            ,@TransactionId = @TransactionId
            ,@SingleTransaction = 1
            ,@IsAppLevelTx = @IsAppLevelTx
            ,@Resources = @Resources
            ,@ResourceWriteClaims = @ResourceWriteClaims
            ,@ReferenceSearchParams = @ReferenceSearchParams
            ,@TokenSearchParams = @TokenSearchParams
            ,@TokenTexts = @TokenTexts
            ,@StringSearchParams = @StringSearchParams
            ,@UriSearchParams = @UriSearchParams
            ,@NumberSearchParams = @NumberSearchParams
            ,@QuantitySearchParams = @QuantitySearchParams
            ,@DateTimeSearchParms = @DateTimeSearchParms
            ,@VectorSearchParams = @VectorSearchParams
            ,@ReferenceTokenCompositeSearchParams = @ReferenceTokenCompositeSearchParams
            ,@TokenTokenCompositeSearchParams = @TokenTokenCompositeSearchParams
            ,@TokenDateTimeCompositeSearchParams = @TokenDateTimeCompositeSearchParams
            ,@TokenQuantityCompositeSearchParams = @TokenQuantityCompositeSearchParams
            ,@TokenStringCompositeSearchParams = @TokenStringCompositeSearchParams
            ,@TokenNumberNumberCompositeSearchParams = @TokenNumberNumberCompositeSearchParams;
  ELSE
    IF @TransactionId IS NOT NULL
      EXECUTE dbo.MergeResourcesCommitTransaction @TransactionId

  COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Action='Merge',@Rows=@Rows
END TRY
BEGIN CATCH
  IF @@trancount > 0 ROLLBACK TRANSACTION;
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error',@Start=@st;
  THROW
END CATCH
GO

-- 2.6 Shard finalization sproc (idempotent commit cleanup or abort compensation):
--     * @Committed = 1: flips older IsHistory = 0 rows of updated resources to history
--       (respecting KeepHistory & InvisibleHistory), deletes their search params,
--       captures deferred ResourceChangeData entries, and removes tracking rows.
--     * @Committed = 0: compensates an aborted global transaction by deleting the newly
--       inserted rows and all their search params, removing tracking rows, and marking
--       the shard's dbo.Transactions row failed.
CREATE OR ALTER PROCEDURE dbo.FinalizeGlobalTransaction
    @TransactionId bigint,
    @Committed     bit,
    @AffectedRows  int = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @st datetime = getUTCdate();
    DECLARE @SP varchar(100) = object_name(@@procid);
    DECLARE @Mode varchar(100) = 'T=' + CONVERT(varchar, @TransactionId) + ' C=' + CONVERT(varchar, @Committed);

    SET @AffectedRows = 0;

    DECLARE @TargetSurrogateIds TABLE
    (
        TypeId                         smallint NOT NULL,
        SurrogateId                    bigint   NOT NULL,
        KeepHistory                    bit      NOT NULL,
        IsResourceChangeCaptureEnabled bit      NOT NULL,

        PRIMARY KEY (TypeId, SurrogateId)
    );

    BEGIN TRY
        BEGIN TRANSACTION;

        IF @Committed = 1
        BEGIN
            INSERT INTO @TargetSurrogateIds (TypeId, SurrogateId, KeepHistory, IsResourceChangeCaptureEnabled)
            SELECT R.ResourceTypeId,
                   R.ResourceSurrogateId,
                   CONVERT(bit, MAX(CONVERT(tinyint, W.KeepHistory))),
                   CONVERT(bit, MAX(CONVERT(tinyint, W.IsResourceChangeCaptureEnabled)))
            FROM dbo.GlobalTransactionWrites W
            JOIN dbo.Resource R
              ON R.ResourceTypeId = W.ResourceTypeId
             AND R.ResourceId = W.ResourceId
             AND R.IsHistory = 0
             AND R.ResourceSurrogateId < W.ResourceSurrogateId
             AND ISNULL(R.TransactionId, -1) <> @TransactionId
            WHERE W.TransactionId = @TransactionId
              AND W.IsHistory = 0
              AND W.HasVersionToCompare = 1
            GROUP BY R.ResourceTypeId, R.ResourceSurrogateId;

            IF @@ROWCOUNT > 0
            BEGIN
                UPDATE dbo.Resource
                SET IsHistory = 1
                WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId AND T.KeepHistory = 1);
                SET @AffectedRows += @@ROWCOUNT;

                IF NOT EXISTS (SELECT 1 FROM dbo.Parameters WHERE Id = 'InvisibleHistory.IsEnabled' AND Number = 0)
                BEGIN
                    UPDATE dbo.Resource
                    SET IsHistory = 1,
                        RawResource = 0xF,
                        SearchParamHash = NULL,
                        HistoryTransactionId = @TransactionId
                    WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId AND T.KeepHistory = 0 AND T.IsResourceChangeCaptureEnabled = 1);
                    SET @AffectedRows += @@ROWCOUNT;

                    DELETE FROM dbo.Resource
                    WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId AND T.KeepHistory = 0 AND T.IsResourceChangeCaptureEnabled = 0);
                    SET @AffectedRows += @@ROWCOUNT;
                END
                ELSE
                BEGIN
                    DELETE FROM dbo.Resource
                    WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId AND T.KeepHistory = 0);
                    SET @AffectedRows += @@ROWCOUNT;
                END

                DELETE FROM dbo.ResourceWriteClaim WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.ReferenceSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenText WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.StringSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.UriSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.NumberSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.QuantitySearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.DateTimeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.VectorSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.ReferenceTokenCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenTokenCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenDateTimeCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenQuantityCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenStringCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenNumberNumberCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
            END

            -- Emit deferred change-feed entries only upon commit finalization.
            IF EXISTS (SELECT 1 FROM dbo.GlobalTransactionWrites WHERE TransactionId = @TransactionId AND IsResourceChangeCaptureEnabled = 1 AND IsHistory = 0)
            BEGIN
                INSERT INTO dbo.ResourceChangeData (ResourceId, ResourceTypeId, ResourceVersion, ResourceChangeTypeId)
                SELECT ResourceId,
                       ResourceTypeId,
                       Version,
                       CASE WHEN IsDeleted = 1 THEN 2 WHEN Version > 1 THEN 1 ELSE 0 END
                FROM dbo.GlobalTransactionWrites
                WHERE TransactionId = @TransactionId
                  AND IsResourceChangeCaptureEnabled = 1
                  AND IsHistory = 0;
            END

            DELETE FROM dbo.GlobalTransactionWrites
            WHERE TransactionId = @TransactionId;
        END
        ELSE
        BEGIN
            -- Abort compensation: delete every row written by @TransactionId and its search params.
            INSERT INTO @TargetSurrogateIds (TypeId, SurrogateId, KeepHistory, IsResourceChangeCaptureEnabled)
            SELECT ResourceTypeId, ResourceSurrogateId, 0, 0
            FROM dbo.GlobalTransactionWrites
            WHERE TransactionId = @TransactionId;

            IF @@ROWCOUNT > 0
            BEGIN
                DELETE FROM dbo.ResourceWriteClaim WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.ReferenceSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenText WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.StringSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.UriSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.NumberSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.QuantitySearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.DateTimeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.VectorSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.ReferenceTokenCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenTokenCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenDateTimeCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenQuantityCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenStringCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
                DELETE FROM dbo.TokenNumberNumberCompositeSearchParam WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;

                DELETE FROM dbo.Resource
                WHERE EXISTS (SELECT 1 FROM @TargetSurrogateIds T WHERE T.TypeId = ResourceTypeId AND T.SurrogateId = ResourceSurrogateId);
                SET @AffectedRows += @@ROWCOUNT;
            END

            DELETE FROM dbo.GlobalTransactionWrites
            WHERE TransactionId = @TransactionId;

            UPDATE dbo.Transactions
            SET IsCompleted = 1,
                EndDate = ISNULL(EndDate, getUTCdate()),
                IsSuccess = 0,
                FailureReason = ISNULL(FailureReason, 'Global transaction aborted')
            WHERE SurrogateIdRangeFirstValue = @TransactionId;
        END

        COMMIT TRANSACTION;

        EXECUTE dbo.LogEvent @Process=@SP, @Mode=@Mode, @Status='End', @Start=@st, @Rows=@AffectedRows;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        IF error_number() = 1750 THROW;
        EXECUTE dbo.LogEvent @Process=@SP, @Mode=@Mode, @Status='Error', @Start=@st;
        THROW;
    END CATCH
END
GO

-- 2.7 Patch dbo.GetResources:
--     * Tolerates multiple IsHistory = 0 rows via CROSS APPLY TOP 1 ORDER BY ResourceSurrogateId DESC.
--     * Accepts optional @VisibilityBoundary bigint = NULL (passed only when AppLevelTx is active)
--       so point reads, vreads, and If-Match precondition lookups agree with search visibility.
CREATE OR ALTER PROCEDURE dbo.GetResources
    @ResourceKeys       dbo.ResourceKeyList READONLY,
    @VisibilityBoundary bigint = NULL
AS
set nocount on
DECLARE @st datetime = getUTCdate()
       ,@SP varchar(100) = 'GetResources'
       ,@InputRows int
       ,@DummyTop bigint = 9223372036854775807
       ,@NotNullVersionExists bit
       ,@NullVersionExists bit
       ,@MinRT smallint
       ,@MaxRT smallint

SELECT @MinRT = min(ResourceTypeId), @MaxRT = max(ResourceTypeId), @InputRows = count(*), @NotNullVersionExists = max(CASE WHEN Version IS NOT NULL THEN 1 ELSE 0 END), @NullVersionExists = max(CASE WHEN Version IS NULL THEN 1 ELSE 0 END) FROM @ResourceKeys

DECLARE @Mode varchar(150) = 'RT=['+convert(varchar,@MinRT)+','+convert(varchar,@MaxRT)+'] Cnt='+convert(varchar,@InputRows)+' NNVE='+convert(varchar,@NotNullVersionExists)+' NVE='+convert(varchar,@NullVersionExists)+' VB='+isnull(convert(varchar,@VisibilityBoundary),'NULL')

BEGIN TRY
  IF @NotNullVersionExists = 1
    IF @NullVersionExists = 0
      SELECT B.ResourceTypeId
            ,B.ResourceId
            ,ResourceSurrogateId
            ,B.Version
            ,IsDeleted
            ,IsHistory
            ,RawResource
            ,IsRawResourceMetaSet
            ,SearchParamHash
        FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys) A
             JOIN dbo.Resource B WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId_Version) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.Version = A.Version
        WHERE (@VisibilityBoundary IS NULL OR B.TransactionId IS NULL OR B.TransactionId <= @VisibilityBoundary)
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    ELSE
      SELECT *
        FROM (SELECT B.ResourceTypeId
                    ,B.ResourceId
                    ,ResourceSurrogateId
                    ,B.Version
                    ,IsDeleted
                    ,IsHistory
                    ,RawResource
                    ,IsRawResourceMetaSet
                    ,SearchParamHash
                FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys WHERE Version IS NOT NULL) A
                     JOIN dbo.Resource B WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId_Version) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.Version = A.Version
                WHERE (@VisibilityBoundary IS NULL OR B.TransactionId IS NULL OR B.TransactionId <= @VisibilityBoundary)
              UNION ALL
              SELECT B.ResourceTypeId
                    ,B.ResourceId
                    ,B.ResourceSurrogateId
                    ,B.Version
                    ,B.IsDeleted
                    ,B.IsHistory
                    ,B.RawResource
                    ,B.IsRawResourceMetaSet
                    ,B.SearchParamHash
                FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys WHERE Version IS NULL) A
                     CROSS APPLY
                     (
                       SELECT TOP 1 R.ResourceTypeId
                                   ,R.ResourceId
                                   ,R.ResourceSurrogateId
                                   ,R.Version
                                   ,R.IsDeleted
                                   ,R.IsHistory
                                   ,R.RawResource
                                   ,R.IsRawResourceMetaSet
                                   ,R.SearchParamHash
                         FROM dbo.Resource R WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId)
                         WHERE R.ResourceTypeId = A.ResourceTypeId
                           AND R.ResourceId = A.ResourceId
                           AND R.IsHistory = 0
                           AND (@VisibilityBoundary IS NULL OR R.TransactionId IS NULL OR R.TransactionId <= @VisibilityBoundary)
                         ORDER BY R.ResourceSurrogateId DESC
                     ) B
             ) A
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
  ELSE
    SELECT B.ResourceTypeId
          ,B.ResourceId
          ,B.ResourceSurrogateId
          ,B.Version
          ,B.IsDeleted
          ,B.IsHistory
          ,B.RawResource
          ,B.IsRawResourceMetaSet
          ,B.SearchParamHash
      FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys) A
           CROSS APPLY
           (
             SELECT TOP 1 R.ResourceTypeId
                         ,R.ResourceId
                         ,R.ResourceSurrogateId
                         ,R.Version
                         ,R.IsDeleted
                         ,R.IsHistory
                         ,R.RawResource
                         ,R.IsRawResourceMetaSet
                         ,R.SearchParamHash
               FROM dbo.Resource R WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId)
               WHERE R.ResourceTypeId = A.ResourceTypeId
                 AND R.ResourceId = A.ResourceId
                 AND R.IsHistory = 0
                 AND (@VisibilityBoundary IS NULL OR R.TransactionId IS NULL OR R.TransactionId <= @VisibilityBoundary)
               ORDER BY R.ResourceSurrogateId DESC
           ) B
      OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@@rowcount
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error',@Start=@st;
  THROW
END CATCH
GO

-- 2.8 Patch dbo.GetResourcesByTypeAndSurrogateIdRange to accept optional @VisibilityBoundary
--     and deduplicate coexisting IsHistory = 0 rows when @IncludeHistory = 0.
CREATE OR ALTER PROCEDURE dbo.GetResourcesByTypeAndSurrogateIdRange
    @ResourceTypeId     smallint,
    @StartId            bigint,
    @EndId              bigint,
    @GlobalEndId        bigint = NULL,
    @IncludeHistory     bit    = 0,
    @IncludeDeleted     bit    = 0,
    @VisibilityBoundary bigint = NULL
AS
set nocount on
DECLARE @SP varchar(100) = 'GetResourcesByTypeAndSurrogateIdRange'
       ,@Mode varchar(150) = 'RT='+isnull(convert(varchar,@ResourceTypeId),'NULL')
                           +' S='+isnull(convert(varchar,@StartId),'NULL')
                           +' E='+isnull(convert(varchar,@EndId),'NULL')
                           +' GE='+isnull(convert(varchar,@GlobalEndId),'NULL')
                           +' HI='+isnull(convert(varchar,@IncludeHistory),'NULL')
                           +' DE='+isnull(convert(varchar,@IncludeDeleted),'NULL')
                           +' VB='+isnull(convert(varchar,@VisibilityBoundary),'NULL')
       ,@st datetime = getUTCdate()
       ,@DummyTop bigint = 9223372036854775807

BEGIN TRY
  DECLARE @ResourceIds TABLE (ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS PRIMARY KEY)
  DECLARE @SurrogateIds TABLE (MaxSurrogateId bigint PRIMARY KEY)

  IF @GlobalEndId IS NOT NULL AND @IncludeHistory = 0 -- snapshot view
  BEGIN
    INSERT INTO @ResourceIds
      SELECT DISTINCT ResourceId
        FROM dbo.Resource
        WHERE ResourceTypeId = @ResourceTypeId
          AND ResourceSurrogateId BETWEEN @StartId AND @EndId
          AND IsHistory = 1
          AND (IsDeleted = 0 OR @IncludeDeleted = 1)
          AND (@VisibilityBoundary IS NULL OR TransactionId IS NULL OR TransactionId <= @VisibilityBoundary)
        OPTION (MAXDOP 1)

    IF @@rowcount > 0
      INSERT INTO @SurrogateIds
        SELECT ResourceSurrogateId
          FROM (SELECT ResourceId, ResourceSurrogateId, RowId = row_number() OVER (PARTITION BY ResourceId ORDER BY ResourceSurrogateId DESC)
                  FROM dbo.Resource WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId_Version)
                  WHERE ResourceTypeId = @ResourceTypeId
                    AND ResourceId IN (SELECT TOP (@DummyTop) ResourceId FROM @ResourceIds)
                    AND ResourceSurrogateId BETWEEN @StartId AND @GlobalEndId
                    AND (@VisibilityBoundary IS NULL OR TransactionId IS NULL OR TransactionId <= @VisibilityBoundary)
               ) A
          WHERE RowId = 1
            AND ResourceSurrogateId BETWEEN @StartId AND @EndId
          OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
  END

  IF @VisibilityBoundary IS NOT NULL AND @IncludeHistory = 0
  BEGIN
    SELECT ResourceTypeId, ResourceId, Version, IsDeleted, ResourceSurrogateId, RequestMethod, IsMatch = convert(bit,1), IsPartial = convert(bit,0), IsRawResourceMetaSet, SearchParamHash, RawResource, IsHistory
      FROM (
        SELECT ResourceTypeId, ResourceId, Version, IsDeleted, ResourceSurrogateId, RequestMethod, IsRawResourceMetaSet, SearchParamHash, RawResource, IsHistory,
               ROW_NUMBER() OVER (PARTITION BY ResourceId ORDER BY ResourceSurrogateId DESC) AS RowNum
          FROM dbo.Resource
          WHERE ResourceTypeId = @ResourceTypeId
            AND ResourceSurrogateId BETWEEN @StartId AND @EndId
            AND IsHistory = 0
            AND (IsDeleted = 0 OR @IncludeDeleted = 1)
            AND (TransactionId IS NULL OR TransactionId <= @VisibilityBoundary)
      ) D
      WHERE D.RowNum = 1
    UNION ALL
    SELECT ResourceTypeId, ResourceId, Version, IsDeleted, ResourceSurrogateId, RequestMethod, IsMatch = convert(bit,1), IsPartial = convert(bit,0), IsRawResourceMetaSet, SearchParamHash, RawResource, IsHistory
      FROM @SurrogateIds
           INNER LOOP JOIN dbo.Resource WITH (FORCESEEK (PKC_Resource (ResourceTypeId, ResourceSurrogateId))) ON ResourceTypeId = @ResourceTypeId AND ResourceSurrogateId = MaxSurrogateId
      WHERE IsHistory = 1
        AND (IsDeleted = 0 OR @IncludeDeleted = 1)
        AND (TransactionId IS NULL OR TransactionId <= @VisibilityBoundary)
      OPTION (MAXDOP 1)
  END
  ELSE
  BEGIN
    SELECT ResourceTypeId, ResourceId, Version, IsDeleted, ResourceSurrogateId, RequestMethod, IsMatch = convert(bit,1), IsPartial = convert(bit,0), IsRawResourceMetaSet, SearchParamHash, RawResource, IsHistory
      FROM dbo.Resource
      WHERE ResourceTypeId = @ResourceTypeId
        AND ResourceSurrogateId BETWEEN @StartId AND @EndId
        AND (IsHistory = 0 OR @IncludeHistory = 1)
        AND (IsDeleted = 0 OR @IncludeDeleted = 1)
        AND (@VisibilityBoundary IS NULL OR TransactionId IS NULL OR TransactionId <= @VisibilityBoundary)
    UNION ALL
    SELECT ResourceTypeId, ResourceId, Version, IsDeleted, ResourceSurrogateId, RequestMethod, IsMatch = convert(bit,1), IsPartial = convert(bit,0), IsRawResourceMetaSet, SearchParamHash, RawResource, IsHistory
      FROM @SurrogateIds
           INNER LOOP JOIN dbo.Resource WITH (FORCESEEK (PKC_Resource (ResourceTypeId, ResourceSurrogateId))) ON ResourceTypeId = @ResourceTypeId AND ResourceSurrogateId = MaxSurrogateId
      WHERE IsHistory = 1
        AND (IsDeleted = 0 OR @IncludeDeleted = 1)
        AND (@VisibilityBoundary IS NULL OR TransactionId IS NULL OR TransactionId <= @VisibilityBoundary)
      OPTION (MAXDOP 1)
  END

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@@rowcount
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO

-- Record Shard DB patch marker (verified once per DB by AppLevelTxPatchVerifier).
IF EXISTS (SELECT 1 FROM dbo.Parameters WHERE Id = 'Sharding.AppLevelTxPatch.Shard')
    UPDATE dbo.Parameters
    SET Number = 2,
        Char = 'Branch2-AppLevelTx-Shard-v2',
        Date = getUTCdate()
    WHERE Id = 'Sharding.AppLevelTxPatch.Shard';
ELSE
    INSERT INTO dbo.Parameters (Id, Number, Char, Date)
    VALUES ('Sharding.AppLevelTxPatch.Shard', 2, 'Branch2-AppLevelTx-Shard-v2', getUTCdate());
GO
