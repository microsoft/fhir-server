-- Catalog tables for the patient-sharding spike (ADR 2611, section 2). Replace with the core session's DDL when available.

IF OBJECT_ID('dbo.ShardMap') IS NULL
CREATE TABLE dbo.ShardMap
(
    Bucket  smallint NOT NULL,
    ShardId smallint NOT NULL,

    CONSTRAINT PKC_ShardMap PRIMARY KEY CLUSTERED (Bucket)
)

IF OBJECT_ID('dbo.ShardMapVersion') IS NULL
CREATE TABLE dbo.ShardMapVersion
(
    MapVersion  int NOT NULL,
    BucketCount int NOT NULL,

    CONSTRAINT PKC_ShardMapVersion PRIMARY KEY CLUSTERED (MapVersion)
)
