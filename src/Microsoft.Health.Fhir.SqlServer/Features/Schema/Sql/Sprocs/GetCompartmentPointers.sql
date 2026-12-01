--DROP PROCEDURE dbo.GetCompartmentPointers
GO
CREATE PROCEDURE dbo.GetCompartmentPointers @PatientId varchar(128), @ResourceTypeId smallint = NULL
AS
set nocount on
SELECT PatientId, ResourceTypeId, ResourceId, HomeBucket
  FROM dbo.CompartmentPointer
  WHERE PatientId = @PatientId
    AND (@ResourceTypeId IS NULL OR ResourceTypeId = @ResourceTypeId)
  OPTION (RECOMPILE)
GO
