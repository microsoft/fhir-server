CREATE VIEW dbo.ReferenceSearchParam
AS
SELECT A.ResourceTypeId
      ,A.ResourceSurrogateId
      ,A.SearchParamId
      ,A.BaseUri
      ,A.ReferenceResourceTypeId
      ,CASE WHEN A.ReferenceResourceIdInt = 0 THEN A.ReferenceResourceId ELSE B.ResourceId END AS ReferenceResourceId
      ,A.ReferenceResourceVersion
  FROM dbo.ReferenceSearchParams A
       LEFT OUTER JOIN dbo.ResourceIdIntMap B ON B.ResourceTypeId = A.ReferenceResourceTypeId AND B.ResourceIdInt = A.ReferenceResourceIdInt
GO
CREATE TRIGGER dbo.ReferenceSearchParamIns ON dbo.ReferenceSearchParam INSTEAD OF INSERT
AS
BEGIN
  DECLARE @NewResourceIds TABLE
  (
      ResourceTypeId smallint NOT NULL
     ,ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL
     ,PRIMARY KEY (ResourceTypeId, ResourceId)
  )

  INSERT INTO @NewResourceIds (ResourceTypeId, ResourceId)
    SELECT DISTINCT I.ReferenceResourceTypeId, I.ReferenceResourceId
      FROM Inserted I
      WHERE I.ReferenceResourceTypeId IS NOT NULL
        AND NOT EXISTS
        (
          SELECT 1
            FROM dbo.ResourceIdIntMap M WITH (UPDLOCK, HOLDLOCK)
            WHERE M.ResourceTypeId = I.ReferenceResourceTypeId
              AND M.ResourceId = I.ReferenceResourceId
      )

  DECLARE @ResourceCount int = (SELECT COUNT(*) FROM @NewResourceIds)
  IF @ResourceCount > 0
  BEGIN
    DECLARE @FirstResourceIdInt bigint
    EXECUTE dbo.AssignResourceIdInts @ResourceCount, @FirstResourceIdInt OUT

    INSERT INTO dbo.ResourceIdIntMap (ResourceTypeId, ResourceIdInt, ResourceId)
      SELECT ResourceTypeId, @FirstResourceIdInt + RowNumber - 1, ResourceId
        FROM
        (
            SELECT ResourceTypeId, ResourceId, ROW_NUMBER() OVER (ORDER BY ResourceTypeId, ResourceId) AS RowNumber
              FROM @NewResourceIds
        ) A
  END

  INSERT INTO dbo.ReferenceSearchParams (ResourceTypeId, ResourceSurrogateId, SearchParamId, BaseUri, ReferenceResourceTypeId, ReferenceResourceIdInt, ReferenceResourceId, ReferenceResourceVersion)
    SELECT I.ResourceTypeId, I.ResourceSurrogateId, I.SearchParamId, I.BaseUri, I.ReferenceResourceTypeId, ISNULL(M.ResourceIdInt, 0), CASE WHEN M.ResourceIdInt IS NULL THEN I.ReferenceResourceId ELSE '' END, I.ReferenceResourceVersion
      FROM Inserted I
           LEFT OUTER JOIN dbo.ResourceIdIntMap M ON M.ResourceTypeId = I.ReferenceResourceTypeId AND M.ResourceId = I.ReferenceResourceId
END
GO
CREATE TRIGGER dbo.ReferenceSearchParamDel ON dbo.ReferenceSearchParam INSTEAD OF DELETE
AS
BEGIN
  DELETE FROM A
    FROM dbo.ReferenceSearchParams A
    WHERE EXISTS
    (
        SELECT 1
          FROM Deleted B
               LEFT OUTER JOIN dbo.ResourceIdIntMap M ON M.ResourceTypeId = B.ReferenceResourceTypeId AND M.ResourceId = B.ReferenceResourceId
          WHERE B.ResourceTypeId = A.ResourceTypeId
            AND B.ResourceSurrogateId = A.ResourceSurrogateId
            AND B.SearchParamId = A.SearchParamId
            AND ((B.ReferenceResourceTypeId IS NULL AND A.ReferenceResourceTypeId IS NULL AND A.ReferenceResourceIdInt = 0 AND A.ReferenceResourceId = B.ReferenceResourceId)
                 OR (B.ReferenceResourceTypeId = A.ReferenceResourceTypeId AND M.ResourceIdInt = A.ReferenceResourceIdInt))
            AND (B.BaseUri = A.BaseUri OR B.BaseUri IS NULL AND A.BaseUri IS NULL)
            AND (B.ReferenceResourceVersion = A.ReferenceResourceVersion OR B.ReferenceResourceVersion IS NULL AND A.ReferenceResourceVersion IS NULL)
    )
END
GO
