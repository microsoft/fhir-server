--DROP PROCEDURE dbo.PutResourceLocators
GO
CREATE PROCEDURE dbo.PutResourceLocators @Locators dbo.ResourceLocatorList READONLY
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
