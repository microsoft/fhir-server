-- Per resource type: current rows and bytes in every table partitioned by ResourceTypeId (Resource and search param tables).
-- PartitionFunction_ResourceTypeId is RANGE RIGHT on 1..150, so partition N holds ResourceTypeId N - 1.
SELECT rt.Name AS ResourceType,
       t.name AS TableName,
       SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END) AS [Rows],
       SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.used_page_count ELSE 0 END) * CAST(8192 AS bigint) AS DataBytes,
       SUM(CASE WHEN ps.index_id > 1 THEN ps.used_page_count ELSE 0 END) * CAST(8192 AS bigint) AS IndexBytes
  FROM sys.dm_db_partition_stats ps
       JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
       JOIN sys.partition_schemes sch ON sch.data_space_id = i.data_space_id AND sch.name = 'PartitionScheme_ResourceTypeId'
       JOIN sys.tables t ON t.object_id = ps.object_id
       JOIN dbo.ResourceType rt ON rt.ResourceTypeId = ps.partition_number - 1
 WHERE ps.used_page_count > 0
 GROUP BY rt.Name, t.name
 ORDER BY rt.Name, t.name
