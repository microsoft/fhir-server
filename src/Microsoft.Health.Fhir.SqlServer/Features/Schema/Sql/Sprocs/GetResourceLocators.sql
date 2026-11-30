--DROP PROCEDURE dbo.GetResourceLocators
GO
CREATE PROCEDURE dbo.GetResourceLocators @ResourceKeys dbo.ResourceKeyList READONLY
AS
set nocount on
SELECT B.ResourceTypeId, B.ResourceId, B.Bucket
  FROM (SELECT DISTINCT ResourceTypeId, ResourceId FROM @ResourceKeys) A
       JOIN dbo.ResourceLocator B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId
  OPTION (LOOP JOIN)
GO
