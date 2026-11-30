-- Schema 123: patient-centric sharding (ADR 2611). All objects are inert unless the server runs with sharding enabled.
IF col_length('dbo.Resource','BucketId') IS NULL
  ALTER TABLE dbo.Resource ADD BucketId smallint NULL
GO
EXECUTE sp_refreshview 'dbo.CurrentResource'
GO
IF NOT EXISTS (SELECT * FROM sys.table_types WHERE name = 'ResourceBucketList' AND schema_id = schema_id('dbo'))
BEGIN
CREATE TYPE dbo.ResourceBucketList AS TABLE
(
    ResourceTypeId       smallint            NOT NULL
   ,ResourceSurrogateId  bigint              NOT NULL
   ,BucketId             smallint            NOT NULL

    PRIMARY KEY (ResourceTypeId, ResourceSurrogateId)
)
END
GO
IF NOT EXISTS (SELECT * FROM sys.table_types WHERE name = 'ResourceLocatorList' AND schema_id = schema_id('dbo'))
BEGIN
CREATE TYPE dbo.ResourceLocatorList AS TABLE
(
    ResourceTypeId       smallint            NOT NULL
   ,ResourceId           varchar(128)        COLLATE Latin1_General_100_CS_AS NOT NULL
   ,Bucket               smallint            NOT NULL

    PRIMARY KEY (ResourceTypeId, ResourceId)
)
END
GO
IF NOT EXISTS (SELECT * FROM sys.table_types WHERE name = 'CompartmentPointerList' AND schema_id = schema_id('dbo'))
BEGIN
CREATE TYPE dbo.CompartmentPointerList AS TABLE
(
    PatientId            varchar(128)        COLLATE Latin1_General_100_CS_AS NOT NULL
   ,ResourceTypeId       smallint            NOT NULL
   ,ResourceId           varchar(128)        COLLATE Latin1_General_100_CS_AS NOT NULL
   ,HomeBucket           smallint            NOT NULL

    PRIMARY KEY (PatientId, ResourceTypeId, ResourceId)
)
END
GO
IF object_id('dbo.ResourceLocator') IS NULL
BEGIN
-- Sharded deployments only (ADR 2611). Lives on the shard that owns bucket hash('{ResourceType}/{ResourceId}') and records
-- the home bucket of a resource whose placement is not computable from its id (patient compartment members and rule-placed types).
-- Placement is fixed on first write, so rows are inserted once and only removed by hard delete.
CREATE TABLE dbo.ResourceLocator
(
    ResourceTypeId              smallint                NOT NULL,
    ResourceId                  varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    Bucket                      smallint                NOT NULL

    CONSTRAINT PKC_ResourceLocator PRIMARY KEY CLUSTERED (ResourceTypeId, ResourceId) WITH (DATA_COMPRESSION = PAGE)
)
END
GO
IF object_id('dbo.CompartmentPointer') IS NULL
BEGIN
-- Sharded deployments only (ADR 2611). Lives on the shard that owns the patient's bucket and points to a resource in that patient's
-- compartment whose home bucket belongs to another patient (the resource's primary patient), so single-patient and compartment
-- searches can find it without a fan-out.
CREATE TABLE dbo.CompartmentPointer
(
    PatientId                   varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    ResourceTypeId              smallint                NOT NULL,
    ResourceId                  varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    HomeBucket                  smallint                NOT NULL

    CONSTRAINT PKC_CompartmentPointer PRIMARY KEY CLUSTERED (PatientId, ResourceTypeId, ResourceId) WITH (DATA_COMPRESSION = PAGE)
)
END
GO
IF object_id('dbo.ShardMap') IS NULL
BEGIN
-- Sharded deployments only (ADR 2611). Used in the catalog database: maps each placement bucket to the shard that owns it.
CREATE TABLE dbo.ShardMap
(
    Bucket                      smallint                NOT NULL,
    ShardId                     smallint                NOT NULL

    CONSTRAINT PKC_ShardMap PRIMARY KEY CLUSTERED (Bucket)
)
END
GO
IF object_id('dbo.ShardMapVersion') IS NULL
BEGIN
-- Single row. Version increases whenever any bucket is reassigned, so cached maps and continuation tokens can detect staleness.
CREATE TABLE dbo.ShardMapVersion
(
    Id                          tinyint                 NOT NULL CONSTRAINT DF_ShardMapVersion_Id DEFAULT 1,
    Version                     int                     NOT NULL,
    BucketCount                 smallint                NOT NULL,
    ShardCount                  smallint                NOT NULL,
    LastUpdated                 datetime                NOT NULL CONSTRAINT DF_ShardMapVersion_LastUpdated DEFAULT getUTCdate()

    CONSTRAINT PKC_ShardMapVersion PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT CH_ShardMapVersion_Id CHECK (Id = 1)
)
END
GO
IF object_id('dbo.ReplicaRepair') IS NULL
BEGIN
-- Sharded deployments only (ADR 2611). Used in the catalog database: replicated reference resources whose copy on a shard
-- failed to write after the home shard committed. A background worker re-copies the current version from the home shard.
CREATE TABLE dbo.ReplicaRepair
(
    ResourceTypeId              smallint                NOT NULL,
    ResourceId                  varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    ShardId                     smallint                NOT NULL,
    EnqueueDate                 datetime                NOT NULL CONSTRAINT DF_ReplicaRepair_EnqueueDate DEFAULT getUTCdate(),
    Attempts                    int                     NOT NULL CONSTRAINT DF_ReplicaRepair_Attempts DEFAULT 0,
    NextAttemptDate             datetime                NOT NULL CONSTRAINT DF_ReplicaRepair_NextAttemptDate DEFAULT getUTCdate(),
    LastError                   nvarchar(1000)          NULL

    CONSTRAINT PKC_ReplicaRepair PRIMARY KEY CLUSTERED (ResourceTypeId, ResourceId, ShardId)
)

CREATE INDEX IX_NextAttemptDate ON dbo.ReplicaRepair (NextAttemptDate)
END
GO
CREATE OR ALTER PROCEDURE dbo.PutResourceLocators @Locators dbo.ResourceLocatorList READONLY
AS
-- Placement is fixed on first write: existing locators are never changed here. Returns the effective locators for the input keys,
-- so a writer that raced another writer learns the bucket that won.
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @Locators))
       ,@st datetime = getUTCdate()
       ,@Rows int = 0

