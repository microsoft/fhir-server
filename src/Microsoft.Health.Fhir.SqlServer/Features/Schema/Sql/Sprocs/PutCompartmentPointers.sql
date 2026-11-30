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
