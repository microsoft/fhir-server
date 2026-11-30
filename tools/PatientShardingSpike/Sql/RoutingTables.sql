-- Routing tables for the patient-sharding spike (ADR 2611, sections 1 and 2).
-- Isolated here so the core session's DDL can replace it without touching the loader.
-- Shard databases hold ResourceLocator and CompartmentPointer; the catalog holds ShardMap and ShardMapVersion.

IF OBJECT_ID('dbo.ResourceLocator') IS NULL
CREATE TABLE dbo.ResourceLocator
(
    ResourceTypeId smallint     NOT NULL,
    ResourceId     varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL,
    Bucket         smallint     NOT NULL,

    CONSTRAINT PKC_ResourceLocator PRIMARY KEY CLUSTERED (ResourceTypeId, ResourceId) WITH (DATA_COMPRESSION = PAGE)
)

IF OBJECT_ID('dbo.CompartmentPointer') IS NULL
CREATE TABLE dbo.CompartmentPointer
(
    PatientId      varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL,
    ResourceTypeId smallint     NOT NULL,
    ResourceId     varchar(128) COLLATE Latin1_General_100_CS_AS NOT NULL,
    HomeBucket     smallint     NOT NULL,

    CONSTRAINT PKC_CompartmentPointer PRIMARY KEY CLUSTERED (PatientId, ResourceTypeId, ResourceId) WITH (DATA_COMPRESSION = PAGE)
)
