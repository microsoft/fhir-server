-- Sharded deployments only (ADR 2611). Lives on the shard that owns bucket hash('{ResourceType}/{ResourceId}') and records
-- the home bucket of a resource whose placement is not computable from its id (patient compartment members and rule-placed types).
-- Placement is fixed on first write, so rows are inserted once and only removed by hard delete.
CREATE TABLE dbo.ResourceLocator
(
    ResourceTypeId              smallint                NOT NULL,
    ResourceId                  varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    Bucket                      smallint                NOT NULL

    CONSTRAINT PKC_ResourceLocator PRIMARY KEY CLUSTERED (ResourceTypeId, ResourceId) WITH (DATA_COMPRESSION = PAGE)
)
GO
