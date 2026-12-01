-- Every table with its total rows and bytes, so unpartitioned overhead (dictionaries, job queue, routing) is visible.
SELECT t.name AS TableName,
       SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END) AS [Rows],
       SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.used_page_count ELSE 0 END) * CAST(8192 AS bigint) AS DataBytes,
       SUM(CASE WHEN ps.index_id > 1 THEN ps.used_page_count ELSE 0 END) * CAST(8192 AS bigint) AS IndexBytes
  FROM sys.dm_db_partition_stats ps
       JOIN sys.tables t ON t.object_id = ps.object_id
 WHERE ps.used_page_count > 0
 GROUP BY t.name
 ORDER BY SUM(ps.used_page_count) DESC
