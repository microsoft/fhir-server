--DROP PROCEDURE dbo.PutCompartmentPointers
GO
CREATE PROCEDURE dbo.PutCompartmentPointers @Pointers dbo.CompartmentPointerList READONLY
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
