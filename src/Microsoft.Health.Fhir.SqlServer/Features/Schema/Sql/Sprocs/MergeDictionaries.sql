--DROP PROCEDURE dbo.MergeDictionaries
GO
CREATE PROCEDURE dbo.MergeDictionaries @Dictionaries nvarchar(max)
AS
-- Sharded deployments only (ADR 2611). Runs on a shard. Inserts catalog dictionary rows with the catalog's ids and refreshes
-- search parameter status. Fails if a shard row conflicts with the catalog (same name with another id, or the reverse).
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Len='+convert(varchar,len(@Dictionaries))
       ,@st datetime = getUTCdate()
       ,@Rows int = 0
       ,@Conflict nvarchar(300)

BEGIN TRY
  IF isjson(@Dictionaries) <> 1 THROW 50000, 'Dictionaries must be a JSON document.', 1;

  BEGIN TRANSACTION

  EXECUTE sp_getapplock @Resource = 'MergeDictionaries', @LockMode = 'Exclusive', @LockOwner = 'Transaction'

  -- ResourceType
  SELECT @Conflict = 'Dictionary id conflict with catalog: ResourceType '+S.Name
    FROM openjson(@Dictionaries, '$.ResourceType') WITH (Id smallint, Name nvarchar(50)) S
         JOIN dbo.ResourceType T ON (T.Name = S.Name COLLATE Latin1_General_100_CS_AS AND T.ResourceTypeId <> S.Id) OR (T.ResourceTypeId = S.Id AND T.Name <> S.Name COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.ResourceType ON
  INSERT INTO dbo.ResourceType (ResourceTypeId, Name)
    SELECT Id, Name FROM openjson(@Dictionaries, '$.ResourceType') WITH (Id smallint, Name nvarchar(50)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.ResourceType T WHERE T.ResourceTypeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.ResourceType OFF

  -- SearchParam
  SELECT @Conflict = 'Dictionary id conflict with catalog: SearchParam '+S.Uri
    FROM openjson(@Dictionaries, '$.SearchParam') WITH (Id smallint, Uri varchar(128)) S
         JOIN dbo.SearchParam T ON (T.Uri = S.Uri COLLATE Latin1_General_100_CS_AS AND T.SearchParamId <> S.Id) OR (T.SearchParamId = S.Id AND T.Uri <> S.Uri COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  UPDATE T
    SET Status = S.Status, LastUpdated = S.LastUpdated, IsPartiallySupported = S.IsPartiallySupported
    FROM dbo.SearchParam T
         JOIN openjson(@Dictionaries, '$.SearchParam') WITH (Id smallint, Status varchar(20), LastUpdated datetimeoffset(7), IsPartiallySupported bit) S ON S.Id = T.SearchParamId
    WHERE T.Status <> S.Status OR T.LastUpdated <> S.LastUpdated OR T.IsPartiallySupported <> S.IsPartiallySupported
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.SearchParam ON
  INSERT INTO dbo.SearchParam (SearchParamId, Uri, Status, LastUpdated, IsPartiallySupported)
    SELECT Id, Uri, Status, LastUpdated, IsPartiallySupported
      FROM openjson(@Dictionaries, '$.SearchParam') WITH (Id smallint, Uri varchar(128), Status varchar(20), LastUpdated datetimeoffset(7), IsPartiallySupported bit) S
      WHERE NOT EXISTS (SELECT * FROM dbo.SearchParam T WHERE T.SearchParamId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.SearchParam OFF

  -- System
  SELECT @Conflict = 'Dictionary id conflict with catalog: System '+left(S.Value,200)
    FROM openjson(@Dictionaries, '$.System') WITH (Id int, Value nvarchar(256)) S
         JOIN dbo.System T ON (T.Value = S.Value AND T.SystemId <> S.Id) OR (T.SystemId = S.Id AND T.Value <> S.Value)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.System ON
  INSERT INTO dbo.System (SystemId, Value)
    SELECT Id, Value FROM openjson(@Dictionaries, '$.System') WITH (Id int, Value nvarchar(256)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.System T WHERE T.SystemId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.System OFF

  -- QuantityCode
  SELECT @Conflict = 'Dictionary id conflict with catalog: QuantityCode '+left(S.Value,200)
    FROM openjson(@Dictionaries, '$.QuantityCode') WITH (Id int, Value nvarchar(256)) S
         JOIN dbo.QuantityCode T ON (T.Value = S.Value COLLATE Latin1_General_100_CS_AS AND T.QuantityCodeId <> S.Id) OR (T.QuantityCodeId = S.Id AND T.Value <> S.Value COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.QuantityCode ON
  INSERT INTO dbo.QuantityCode (QuantityCodeId, Value)
    SELECT Id, Value FROM openjson(@Dictionaries, '$.QuantityCode') WITH (Id int, Value nvarchar(256)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.QuantityCode T WHERE T.QuantityCodeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.QuantityCode OFF

  -- ClaimType
  SELECT @Conflict = 'Dictionary id conflict with catalog: ClaimType '+S.Name
    FROM openjson(@Dictionaries, '$.ClaimType') WITH (Id tinyint, Name varchar(128)) S
         JOIN dbo.ClaimType T ON (T.Name = S.Name COLLATE Latin1_General_100_CS_AS AND T.ClaimTypeId <> S.Id) OR (T.ClaimTypeId = S.Id AND T.Name <> S.Name COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.ClaimType ON
  INSERT INTO dbo.ClaimType (ClaimTypeId, Name)
    SELECT Id, Name FROM openjson(@Dictionaries, '$.ClaimType') WITH (Id tinyint, Name varchar(128)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.ClaimType T WHERE T.ClaimTypeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.ClaimType OFF

  -- CompartmentType
  SELECT @Conflict = 'Dictionary id conflict with catalog: CompartmentType '+S.Name
    FROM openjson(@Dictionaries, '$.CompartmentType') WITH (Id tinyint, Name varchar(128)) S
         JOIN dbo.CompartmentType T ON (T.Name = S.Name COLLATE Latin1_General_100_CS_AS AND T.CompartmentTypeId <> S.Id) OR (T.CompartmentTypeId = S.Id AND T.Name <> S.Name COLLATE Latin1_General_100_CS_AS)
  IF @Conflict IS NOT NULL THROW 50000, @Conflict, 1;
  SET IDENTITY_INSERT dbo.CompartmentType ON
  INSERT INTO dbo.CompartmentType (CompartmentTypeId, Name)
    SELECT Id, Name FROM openjson(@Dictionaries, '$.CompartmentType') WITH (Id tinyint, Name varchar(128)) S
      WHERE NOT EXISTS (SELECT * FROM dbo.CompartmentType T WHERE T.CompartmentTypeId = S.Id)
  SET @Rows += @@rowcount
  SET IDENTITY_INSERT dbo.CompartmentType OFF

  COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error',@Text=@Conflict;
  THROW
END CATCH
GO
