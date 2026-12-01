--DROP PROCEDURE dbo.DeleteResourceLocators
GO
CREATE PROCEDURE dbo.DeleteResourceLocators @ResourceKeys dbo.ResourceKeyList READONLY, @GracePeriodSec int = NULL -- when set, rows written within the grace period are kept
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