BEGIN TRY
  INSERT INTO dbo.ResourceLocator
         ( ResourceTypeId, ResourceId, Bucket )
    SELECT ResourceTypeId, ResourceId, Bucket
      FROM @Locators A
      WHERE NOT EXISTS (SELECT * FROM dbo.ResourceLocator B WITH (UPDLOCK, HOLDLOCK) WHERE B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId)
  SET @Rows = @@rowcount

  SELECT B.ResourceTypeId, B.ResourceId, B.Bucket
    FROM @Locators A
         JOIN dbo.ResourceLocator B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
CREATE OR ALTER PROCEDURE dbo.GetResourceLocators @ResourceKeys dbo.ResourceKeyList READONLY
AS
set nocount on
SELECT B.ResourceTypeId, B.ResourceId, B.Bucket
  FROM (SELECT DISTINCT ResourceTypeId, ResourceId FROM @ResourceKeys) A
       JOIN dbo.ResourceLocator B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
  OPTION (LOOP JOIN)
GO
CREATE OR ALTER PROCEDURE dbo.DeleteResourceLocators @ResourceKeys dbo.ResourceKeyList READONLY
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @ResourceKeys))
       ,@st datetime = getUTCdate()
       ,@Rows int

BEGIN TRY
  DELETE FROM dbo.ResourceLocator WHERE EXISTS (SELECT * FROM @ResourceKeys A WHERE A.ResourceTypeId = ResourceLocator.ResourceTypeId AND A.ResourceId = ResourceLocator.ResourceId)
  SET @Rows = @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
CREATE OR ALTER PROCEDURE dbo.PutCompartmentPointers @Pointers dbo.CompartmentPointerList READONLY
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @Pointers))
       ,@st datetime = getUTCdate()
       ,@Rows int

BEGIN TRY
  INSERT INTO dbo.CompartmentPointer
         ( PatientId, ResourceTypeId, ResourceId, HomeBucket )
    SELECT PatientId, ResourceTypeId, ResourceId, HomeBucket
      FROM @Pointers A
      WHERE NOT EXISTS (SELECT * FROM dbo.CompartmentPointer B WITH (UPDLOCK, HOLDLOCK) WHERE B.PatientId = A.PatientId AND B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId)
  SET @Rows = @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
