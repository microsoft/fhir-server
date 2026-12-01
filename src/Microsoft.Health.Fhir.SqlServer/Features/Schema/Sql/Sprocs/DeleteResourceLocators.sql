--DROP PROCEDURE dbo.DeleteResourceLocators
GO
CREATE PROCEDURE dbo.DeleteResourceLocators @ResourceKeys dbo.ResourceKeyList READONLY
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
