CREATE VIEW dbo.Resource
AS
SELECT A.ResourceTypeId
      ,A.ResourceSurrogateId
      ,C.ResourceId
      ,A.ResourceIdInt
      ,A.Version
      ,A.IsHistory
      ,A.IsDeleted
      ,A.RequestMethod
      ,B.RawResource
      ,A.IsRawResourceMetaSet
      ,A.SearchParamHash
      ,A.TransactionId
      ,A.HistoryTransactionId
      ,A.OffsetInFile
  FROM dbo.CurrentResources A
       LEFT OUTER JOIN dbo.RawResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
       LEFT OUTER JOIN dbo.ResourceIdIntMap C ON C.ResourceTypeId = A.ResourceTypeId AND C.ResourceIdInt = A.ResourceIdInt
UNION ALL
SELECT A.ResourceTypeId
      ,A.ResourceSurrogateId
      ,C.ResourceId
      ,A.ResourceIdInt
      ,A.Version
      ,A.IsHistory
      ,A.IsDeleted
      ,A.RequestMethod
      ,B.RawResource
      ,A.IsRawResourceMetaSet
      ,A.SearchParamHash
      ,A.TransactionId
      ,A.HistoryTransactionId
      ,A.OffsetInFile
  FROM dbo.HistoryResources A
       LEFT OUTER JOIN dbo.RawResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
       LEFT OUTER JOIN dbo.ResourceIdIntMap C ON C.ResourceTypeId = A.ResourceTypeId AND C.ResourceIdInt = A.ResourceIdInt
