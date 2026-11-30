--DROP PROCEDURE dbo.GetPatientReferences
GO
CREATE PROCEDURE dbo.GetPatientReferences @ResourceKeys dbo.ResourceKeyList READONLY, @PatientResourceTypeId smallint
AS
-- Sharded deployments only (ADR 2611): returns the local Patient references of the current versions of the given resources,
-- so the coordinator can diff compartment pointers when a resource is updated or deleted.
set nocount on
SELECT A.ResourceTypeId, A.ResourceId, C.SearchParamId, C.ReferenceResourceId
  FROM (SELECT DISTINCT ResourceTypeId, ResourceId FROM @ResourceKeys) A
       JOIN dbo.Resource B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.IsHistory = 0
       JOIN dbo.ReferenceSearchParam C ON C.ResourceTypeId = B.ResourceTypeId AND C.ResourceSurrogateId = B.ResourceSurrogateId
  WHERE C.ReferenceResourceTypeId = @PatientResourceTypeId
    AND C.BaseUri IS NULL
  OPTION (LOOP JOIN)
GO
