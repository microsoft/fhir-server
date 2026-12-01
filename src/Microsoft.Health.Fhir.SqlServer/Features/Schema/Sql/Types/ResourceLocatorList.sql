--DROP TYPE dbo.ResourceLocatorList
GO
CREATE TYPE dbo.ResourceLocatorList AS TABLE
(
    ResourceTypeId       smallint            NOT NULL
   ,ResourceId           varchar(128)        COLLATE Latin1_General_100_CS_AS NOT NULL
   ,Bucket               smallint            NOT NULL

    PRIMARY KEY (ResourceTypeId, ResourceId)
)
GO