GO
CREATE TRIGGER dbo.ResourceIns ON dbo.Resource INSTEAD OF INSERT
AS
BEGIN
  DECLARE @NewResourceIds TABLE
  (
      ResourceTypeId smallint NOT NULL
     ,ResourceId varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL
     ,PRIMARY KEY (ResourceTypeId, ResourceId)
  )

  INSERT INTO @NewResourceIds (ResourceTypeId, ResourceId)
    SELECT DISTINCT I.ResourceTypeId, I.ResourceId
      FROM Inserted I
      WHERE NOT EXISTS
      (
          SELECT 1
            FROM dbo.ResourceIdIntMap M WITH (UPDLOCK, HOLDLOCK)
            WHERE M.ResourceTypeId = I.ResourceTypeId
              AND M.ResourceId = I.ResourceId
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

  INSERT INTO dbo.RawResources (ResourceTypeId, ResourceSurrogateId, RawResource)
    SELECT ResourceTypeId, ResourceSurrogateId, RawResource
      FROM Inserted
      WHERE RawResource IS NOT NULL

  INSERT INTO dbo.CurrentResources (ResourceTypeId, ResourceSurrogateId, ResourceIdInt, Version, IsDeleted, RequestMethod, IsRawResourceMetaSet, SearchParamHash, TransactionId, HistoryTransactionId, OffsetInFile)
    SELECT I.ResourceTypeId, I.ResourceSurrogateId, M.ResourceIdInt, I.Version, I.IsDeleted, I.RequestMethod, I.IsRawResourceMetaSet, I.SearchParamHash, I.TransactionId, I.HistoryTransactionId, I.OffsetInFile
      FROM Inserted I
           JOIN dbo.ResourceIdIntMap M ON M.ResourceTypeId = I.ResourceTypeId AND M.ResourceId = I.ResourceId
      WHERE I.IsHistory = 0

  INSERT INTO dbo.HistoryResources (ResourceTypeId, ResourceSurrogateId, ResourceIdInt, Version, IsDeleted, RequestMethod, IsRawResourceMetaSet, SearchParamHash, TransactionId, HistoryTransactionId, OffsetInFile)
    SELECT I.ResourceTypeId, I.ResourceSurrogateId, M.ResourceIdInt, I.Version, I.IsDeleted, I.RequestMethod, I.IsRawResourceMetaSet, I.SearchParamHash, I.TransactionId, I.HistoryTransactionId, I.OffsetInFile
      FROM Inserted I
           JOIN dbo.ResourceIdIntMap M ON M.ResourceTypeId = I.ResourceTypeId AND M.ResourceId = I.ResourceId
      WHERE I.IsHistory = 1
END
GO
CREATE TRIGGER dbo.ResourceUpd ON dbo.Resource INSTEAD OF UPDATE
AS
BEGIN
  IF UPDATE(IsDeleted) AND UPDATE(RawResource) AND UPDATE(SearchParamHash) AND UPDATE(HistoryTransactionId) AND NOT UPDATE(IsHistory)
  BEGIN
    UPDATE B
      SET RawResource = A.RawResource
      FROM Inserted A
           JOIN dbo.RawResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId

    INSERT INTO dbo.RawResources (ResourceTypeId, ResourceSurrogateId, RawResource)
      SELECT I.ResourceTypeId, I.ResourceSurrogateId, I.RawResource
        FROM Inserted I
        WHERE I.RawResource IS NOT NULL
          AND NOT EXISTS
          (
              SELECT 1
                FROM dbo.RawResources R
                WHERE R.ResourceTypeId = I.ResourceTypeId
                  AND R.ResourceSurrogateId = I.ResourceSurrogateId
          )

    UPDATE B
      SET IsDeleted = A.IsDeleted
         ,SearchParamHash = A.SearchParamHash
         ,HistoryTransactionId = A.HistoryTransactionId
      FROM Inserted A
           JOIN dbo.CurrentResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId

    UPDATE B
      SET IsDeleted = A.IsDeleted
         ,SearchParamHash = A.SearchParamHash
         ,HistoryTransactionId = A.HistoryTransactionId
      FROM Inserted A
           JOIN dbo.HistoryResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId

    RETURN
  END

  IF UPDATE(SearchParamHash) AND NOT UPDATE(IsHistory)
  BEGIN
    UPDATE B
      SET SearchParamHash = A.SearchParamHash
      FROM Inserted A
           JOIN dbo.CurrentResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId
      WHERE A.IsHistory = 0

    RETURN
  END

  IF UPDATE(RawResource)
  BEGIN
    UPDATE B
      SET RawResource = A.RawResource
      FROM Inserted A
           JOIN dbo.RawResources B ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId

    INSERT INTO dbo.RawResources (ResourceTypeId, ResourceSurrogateId, RawResource)
      SELECT I.ResourceTypeId, I.ResourceSurrogateId, I.RawResource
        FROM Inserted I
        WHERE I.RawResource IS NOT NULL
          AND NOT EXISTS
          (
              SELECT 1
                FROM dbo.RawResources R
                WHERE R.ResourceTypeId = I.ResourceTypeId
                  AND R.ResourceSurrogateId = I.ResourceSurrogateId
          )
  END

  IF NOT UPDATE(IsHistory)
    RAISERROR('Generic updates are not supported via Resource view', 18, 127)

  DELETE FROM A
    FROM dbo.CurrentResources A
    WHERE EXISTS (SELECT * FROM Inserted B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId AND B.IsHistory = 1)

  INSERT INTO dbo.HistoryResources (ResourceTypeId, ResourceSurrogateId, ResourceIdInt, Version, IsDeleted, RequestMethod, IsRawResourceMetaSet, SearchParamHash, TransactionId, HistoryTransactionId, OffsetInFile)
    SELECT ResourceTypeId, ResourceSurrogateId, ResourceIdInt, Version, IsDeleted, RequestMethod, IsRawResourceMetaSet, SearchParamHash, TransactionId, HistoryTransactionId, OffsetInFile
      FROM Inserted
      WHERE IsHistory = 1
END
GO
CREATE TRIGGER dbo.ResourceDel ON dbo.Resource INSTEAD OF DELETE
AS
BEGIN
  DELETE FROM A
    FROM dbo.CurrentResources A
    WHERE EXISTS (SELECT * FROM Deleted B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId AND B.IsHistory = 0)

  DELETE FROM A
    FROM dbo.HistoryResources A
    WHERE EXISTS (SELECT * FROM Deleted B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId AND B.IsHistory = 1)

  DELETE FROM A
    FROM dbo.RawResources A
    WHERE EXISTS (SELECT * FROM Deleted B WHERE B.ResourceTypeId = A.ResourceTypeId AND B.ResourceSurrogateId = A.ResourceSurrogateId)
END
GO
