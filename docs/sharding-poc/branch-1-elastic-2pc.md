# Branch 1 — Elastic 2PC (Cross-Shard `TransactionScope`)

This branch builds on Branch 0 and adds atomic cross-shard writes using .NET `TransactionScope` (Azure SQL Elastic Transactions / 2PC) so we can measure the exact 2PC write penalty.

When `SqlServer:Sharding:Enabled` is `false`, nothing changes. When sharding is enabled, `TransactionMode` defaults to `None` (Branch 0 behavior) so the same binary can run A/B benchmarks against `Elastic2PC`.

## What Changed

- **`ShardTransactionMode` & `SqlServerShardingConfiguration`** — Adds `TransactionMode` (`None` or `Elastic2PC`) and `ElasticTransactionTimeout` (default 5 minutes).
- **`ElasticTransactionShardMergeCoordinator`** — New `IShardedMergeCoordinator` selected when `Enabled = true` and `TransactionMode = "Elastic2PC"`.
- **`ShardSqlClientFactory` & `SqlRetryService`** — Ensures shard connections open with `Enlist=true`, disables inner SQL retries and read-replica routing while an ambient `TransactionScope` is active, and suppresses the ambient scope in `TryLogEvent` so logging to the Control DB never enlists it in a shard 2PC transaction.
- **`SqlServerFhirDataStore` & `SqlStoreClient`** — Reuses the same shard connection pool key (`Application Name=MergeResources`) for reads, begin, merge, and commit inside a `TransactionScope`, skips the background transaction heartbeat and `CATCH` commit call when enlisted, fails fast on 50409/50424 inside an enlisted shard, and retries rolled-back multi-shard `$import` batches outside the scope.
- **SQL stored procedures** — Updated 6 merge sprocs in `src/Microsoft.Health.Fhir.SqlServer/Features/Schema/Sql/Sprocs/` (`MergeResourcesBeginTransaction`, `MergeResources`, `MergeResourcesCommitTransaction`, `MergeResourcesAndSearchParams`, `MergeSearchParams`, `MergeResourcesAdvanceTransactionVisibility`) so they work inside an outer transaction without throwing on `@@trancount > 0` or running `ROLLBACK` / error `dbo.LogEvent` (which rolls back internally) from a `CATCH` block.
- **Standalone V122 SQL patch** — Added `docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql` (`CREATE OR ALTER PROCEDURE`, safe to re-run) to patch existing V122 shards directly without a schema version bump.

## How 2PC Behaves

- **Single-shard batch (1 touched shard):** Skips `TransactionScope` completely (`EnlistInAmbientTransaction = false`). Runs as a normal local SQL transaction with zero 2PC overhead.
- **Multi-shard batch (happy path):** Opens one `TransactionScope` (`Required`, `ReadCommitted`, `AsyncFlowEnabled`) and runs the touched shards sequentially in ascending shard order with `EnlistInAmbientTransaction = true`. Sequential execution avoids `SqlClient` / `System.Transactions` concurrent-enlistment errors on a single `TransactionScope`. Once every shard finishes, `scope.Complete()` triggers the two-phase commit across all touched shards.
- **Multi-shard batch (failure / conflict):** If any shard throws (including SQL 50409/50424), the shard fails fast without inner retries, `scope.Complete()` is skipped, and disposing the `TransactionScope` aborts and rolls back every earlier shard. For `MergeAsync`, a 50409 returns `ResourceConflictException` (HTTP 409) to the caller. For `$import`, the whole batch retries outside the scope in a fresh `TransactionScope`.

## Setup (SQL Patch + Config)

1. Apply the idempotent V122 patch to every shard database after schema initialization:

   ```powershell
   sqlcmd -S myserver.database.windows.net -d shard_000 -G -i docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql
   ```

   Repeat for each shard (`shard_001`, ..., `shard_NNN`).

2. Turn on `Elastic2PC` in configuration (set `TransactionMode` to `"None"` to run Branch 0 baseline on the same build):

   ```json
   {
     "SqlServer": {
       "ConnectionString": "Server=myserver.database.windows.net;Database=fhir_ctrl;Authentication=Active Directory Managed Identity;Encrypt=True;",
       "Sharding": {
         "Enabled": true,
         "ShardCount": 2,
         "TransactionMode": "Elastic2PC",
         "ElasticTransactionTimeout": "00:05:00",
         "ShardConnectionStringTemplate": "Server=myserver.database.windows.net;Database=shard_{0:D3};Authentication=Active Directory Managed Identity;Encrypt=True;"
       }
     }
   }
   ```

## Not Included Here

- Application-level cross-shard transactions / saga compensation (Branch 2).
- Cross-shard search, `$export`, `$reindex`, or multi-shard transaction visibility coordination.
- Schema version bump past V122 (use the patch script for existing V122 shards).