CREATE OR ALTER PROCEDURE dbo.DeleteCompartmentPointers @Pointers dbo.CompartmentPointerList READONLY
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @Pointers))
       ,@st datetime = getUTCdate()
       ,@Rows int

BEGIN TRY
  DELETE FROM dbo.CompartmentPointer WHERE EXISTS (SELECT * FROM @Pointers A WHERE A.PatientId = CompartmentPointer.PatientId AND A.ResourceTypeId = CompartmentPointer.ResourceTypeId AND A.ResourceId = CompartmentPointer.ResourceId)
  SET @Rows = @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
CREATE OR ALTER PROCEDURE dbo.GetCompartmentPointers @PatientId varchar(128), @ResourceTypeId smallint = NULL
AS
set nocount on
SELECT PatientId, ResourceTypeId, ResourceId, HomeBucket
  FROM dbo.CompartmentPointer
  WHERE PatientId = @PatientId
    AND (@ResourceTypeId IS NULL OR ResourceTypeId = @ResourceTypeId)
  OPTION (RECOMPILE)
GO
CREATE OR ALTER PROCEDURE dbo.GetPatientReferences @ResourceKeys dbo.ResourceKeyList READONLY, @PatientResourceTypeId smallint
AS
-- Sharded deployments only (ADR 2611): returns the local Patient references of the current versions of the given resources,
-- so the coordinator can diff compartment pointers when a resource is updated or deleted.
set nocount on
SELECT A.ResourceTypeId, A.ResourceId, C.SearchParamId, C.ReferenceResourceId
  FROM (SELECT DISTINCT ResourceTypeId, ResourceId FROM @ResourceKeys) A
       JOIN dbo.Resource B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.IsHistory = 0
       JOIN dbo.ReferenceSearchParam C ON C.ResourceTypeId = B.ResourceTypeId AND C.ResourceSurrogateId = B.ResourceSurrogateId
  WHERE C.ReferenceResourceTypeId = @PatientResourceTypeId
    AND C.BaseUri IS NULL
  OPTION (LOOP JOIN)
GO
CREATE OR ALTER PROCEDURE dbo.GetShardMap
AS
-- Sharded deployments only (ADR 2611). First result set: the version row (empty if not initialized). Second: bucket to shard rows.
set nocount on
SELECT Version, BucketCount, ShardCount, LastUpdated FROM dbo.ShardMapVersion
SELECT Bucket, ShardId FROM dbo.ShardMap ORDER BY Bucket
GO
CREATE OR ALTER PROCEDURE dbo.InitializeShardMap @BucketCount smallint, @ShardCount smallint
AS
-- Sharded deployments only (ADR 2611). Creates the default contiguous map (shard = bucket * ShardCount / BucketCount) at version 1
-- when the map is empty. Idempotent. Fails if an existing map was created with different counts.
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Buckets='+convert(varchar,@BucketCount)+' Shards='+convert(varchar,@ShardCount)
       ,@st datetime = getUTCdate()
       ,@Rows int = 0
       ,@ExistingBuckets smallint
       ,@ExistingShards smallint

BEGIN TRY
  IF @BucketCount IS NULL OR @BucketCount < 1 OR @ShardCount IS NULL OR @ShardCount < 1 OR @ShardCount > @BucketCount
    THROW 50000, 'Invalid bucket or shard count.', 1;

  BEGIN TRANSACTION

  SELECT @ExistingBuckets = BucketCount, @ExistingShards = ShardCount FROM dbo.ShardMapVersion WITH (UPDLOCK, HOLDLOCK)

  IF @ExistingBuckets IS NULL
  BEGIN
    DELETE FROM dbo.ShardMap;

    WITH Numbers AS (SELECT TOP (@BucketCount) convert(int, row_number() OVER (ORDER BY (SELECT NULL)) - 1) AS Bucket FROM sys.all_columns A CROSS JOIN sys.all_columns B)
    INSERT INTO dbo.ShardMap (Bucket, ShardId)
      SELECT Bucket, convert(smallint, Bucket * @ShardCount / @BucketCount) FROM Numbers
    SET @Rows = @@rowcount

    INSERT INTO dbo.ShardMapVersion (Id, Version, BucketCount, ShardCount) VALUES (1, 1, @BucketCount, @ShardCount)
  END
  ELSE IF @ExistingBuckets <> @BucketCount OR @ExistingShards <> @ShardCount
  BEGIN
    DECLARE @Msg nvarchar(200) = 'Shard map exists with '+convert(varchar,@ExistingBuckets)+' buckets and '+convert(varchar,@ExistingShards)+' shards.';
    THROW 50000, @Msg, 1;
  END

  COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
