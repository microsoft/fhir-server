--DROP PROCEDURE dbo.DeleteReplicaRepair
GO
CREATE PROCEDURE dbo.DeleteReplicaRepair @ResourceTypeId smallint, @ResourceId varchar(128), @ShardId smallint
AS
set nocount on
DELETE FROM dbo.ReplicaRepair WHERE ResourceTypeId = @ResourceTypeId AND ResourceId = @ResourceId AND ShardId = @ShardId
GO
