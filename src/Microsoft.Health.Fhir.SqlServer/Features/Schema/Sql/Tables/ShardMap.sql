-- Sharded deployments only (ADR 2611). Used in the catalog database: maps each placement bucket to the shard that owns it.
CREATE TABLE dbo.ShardMap
(
    Bucket                      smallint                NOT NULL,
    ShardId                     smallint                NOT NULL

    CONSTRAINT PKC_ShardMap PRIMARY KEY CLUSTERED (Bucket)
)
GO
-- Single row. Version increases whenever any bucket is reassigned, so cached maps and continuation tokens can detect staleness.
CREATE TABLE dbo.ShardMapVersion
(
    Id                          tinyint                 NOT NULL CONSTRAINT DF_ShardMapVersion_Id DEFAULT 1,
    Version                     int                     NOT NULL,
    BucketCount                 smallint                NOT NULL,
    ShardCount                  smallint                NOT NULL,
    LastUpdated                 datetime                NOT NULL CONSTRAINT DF_ShardMapVersion_LastUpdated DEFAULT getUTCdate()

    CONSTRAINT PKC_ShardMapVersion PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT CH_ShardMapVersion_Id CHECK (Id = 1)
)
GO
