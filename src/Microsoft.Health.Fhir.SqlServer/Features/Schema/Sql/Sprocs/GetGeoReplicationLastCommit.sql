/*************************************************************
    Stored procedures - GetGeoReplicationLastCommit
**************************************************************/
--
-- STORED PROCEDURE
--     GetGeoReplicationLastCommit
--
-- DESCRIPTION
--     Returns the last commit time of the current database replica from sys.dm_database_replica_states.
--     On an Azure SQL geo-secondary this is the primary commit time of the last transaction redone
--     on the secondary, i.e. the point in time the secondary is synchronized to.
--     Executes as owner so callers only need EXECUTE (via role fhir_georeplication_reader)
--     and not VIEW DATABASE STATE.
--
-- PARAMETERS
--     None
--
-- RETURN VALUE
--     Always one row with one column:
--     - LastCommitTime (datetime2, UTC): NULL when no replica state is available
--       (e.g. on SQL Server, where sys.dm_database_replica_states does not exist).
--
CREATE OR ALTER PROCEDURE dbo.GetGeoReplicationLastCommit
WITH EXECUTE AS 'dbo' -- required for sys.dm_database_replica_states access
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @LastCommitTime datetime2;

    -- The DMV exists only in Azure SQL Database / Managed Instance, so reference it via dynamic SQL.
    IF object_id('sys.dm_database_replica_states') IS NOT NULL
        EXECUTE sp_executesql N'
SELECT TOP 1 @LastCommitTime = convert(datetime2, last_commit_time)
  FROM sys.dm_database_replica_states
  WHERE database_id = DB_ID()
    AND is_local = 1
  ORDER BY last_commit_time DESC',
            N'@LastCommitTime datetime2 OUT',
            @LastCommitTime = @LastCommitTime OUT;

    SELECT LastCommitTime = @LastCommitTime;
END
GO
IF DATABASE_PRINCIPAL_ID(N'fhir_georeplication_reader') IS NULL
  CREATE ROLE fhir_georeplication_reader
GO
GRANT EXECUTE ON dbo.GetGeoReplicationLastCommit TO fhir_georeplication_reader
GO
