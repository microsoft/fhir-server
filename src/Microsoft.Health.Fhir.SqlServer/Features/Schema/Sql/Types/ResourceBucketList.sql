--DROP TYPE dbo.ResourceBucketList
GO
CREATE TYPE dbo.ResourceBucketList AS TABLE
(
    ResourceTypeId       smallint            NOT NULL
   ,ResourceSurrogateId  bigint              NOT NULL
   ,BucketId             smallint            NOT NULL

    PRIMARY KEY (ResourceTypeId, ResourceSurrogateId)
)
GO