CREATE OR ALTER PROCEDURE dbo.EnqueueReplicaRepair @ResourceTypeId smallint, @ResourceId varchar(128), @ShardId smallint, @Error nvarchar(1000) = NULL
AS
-- Sharded deployments only (ADR 2611). Records a replica copy that must be re-applied. Re-enqueueing an existing entry makes it due now.
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'RT='+convert(varchar,@ResourceTypeId)+' Shard='+convert(varchar,@ShardId)
       ,@st datetime = getUTCdate()

BEGIN TRY
  UPDATE dbo.ReplicaRepair WITH (UPDLOCK, HOLDLOCK)
    SET NextAttemptDate = getUTCdate()
       ,LastError = isnull(@Error, LastError)
    WHERE ResourceTypeId = @ResourceTypeId AND ResourceId = @ResourceId AND ShardId = @ShardId

  IF @@rowcount = 0
    INSERT INTO dbo.ReplicaRepair (ResourceTypeId, ResourceId, ShardId, LastError) VALUES (@ResourceTypeId, @ResourceId, @ShardId, @Error)

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=1
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  IF error_number() = 2627 RETURN -- a concurrent enqueue of the same entry already recorded it
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
CREATE OR ALTER PROCEDURE dbo.DequeueReplicaRepairs @Count int = 100, @LeaseSeconds int = 60
AS
-- Sharded deployments only (ADR 2611). Leases up to @Count due entries: increments Attempts and pushes NextAttemptDate out with
-- exponential backoff (capped at one hour), so concurrent workers do not pick the same entries. Callers delete entries they repair.
set nocount on
DECLARE @Now datetime = getUTCdate()

UPDATE TOP (@Count) dbo.ReplicaRepair WITH (READPAST, UPDLOCK, ROWLOCK)
  SET Attempts = Attempts + 1
     ,NextAttemptDate = dateadd(second, CASE WHEN Attempts >= 6 THEN 3600 ELSE @LeaseSeconds * power(2, Attempts) END, @Now)
  OUTPUT inserted.ResourceTypeId, inserted.ResourceId, inserted.ShardId, inserted.Attempts, inserted.EnqueueDate
  WHERE NextAttemptDate <= @Now
GO
CREATE OR ALTER PROCEDURE dbo.DeleteReplicaRepair @ResourceTypeId smallint, @ResourceId varchar(128), @ShardId smallint
AS
set nocount on
DELETE FROM dbo.ReplicaRepair WHERE ResourceTypeId = @ResourceTypeId AND ResourceId = @ResourceId AND ShardId = @ShardId
GO
CREATE OR ALTER PROCEDURE dbo.GetReplicaRepairStats
AS
-- Sharded deployments only (ADR 2611). Backlog size and age of the oldest entry, for replica lag metrics.
set nocount on
SELECT Backlog = count(*)
      ,OldestEnqueueDate = min(EnqueueDate)
      ,MaxAttempts = isnull(max(Attempts), 0)
  FROM dbo.ReplicaRepair
