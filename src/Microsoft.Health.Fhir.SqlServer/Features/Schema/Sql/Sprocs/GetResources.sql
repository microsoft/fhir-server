--DROP PROCEDURE dbo.GetResources
GO
CREATE PROCEDURE dbo.GetResources @ResourceKeys dbo.ResourceKeyList READONLY
AS
set nocount on
DECLARE @st datetime = getUTCdate()
       ,@SP varchar(100) = 'GetResources'
       ,@InputRows int
       ,@DummyTop bigint = 9223372036854775807
       ,@NotNullVersionExists bit 
       ,@NullVersionExists bit
       ,@MinRT smallint
       ,@MaxRT smallint

SELECT @MinRT = min(ResourceTypeId), @MaxRT = max(ResourceTypeId), @InputRows = count(*), @NotNullVersionExists = max(CASE WHEN Version IS NOT NULL THEN 1 ELSE 0 END), @NullVersionExists = max(CASE WHEN Version IS NULL THEN 1 ELSE 0 END) FROM @ResourceKeys

DECLARE @Mode varchar(100) = 'RT=['+convert(varchar,@MinRT)+','+convert(varchar,@MaxRT)+'] Cnt='+convert(varchar,@InputRows)+' NNVE='+convert(varchar,@NotNullVersionExists)+' NVE='+convert(varchar,@NullVersionExists)

BEGIN TRY
  IF @NotNullVersionExists = 1
    IF @NullVersionExists = 0
      SELECT B.ResourceTypeId
            ,B.ResourceId
            ,ResourceSurrogateId
            ,B.Version
            ,IsDeleted
            ,IsHistory
            ,RawResource
            ,IsRawResourceMetaSet
            ,SearchParamHash
        FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys) A
             JOIN dbo.Resource B WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId_Version) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.Version = A.Version
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
    ELSE
      SELECT *
        FROM (SELECT B.ResourceTypeId
                    ,B.ResourceId
                    ,ResourceSurrogateId
                    ,B.Version
                    ,IsDeleted
                    ,IsHistory
                    ,RawResource
                    ,IsRawResourceMetaSet
                    ,SearchParamHash
                FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys WHERE Version IS NOT NULL) A
                     JOIN dbo.Resource B WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId_Version) ON B.ResourceTypeId = A.ResourceTypeId AND B.ResourceId = A.ResourceId AND B.Version = A.Version
              UNION ALL
              SELECT B.ResourceTypeId
                    ,B.ResourceId
                    ,B.ResourceSurrogateId
                    ,B.Version
                    ,B.IsDeleted
                    ,B.IsHistory
                    ,B.RawResource
                    ,B.IsRawResourceMetaSet
                    ,B.SearchParamHash
                FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys WHERE Version IS NULL) A
                     CROSS APPLY
                     (
                       SELECT TOP 1 R.ResourceTypeId
                                   ,R.ResourceId
                                   ,R.ResourceSurrogateId
                                   ,R.Version
                                   ,R.IsDeleted
                                   ,R.IsHistory
                                   ,R.RawResource
                                   ,R.IsRawResourceMetaSet
                                   ,R.SearchParamHash
                         FROM dbo.Resource R WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId)
                         WHERE R.ResourceTypeId = A.ResourceTypeId
                           AND R.ResourceId = A.ResourceId
                           AND R.IsHistory = 0
                         ORDER BY R.ResourceSurrogateId DESC
                     ) B
             ) A
        OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))
  ELSE
    SELECT B.ResourceTypeId
          ,B.ResourceId
          ,B.ResourceSurrogateId
          ,B.Version
          ,B.IsDeleted
          ,B.IsHistory
          ,B.RawResource
          ,B.IsRawResourceMetaSet
          ,B.SearchParamHash
      FROM (SELECT TOP (@DummyTop) * FROM @ResourceKeys) A
           CROSS APPLY
           (
             SELECT TOP 1 R.ResourceTypeId
                         ,R.ResourceId
                         ,R.ResourceSurrogateId
                         ,R.Version
                         ,R.IsDeleted
                         ,R.IsHistory
                         ,R.RawResource
                         ,R.IsRawResourceMetaSet
                         ,R.SearchParamHash
               FROM dbo.Resource R WITH (INDEX = IX_Resource_ResourceTypeId_ResourceId)
               WHERE R.ResourceTypeId = A.ResourceTypeId
                 AND R.ResourceId = A.ResourceId
                 AND R.IsHistory = 0
               ORDER BY R.ResourceSurrogateId DESC
           ) B
      OPTION (MAXDOP 1, OPTIMIZE FOR (@DummyTop = 1))

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@@rowcount
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error',@Start=@st;
  THROW
END CATCH
GO
--DECLARE @ResourceKeys dbo.ResourceKeyList
--INSERT INTO @ResourceKeys SELECT TOP 1 ResourceTypeId, ResourceId, NULL FROM Resource
--EXECUTE dbo.GetResources @ResourceKeys
