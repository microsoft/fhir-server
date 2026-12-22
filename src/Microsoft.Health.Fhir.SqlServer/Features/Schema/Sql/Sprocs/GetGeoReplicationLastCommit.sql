--DROP PROCEDURE dbo.GetGeoReplicationLastCommit
GO
CREATE PROCEDURE dbo.GetGeoReplicationLastCommit
WITH EXECUTE AS 'dbo' -- required for sys.dm_database_replica_states access
AS
-- Returns one row: LastCommitTime of the local replica. NULL if not geo-replicated.
-- Runs as dbo and is granted to fhir_georeplication_reader: must stay parameterless and read-only.
set nocount on
DECLARE @LastCommitTime datetime2

IF object_id('sys.dm_database_replica_states') IS NOT NULL -- DMV exists only in Azure SQL
  EXECUTE sp_executesql N'SELECT TOP 1 @LastCommitTime = last_commit_time FROM sys.dm_database_replica_states WHERE database_id = db_id() AND is_local = 1 ORDER BY last_commit_time DESC'
                       ,N'@LastCommitTime datetime2 OUT'
                       ,@LastCommitTime = @LastCommitTime OUT

SELECT LastCommitTime = @LastCommitTime
GO
IF DATABASE_PRINCIPAL_ID('fhir_georeplication_reader') IS NULL
  CREATE ROLE fhir_georeplication_reader AUTHORIZATION dbo
GO
GRANT EXECUTE ON dbo.GetGeoReplicationLastCommit TO fhir_georeplication_reader
GO
