-- Schema 126: pin the sharding routing writes to input-driven nested-loop seeks (ADR 2611). After a statistics update a plan could
-- scan the whole routing table and be reused for every small write.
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
  -- Every statement drives nested-loop seeks from the input list. A plan compiled for a large input (or after a statistics update)
  -- can otherwise scan the whole table and then be reused for the small inputs most writes send.
  -- An existing locator a write is about to use must not look old to the orphan cleanup watchdog, whose grace period exceeds the
  -- 10 minute refresh threshold plus the longest write. The threshold keeps repeated writes from rewriting the row.
  UPDATE B SET LastWriteDate = getUTCdate()
    FROM @Locators A
         JOIN dbo.ResourceLocator B WITH (FORCESEEK) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
    WHERE B.LastWriteDate < dateadd(minute, -10, getUTCdate())
    OPTION (LOOP JOIN)

  INSERT INTO dbo.ResourceLocator
         ( ResourceTypeId, ResourceId, Bucket )
    SELECT ResourceTypeId, ResourceId, Bucket
      FROM @Locators A
      WHERE NOT EXISTS (SELECT * FROM dbo.ResourceLocator B WITH (UPDLOCK, HOLDLOCK, FORCESEEK) WHERE B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId)
      OPTION (LOOP JOIN)
  SET @Rows = @@rowcount

  SELECT B.ResourceTypeId, B.ResourceId, B.Bucket
    FROM @Locators A
         JOIN dbo.ResourceLocator B WITH (FORCESEEK) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
    OPTION (LOOP JOIN)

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
  -- Every statement drives nested-loop seeks from the input list. A plan compiled for a large input (or after a statistics update)
  -- can otherwise scan the whole table and then be reused for the small inputs most writes send.
  -- An existing pointer a write is about to rely on must not look old to the orphan cleanup watchdog, whose grace period exceeds the
  -- 10 minute refresh threshold plus the longest write. The threshold keeps repeated writes (a large Group) from rewriting every row.
  UPDATE B SET LastWriteDate = getUTCdate()
    FROM @Pointers A
         JOIN dbo.CompartmentPointer B WITH (FORCESEEK) ON B.PatientId = A.PatientId AND B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
    WHERE B.LastWriteDate < dateadd(minute, -10, getUTCdate())
    OPTION (LOOP JOIN)

  INSERT INTO dbo.CompartmentPointer
         ( PatientId, ResourceTypeId, ResourceId, HomeBucket )
    SELECT PatientId, ResourceTypeId, ResourceId, HomeBucket
      FROM @Pointers A
      WHERE NOT EXISTS (SELECT * FROM dbo.CompartmentPointer B WITH (UPDLOCK, HOLDLOCK, FORCESEEK) WHERE B.PatientId = A.PatientId AND B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId)
      OPTION (LOOP JOIN)
  SET @Rows = @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
