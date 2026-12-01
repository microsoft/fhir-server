--DROP PROCEDURE dbo.GetShardMap
GO
CREATE PROCEDURE dbo.GetShardMap
AS
-- Sharded deployments only (ADR 2611). First result set: the version row (empty if not initialized). Second: bucket to shard rows.
set nocount on
SELECT Version, BucketCount, ShardCount, LastUpdated FROM dbo.ShardMapVersion
SELECT Bucket, ShardId FROM dbo.ShardMap ORDER BY Bucket
GO
