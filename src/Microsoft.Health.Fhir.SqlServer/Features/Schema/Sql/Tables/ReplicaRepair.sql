-- Sharded deployments only (ADR 2611). Used in the catalog database: replicated reference resources whose copy on a shard
-- failed to write after the home shard committed. A background worker re-copies the current version from the home shard.
CREATE TABLE dbo.ReplicaRepair
(
    ResourceTypeId              smallint                NOT NULL,
    ResourceId                  varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    ShardId                     smallint                NOT NULL,
    EnqueueDate                 datetime                NOT NULL CONSTRAINT DF_ReplicaRepair_EnqueueDate DEFAULT getUTCdate(),
    Attempts                    int                     NOT NULL CONSTRAINT DF_ReplicaRepair_Attempts DEFAULT 0,
    NextAttemptDate             datetime                NOT NULL CONSTRAINT DF_ReplicaRepair_NextAttemptDate DEFAULT getUTCdate(),
    LastError                   nvarchar(1000)          NULL

    CONSTRAINT PKC_ReplicaRepair PRIMARY KEY CLUSTERED (ResourceTypeId, ResourceId, ShardId)
)

CREATE INDEX IX_NextAttemptDate ON dbo.ReplicaRepair (NextAttemptDate)
GO
