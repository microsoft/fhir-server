--DROP PROCEDURE dbo.DeleteCompartmentPointers
GO
CREATE PROCEDURE dbo.DeleteCompartmentPointers @Pointers dbo.CompartmentPointerList READONLY, @GracePeriodSec int = NULL -- when set, rows written within the grace period are kept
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
