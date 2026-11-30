--DROP PROCEDURE dbo.GetDictionaries
GO
CREATE PROCEDURE dbo.GetDictionaries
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
