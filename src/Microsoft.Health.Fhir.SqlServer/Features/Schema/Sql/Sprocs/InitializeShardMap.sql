--DROP PROCEDURE dbo.InitializeShardMap
GO
CREATE PROCEDURE dbo.InitializeShardMap @BucketCount smallint, @ShardCount smallint
AS
-- Sharded deployments only (ADR 2611). Creates the default contiguous map (shard = bucket * ShardCount / BucketCount) at version 1
-- when the map is empty. Idempotent. Fails if an existing map was created with different counts.
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(100) = 'Buckets='+convert(varchar,@BucketCount)+' Shards='+convert(varchar,@ShardCount)
       ,@st datetime = getUTCdate()
       ,@Rows int = 0
       ,@ExistingBuckets smallint
       ,@ExistingShards smallint

BEGIN TRY
  IF @BucketCount IS NULL OR @BucketCount < 1 OR @ShardCount IS NULL OR @ShardCount < 1 OR @ShardCount > @BucketCount
    THROW 50000, 'Invalid bucket or shard count.', 1;

  BEGIN TRANSACTION

  SELECT @ExistingBuckets = BucketCount, @ExistingShards = ShardCount FROM dbo.ShardMapVersion WITH (UPDLOCK, HOLDLOCK)

  IF @ExistingBuckets IS NULL
  BEGIN
    DELETE FROM dbo.ShardMap;

    WITH Numbers AS (SELECT TOP (@BucketCount) convert(int, row_number() OVER (ORDER BY (SELECT NULL)) - 1) AS Bucket FROM sys.all_columns A CROSS JOIN sys.all_columns B)
    INSERT INTO dbo.ShardMap (Bucket, ShardId)
      SELECT Bucket, convert(smallint, Bucket * @ShardCount / @BucketCount) FROM Numbers
    SET @Rows = @@rowcount

    INSERT INTO dbo.ShardMapVersion (Id, Version, BucketCount, ShardCount) VALUES (1, 1, @BucketCount, @ShardCount)
  END
  ELSE IF @ExistingBuckets <> @BucketCount OR @ExistingShards <> @ShardCount
  BEGIN
    DECLARE @Msg nvarchar(200) = 'Shard map exists with '+convert(varchar,@ExistingBuckets)+' buckets and '+convert(varchar,@ExistingShards)+' shards.';
    THROW 50000, @Msg, 1;
  END

  COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
