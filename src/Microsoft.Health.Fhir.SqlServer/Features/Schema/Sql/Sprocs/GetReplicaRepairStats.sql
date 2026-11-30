--DROP PROCEDURE dbo.GetReplicaRepairStats
GO
CREATE PROCEDURE dbo.GetReplicaRepairStats
AS
-- Sharded deployments only (ADR 2611). Backlog size and age of the oldest entry, for replica lag metrics.
set nocount on
SELECT Backlog = count(*)
      ,OldestEnqueueDate = min(EnqueueDate)
      ,MaxAttempts = isnull(max(Attempts), 0)
  FROM dbo.ReplicaRepair
GO
