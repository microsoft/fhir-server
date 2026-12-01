-- Schema 125: orphan cleanup of sharding routing rows (ADR 2611). LastWriteDate lets the per-shard watchdog skip rows of in-flight writes.
IF col_length('dbo.ResourceLocator','LastWriteDate') IS NULL
  ALTER TABLE dbo.ResourceLocator ADD LastWriteDate datetime NOT NULL CONSTRAINT DF_ResourceLocator_LastWriteDate DEFAULT getUTCdate()
GO
IF col_length('dbo.CompartmentPointer','LastWriteDate') IS NULL
  ALTER TABLE dbo.CompartmentPointer ADD LastWriteDate datetime NOT NULL CONSTRAINT DF_CompartmentPointer_LastWriteDate DEFAULT getUTCdate()
GO
ALTER PROCEDURE dbo.PutResourceLocators @Locators dbo.ResourceLocatorList READONLY
AS
-- Placement is fixed on first write: existing locators are never changed here. Returns the effective locators for the input keys,
-- so a writer that raced another writer learns the bucket that won.
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @Locators))
       ,@st datetime = getUTCdate()
       ,@Rows int = 0

BEGIN TRY
  -- An existing locator a write is about to use must not look old to the orphan cleanup watchdog, whose grace period exceeds the
  -- 10 minute refresh threshold plus the longest write. The threshold keeps repeated writes from rewriting the row.
  UPDATE B SET LastWriteDate = getUTCdate()
    FROM @Locators A
         JOIN dbo.ResourceLocator B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
    WHERE B.LastWriteDate < dateadd(minute, -10, getUTCdate())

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
ALTER PROCEDURE dbo.PutCompartmentPointers @Pointers dbo.CompartmentPointerList READONLY
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @Pointers))
       ,@st datetime = getUTCdate()
       ,@Rows int

BEGIN TRY
  -- An existing pointer a write is about to rely on must not look old to the orphan cleanup watchdog, whose grace period exceeds the
  -- 10 minute refresh threshold plus the longest write. The threshold keeps repeated writes (a large Group) from rewriting every row.
  UPDATE B SET LastWriteDate = getUTCdate()
    FROM @Pointers A
         JOIN dbo.CompartmentPointer B ON B.PatientId = A.PatientId AND B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
    WHERE B.LastWriteDate < dateadd(minute, -10, getUTCdate())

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
ALTER PROCEDURE dbo.DeleteResourceLocators @ResourceKeys dbo.ResourceKeyList READONLY, @GracePeriodSec int = NULL -- when set, rows written within the grace period are kept
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @ResourceKeys))+' G='+isnull(convert(varchar,@GracePeriodSec),'NULL')
       ,@st datetime = getUTCdate()
       ,@Rows int

BEGIN TRY
  DELETE FROM dbo.ResourceLocator WHERE EXISTS (SELECT * FROM @ResourceKeys A WHERE A.ResourceTypeId = ResourceLocator.ResourceTypeId AND A.ResourceId = ResourceLocator.ResourceId)
                                     AND (@GracePeriodSec IS NULL OR LastWriteDate < dateadd(second, -@GracePeriodSec, getUTCdate()))
  SET @Rows = @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
ALTER PROCEDURE dbo.DeleteCompartmentPointers @Pointers dbo.CompartmentPointerList READONLY, @GracePeriodSec int = NULL -- when set, rows written within the grace period are kept
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Rows='+convert(varchar,(SELECT count(*) FROM @Pointers))+' G='+isnull(convert(varchar,@GracePeriodSec),'NULL')
       ,@st datetime = getUTCdate()
       ,@Rows int

BEGIN TRY
  DELETE FROM dbo.CompartmentPointer WHERE EXISTS (SELECT * FROM @Pointers A WHERE A.PatientId = CompartmentPointer.PatientId AND A.ResourceTypeId = CompartmentPointer.ResourceTypeId AND A.ResourceId = CompartmentPointer.ResourceId)
                                        AND (@GracePeriodSec IS NULL OR LastWriteDate < dateadd(second, -@GracePeriodSec, getUTCdate()))
  SET @Rows = @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
