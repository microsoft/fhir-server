--DROP PROCEDURE dbo.EnqueueReplicaRepair
GO
CREATE PROCEDURE dbo.EnqueueReplicaRepair @ResourceTypeId smallint, @ResourceId varchar(128), @ShardId smallint, @Error nvarchar(1000) = NULL
AS
-- Sharded deployments only (ADR 2611). Records a replica copy that must be re-applied. Re-enqueueing an existing entry makes it due now.
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'RT='+convert(varchar,@ResourceTypeId)+' Shard='+convert(varchar,@ShardId)
       ,@st datetime = getUTCdate()

BEGIN TRY
  UPDATE dbo.ReplicaRepair WITH (UPDLOCK, HOLDLOCK)
    SET NextAttemptDate = getUTCdate()
       ,LastError = isnull(@Error, LastError)
    WHERE ResourceTypeId = @ResourceTypeId AND ResourceId = @ResourceId AND ShardId = @ShardId

  IF @@rowcount = 0
    INSERT INTO dbo.ReplicaRepair (ResourceTypeId, ResourceId, ShardId, LastError) VALUES (@ResourceTypeId, @ResourceId, @ShardId, @Error)

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=1
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  IF error_number() = 2627 RETURN -- a concurrent enqueue of the same entry already recorded it
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