GO
CREATE OR ALTER PROCEDURE dbo.GetDictionaries
AS
-- Sharded deployments only (ADR 2611). Runs on the catalog, which owns dictionary ids. Returns every dictionary as one JSON document
-- that dbo.MergeDictionaries applies on each shard, so ids are identical across all databases.
set nocount on
SELECT Dictionaries =
  (SELECT ResourceType = (SELECT Id = ResourceTypeId, Name FROM dbo.ResourceType FOR JSON PATH, INCLUDE_NULL_VALUES)
         ,SearchParam = (SELECT Id = SearchParamId, Uri, Status, LastUpdated, IsPartiallySupported FROM dbo.SearchParam FOR JSON PATH, INCLUDE_NULL_VALUES)
         ,[System] = (SELECT Id = SystemId, Value FROM dbo.System FOR JSON PATH, INCLUDE_NULL_VALUES)
         ,QuantityCode = (SELECT Id = QuantityCodeId, Value FROM dbo.QuantityCode FOR JSON PATH, INCLUDE_NULL_VALUES)
         ,ClaimType = (SELECT Id = ClaimTypeId, Name FROM dbo.ClaimType FOR JSON PATH, INCLUDE_NULL_VALUES)
         ,CompartmentType = (SELECT Id = CompartmentTypeId, Name FROM dbo.CompartmentType FOR JSON PATH, INCLUDE_NULL_VALUES)
     FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
GO
CREATE OR ALTER PROCEDURE dbo.MergeDictionaries @Dictionaries nvarchar(max)
AS
-- Sharded deployments only (ADR 2611). Runs on a shard. Inserts catalog dictionary rows with the catalog's ids and refreshes
-- search parameter status. Fails if a shard row conflicts with the catalog (same name with another id, or the reverse).
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Len='+convert(varchar,len(@Dictionaries))
       ,@st datetime = getUTCdate()
       ,@Rows int = 0
       ,@Conflict nvarchar(300)

BEGIN TRY
  IF isjson(@Dictionaries) <> 1 THROW 50000, 'Dictionaries must be a JSON document.', 1;

  BEGIN TRANSACTION

  EXECUTE sp_getapplock @Resource = 'MergeDictionaries', @LockMode = 'Exclusive', @LockOwner = 'Transaction'

  -- ResourceType
  SELECT @Conflict = 'Dictionary id conflict with catalog: ResourceType '+S.Name
    FROM openjson(@Dictionaries, '$.ResourceType') WITH (Id smallint, Name nvarchar(50)) S
         JOIN dbo.ResourceType T ON (T.Name = S.Name COLLATE Latin1_General_100_CS_AS AND T.ResourceTypeId <> S.Id) OR (T.ResourceTypeId = S.Id AND T.Name <> S.Name COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.ResourceType ON
  INSERT INTO dbo.ResourceType (ResourceTypeId, Name)
    SELECT Id, Name FROM openjson(@Dictionaries, '$.ResourceType') WITH (Id smallint, Name nvarchar(50)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.ResourceType T WHERE T.ResourceTypeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.ResourceType OFF

  -- SearchParam
  SELECT @Conflict = 'Dictionary id conflict with catalog: SearchParam '+S.Uri
    FROM openjson(@Dictionaries, '$.SearchParam') WITH (Id smallint, Uri varchar(128)) S
         JOIN dbo.SearchParam T ON (T.Uri = S.Uri COLLATE Latin1_General_100_CS_AS AND T.SearchParamId <> S.Id) OR (T.SearchParamId = S.Id AND T.Uri <> S.Uri COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  UPDATE T
    SET Status = S.Status, LastUpdated = S.LastUpdated, IsPartiallySupported = S.IsPartiallySupported
    FROM dbo.SearchParam T
         JOIN openjson(@Dictionaries, '$.SearchParam') WITH (Id smallint, Status varchar(20), LastUpdated datetimeoffset(7), IsPartiallySupported bit) S ON S.Id = T.SearchParamId
    WHERE T.Status <> S.Status OR T.LastUpdated <> S.LastUpdated OR T.IsPartiallySupported <> S.IsPartiallySupported
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.SearchParam ON
  INSERT INTO dbo.SearchParam (SearchParamId, Uri, Status, LastUpdated, IsPartiallySupported)
    SELECT Id, Uri, Status, LastUpdated, IsPartiallySupported
      FROM openjson(@Dictionaries, '$.SearchParam') WITH (Id smallint, Uri varchar(128), Status varchar(20), LastUpdated datetimeoffset(7), IsPartiallySupported bit) S
      WHERE NOT EXISTS (SELECT * FROM dbo.SearchParam T WHERE T.SearchParamId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.SearchParam OFF

  -- System
  SELECT @Conflict = 'Dictionary id conflict with catalog: System '+left(S.Value,200)
    FROM openjson(@Dictionaries, '$.System') WITH (Id int, Value nvarchar(256)) S
         JOIN dbo.System T ON (T.Value = S.Value AND T.SystemId <> S.Id) OR (T.SystemId = S.Id AND T.Value <> S.Value)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.System ON
  INSERT INTO dbo.System (SystemId, Value)
    SELECT Id, Value FROM openjson(@Dictionaries, '$.System') WITH (Id int, Value nvarchar(256)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.System T WHERE T.SystemId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.System OFF

  -- QuantityCode
  SELECT @Conflict = 'Dictionary id conflict with catalog: QuantityCode '+left(S.Value,200)
    FROM openjson(@Dictionaries, '$.QuantityCode') WITH (Id int, Value nvarchar(256)) S
         JOIN dbo.QuantityCode T ON (T.Value = S.Value COLLATE Latin1_General_100_CS_AS AND T.QuantityCodeId <> S.Id) OR (T.QuantityCodeId = S.Id AND T.Value <> S.Value COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.QuantityCode ON
  INSERT INTO dbo.QuantityCode (QuantityCodeId, Value)
    SELECT Id, Value FROM openjson(@Dictionaries, '$.QuantityCode') WITH (Id int, Value nvarchar(256)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.QuantityCode T WHERE T.QuantityCodeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.QuantityCode OFF

  -- ClaimType
  SELECT @Conflict = 'Dictionary id conflict with catalog: ClaimType '+S.Name
    FROM openjson(@Dictionaries, '$.ClaimType') WITH (Id tinyint, Name varchar(128)) S
         JOIN dbo.ClaimType T ON (T.Name = S.Name COLLATE Latin1_General_100_CS_AS AND T.ClaimTypeId <> S.Id) OR (T.ClaimTypeId = S.Id AND T.Name <> S.Name COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.ClaimType ON
  INSERT INTO dbo.ClaimType (ClaimTypeId, Name)
    SELECT Id, Name FROM openjson(@Dictionaries, '$.ClaimType') WITH (Id tinyint, Name varchar(128)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.ClaimType T WHERE T.ClaimTypeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.ClaimType OFF

  -- CompartmentType
  SELECT @Conflict = 'Dictionary id conflict with catalog: CompartmentType '+S.Name
    FROM openjson(@Dictionaries, '$.CompartmentType') WITH (Id tinyint, Name varchar(128)) S
         JOIN dbo.CompartmentType T ON (T.Name = S.Name COLLATE Latin1_General_100_CS_AS AND T.CompartmentTypeId <> S.Id) OR (T.CompartmentTypeId = S.Id AND T.Name <> S.Name COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.CompartmentType ON
  INSERT INTO dbo.CompartmentType (CompartmentTypeId, Name)
    SELECT Id, Name FROM openjson(@Dictionaries, '$.CompartmentType') WITH (Id tinyint, Name varchar(128)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.CompartmentType T WHERE T.CompartmentTypeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.CompartmentType OFF

  COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error',@Text=@Conflict;
  THROW
END CATCH
GO
ALTER PROCEDURE dbo.MergeResources
-- This stored procedure can be used for:
-- 1. Ordinary put with single version per resource in input
-- 2. Put with history preservation (multiple input versions per resource)
-- 3. Copy from one gen2 store to another with ResourceSurrogateId preserved.
    @AffectedRows int = 0 OUT
   ,@RaiseExceptionOnConflict bit = 1
   ,@IsResourceChangeCaptureEnabled bit = 0
   ,@TransactionId bigint = NULL
   ,@SingleTransaction bit = 1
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
   ,@ResourceBuckets dbo.ResourceBucketList READONLY -- sharded deployments only (ADR 2611); empty otherwise
AS
set nocount on
DECLARE @st datetime = getUTCdate()
       ,@SP varchar(100) = object_name(@@procid)
       ,@DummyTop bigint = 9223372036854775807
       ,@InitialTranCount int = @@trancount
       ,@IsRetry bit = 0

DECLARE @Mode varchar(200) = isnull((SELECT 'RT=['+convert(varchar,min(ResourceTypeId))+','+convert(varchar,max(ResourceTypeId))+'] Sur=['+convert(varchar,min(ResourceSurrogateId))+','+convert(varchar,max(ResourceSurrogateId))+'] V='+convert(varchar,max(Version))+' Rows='+convert(varchar,count(*)) FROM @Resources),'Input=Empty')
SET @Mode += ' E='+convert(varchar,@RaiseExceptionOnConflict)+' CC='+convert(varchar,@IsResourceChangeCaptureEnabled)+' IT='+convert(varchar,@InitialTranCount)+' T='+isnull(convert(varchar,@TransactionId),'NULL')+' ST='+convert(varchar,@SingleTransaction)

SET @AffectedRows = 0

BEGIN TRY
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
    IF EXISTS (SELECT * -- This extra statement avoids putting range locks when we don't need them
                 FROM @Resources A JOIN dbo.Resource B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
                 --WHERE B.IsHistory = 0 -- With this clause wrong plans are created on empty/small database. Commented until resource separation is in place.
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
    
      -- If all resources being merged are already in the resource table with updated versions this is a retry and only search parameters need to be updated.
      IF @@rowcount = (SELECT count(*) FROM @Resources) SET @IsRetry = 1

      IF @IsRetry = 0 COMMIT TRANSACTION -- commit check transaction 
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
             LEFT OUTER JOIN dbo.Resource B -- WITH (UPDLOCK, HOLDLOCK) These locking hints cause deadlocks and are not needed. Racing might lead to tries to insert dups in unique index (with version key), but it will fail anyway, and in no case this will cause incorrect data saved.
               ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.IsHistory = 0
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))

    -- Consider surrogate id out of allignment as a conflict
    IF @RaiseExceptionOnConflict = 1 AND EXISTS (SELECT * FROM @ResourceInfos WHERE (PreviousVersion IS NOT NULL AND Version <= PreviousVersion) OR (PreviousSurrogateId IS NOT NULL AND SurrogateId <= PreviousSurrogateId))
      THROW 50409, 'Resource has been recently updated or added, please compare the resource content in code for any duplicate updates', 1

    INSERT INTO @PreviousSurrogateIds
      SELECT ResourceTypeId, PreviousSurrogateId, KeepHistory
        FROM @ResourceInfos 
        WHERE PreviousSurrogateId IS NOT NULL

    IF @@rowcount > 0
    BEGIN
      UPDATE dbo.Resource
        SET IsHistory = 1
        WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId AND KeepHistory = 1)
      SET @AffectedRows += @@rowcount

      IF @IsResourceChangeCaptureEnabled = 1 AND NOT EXISTS (SELECT * FROM dbo.Parameters WHERE Id = 'InvisibleHistory.IsEnabled' AND Number = 0)
        UPDATE dbo.Resource
          SET IsHistory = 1
             ,RawResource = 0xF -- "invisible" value
             ,SearchParamHash = NULL
             ,HistoryTransactionId = @TransactionId
          WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId AND KeepHistory = 0)
      ELSE
        DELETE FROM dbo.Resource WHERE EXISTS (SELECT * FROM @PreviousSurrogateIds WHERE TypeId = ResourceTypeId AND SurrogateId = ResourceSurrogateId AND KeepHistory = 0)
      SET @AffectedRows += @@rowcount

      -- Cleanup search parameters for historical versions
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

      --EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Info',@Start=@st,@Rows=@AffectedRows,@Text='Old rows'
    END

    INSERT INTO dbo.Resource 
           ( ResourceTypeId, ResourceId, Version, IsHistory, ResourceSurrogateId, IsDeleted, RequestMethod, RawResource, IsRawResourceMetaSet, SearchParamHash,  TransactionId, BucketId )
      SELECT A.ResourceTypeId, A.ResourceId, A.Version, A.IsHistory, A.ResourceSurrogateId, A.IsDeleted, A.RequestMethod, A.RawResource, A.IsRawResourceMetaSet, A.SearchParamHash, @TransactionId, B.BucketId
        FROM @Resources A
             LEFT OUTER JOIN @ResourceBuckets B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
    SET @AffectedRows += @@rowcount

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
  END -- @IsRetry = 0
  ELSE
  BEGIN -- @IsRetry = 1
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

  IF @IsResourceChangeCaptureEnabled = 1 --If the resource change capture feature is enabled, to execute a stored procedure called CaptureResourceChanges to insert resource change data.
    EXECUTE dbo.CaptureResourceIdsForChanges @Resources

  IF @TransactionId IS NOT NULL
    EXECUTE dbo.MergeResourcesCommitTransaction @TransactionId

  IF @InitialTranCount = 0 AND @@trancount > 0 COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@AffectedRows
END TRY
BEGIN CATCH
  IF @InitialTranCount = 0 AND @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.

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
ALTER PROCEDURE dbo.MergeResourcesAndSearchParams 
     @SearchParams dbo.SearchParamList READONLY
    ,@ReindexId bigint = NULL
    ,@IsResourceChangeCaptureEnabled bit = 0
    ,@TransactionId bigint = NULL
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
    ,@ResourceBuckets dbo.ResourceBucketList READONLY
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(200) = 'R='+convert(varchar,(SELECT count(*) FROM @Resources))+' SP='+convert(varchar,(SELECT count(*) FROM @SearchParams))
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
            ,@TokenNumberNumberCompositeSearchParams = @TokenNumberNumberCompositeSearchParams
            ,@ResourceBuckets = @ResourceBuckets;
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
