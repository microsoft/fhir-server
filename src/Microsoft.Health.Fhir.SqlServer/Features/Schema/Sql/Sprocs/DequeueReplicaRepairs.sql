--DROP PROCEDURE dbo.DequeueReplicaRepairs
GO
CREATE PROCEDURE dbo.DequeueReplicaRepairs @Count int = 100, @LeaseSeconds int = 60
AS
-- Sharded deployments only (ADR 2611). Leases up to @Count due entries: increments Attempts and pushes NextAttemptDate out with
-- exponential backoff (capped at one hour), so concurrent workers do not pick the same entries. Callers delete entries they repair.
set nocount on
DECLARE @Now datetime = getUTCdate()

UPDATE TOP (@Count) dbo.ReplicaRepair WITH (READPAST, UPDLOCK, ROWLOCK)
  SET Attempts = Attempts + 1
     ,NextAttemptDate = dateadd(second, CASE WHEN Attempts >= 6 THEN 3600 ELSE @LeaseSeconds * power(2, Attempts) END, @Now)
  OUTPUT inserted.ResourceTypeId, inserted.ResourceId, inserted.ShardId, inserted.Attempts, inserted.EnqueueDate
  WHERE NextAttemptDate <= @Now
GO
