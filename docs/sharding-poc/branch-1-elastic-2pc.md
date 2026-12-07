# Branch 1 — Elastic 2PC (Cross-Shard `TransactionScope`)

This branch builds on Branch 0 and adds atomic cross-shard writes using .NET `TransactionScope` (Azure SQL Elastic Transactions / 2PC) so we can measure the real cost of C# distributed transactions across shards.

When `SqlServer:Sharding:Enabled` is `false`, nothing changes. When sharding is enabled, `TransactionMode` defaults to `None` (Branch 0 behavior) so the same binary can run A/B comparisons against `Elastic2PC`.

## In Short

Writes that span more than one shard use Azure SQL's built-in distributed transactions. When a request touches several shards, the app opens one transaction across all of them, writes to each shard, and SQL commits everything together or rolls everything back.

- **Good:** it's simple. Reads don't change at all, and the database guarantees correctness.
- **Bad:** every multi-shard write holds locks on each shard until all of them agree, plus the extra round trips to commit. The more shards a write touches, the slower it gets, so throughput may stop growing as we add shards.
- **What we measure:** `$import` throughput on 1 vs 2 shards, then 4, 8 and 32. If 2 shards don't give close to 2× the throughput of 1, this approach won't scale. Shard writes can run one after another or in parallel; we benchmark both against Branch 0.

Compared with Branch 2 (app-level transactions): Branch 1 keeps reads simple and makes writes pay; Branch 2 keeps writes fast and makes reads pay.

## What Changed

- **`ShardTransactionMode`, `Elastic2PCShardExecutionMode` & `SqlServerShardingConfiguration`** — Adds:
  - `TransactionMode`: `None` (default) or `Elastic2PC`.
  - `Elastic2PCShardExecution`: `Sequential` (default) or `Parallel`.
  - `ElasticTransactionTimeout`: default 5 minutes. Validated against `System.Transactions.TransactionManager.MaximumTimeout` (10-minute .NET default) so misconfigured larger timeouts fail fast instead of being silently capped.
- **`ElasticTransactionShardMergeCoordinator`** — Selected when `Enabled = true` and `TransactionMode = "Elastic2PC"`.
  - Lazily verifies once (and caches) that every shard has the Branch 1 SQL patch applied by checking `dbo.Parameters` (`Id = 'Sharding.Elastic2PCPatch'`, `Number >= 1`) outside any ambient transaction. Throws a clear `InvalidOperationException` naming the missing shard if not patched.
  - Supports both `Sequential` execution and `Parallel` execution (via `Transaction.Current.DependentClone(DependentCloneOption.BlockCommitUntilComplete)` per shard task).
  - Runs registered abort cleanups *after* `TransactionScope.Dispose()` completes when a 2PC aborts.
- **`ShardSqlClientFactory` & `SqlRetryService`** — Ensures shard connections open with `Enlist=true`, disables inner SQL retries and read-replica routing while an ambient `TransactionScope` is active, and suppresses the ambient scope in `TryLogEvent` so logging to the Control DB never enlists it in a shard 2PC transaction.
- **`SqlServerFhirDataStore` & `SqlStoreClient`** —
  - Runs `MergeResourcesBeginTransaction` *outside* the ambient `TransactionScope` (`TransactionScopeOption.Suppress`) so the `dbo.Transactions` row (`IsCompleted = 0`) commits immediately and `MergeResourcesAdvanceTransactionVisibility` cannot skip past it under RCSI.
  - Registers an abort cleanup callback on `ShardMergeContext` so if the 2PC aborts, every shard that allocated a transaction has `MergeResourcesCommitTransaction` called with `@FailureReason` outside the scope right away instead of stalling the visibility watermark until watchdog timeout.
  - Reuses the same shard connection pool key (`Application Name=MergeResources`) for reads, merge, and commit inside a `TransactionScope`, skips the background heartbeat (whose separate connection would block on the `dbo.Transactions` X-lock held until 2PC commit), fails fast on 50409/50424 inside an enlisted shard, and runs the outer `$import` batch retry *only* when `TransactionMode` is `Elastic2PC` (never in `None`).
- **Patch-only SQL updates (main V122 schema untouched)** — The shared schema under `src/Microsoft.Health.Fhir.SqlServer/Features/Schema/` is unchanged so non-sharded customers and schema upgrade tests are unaffected. Only shard databases apply `docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql`, which updates 4 sprocs (`MergeResources`, `MergeResourcesCommitTransaction`, `MergeResourcesAndSearchParams`, `MergeSearchParams`) and upserts the `Sharding.Elastic2PCPatch` marker row in `dbo.Parameters`:
  - `MergeResourcesBeginTransaction` and `MergeResourcesAdvanceTransactionVisibility` do not need patching because neither runs inside a merge `TransactionScope`.
  - `MergeResourcesAndSearchParams` and `MergeSearchParams` keep `SET TRANSACTION ISOLATION LEVEL SERIALIZABLE` unconditional (it is proc-scoped in SQL Server) so range locks for 50001/50002 checks stay intact; only `BEGIN`/`COMMIT`/`ROLLBACK` and CATCH `LogEvent` are guarded by initial `@@trancount`.
  - Patched shards skip `dbo.LogEvent` inside `CATCH` when `@@trancount > 0` (to avoid `LogEvent`'s internal `ROLLBACK TRANSACTION`), so errors inside enlisted 2PC calls are logged by the app rather than `dbo.EventLog`. Non-sharded databases are unaffected.

## How 2PC Behaves

- **Single-shard batch (1 touched shard):** Skips `TransactionScope` completely (`EnlistInAmbientTransaction = false`). Runs as a normal local SQL transaction with zero 2PC overhead.
- **Multi-shard batch (`Sequential`, default):** Opens one `TransactionScope` (`Required`, `ReadCommitted`, `AsyncFlowEnabled`) and runs touched shards one by one in ascending shard-ID order. Total write latency is roughly the sum of all touched shards plus DTC/Elastic promotion and 2PC prepare/commit round-trips, and earlier shards hold their row/index and `dbo.Transactions` locks until the last shard finishes and 2PC commits.
- **Multi-shard batch (`Parallel`):** Opens the root `TransactionScope` and runs each touched shard concurrently on its own `DependentTransaction` (`Transaction.Current.DependentClone(DependentCloneOption.BlockCommitUntilComplete)`), each inside its own `TransactionScope`, completing each clone when done and aborting the root transaction on any failure. This avoids artificial serialization so benchmarks measure intrinsic 2PC overhead rather than sequential client dispatch.
- **Multi-shard batch (failure / conflict):** Any shard error (including SQL 50409/50424) fails fast without inner retries. Disposing the `TransactionScope` rolls back every shard, then the coordinator marks every allocated `dbo.Transactions` row failed (`MergeResourcesCommitTransaction` with `@FailureReason`) outside the scope so visibility watermarks keep moving. For `MergeAsync`, a 50409 returns HTTP 409 (`ResourceConflictException`). For `$import`, the whole batch retries outside the scope in a fresh `TransactionScope` (only in `Elastic2PC` mode).
- **Transaction bundles:**
  - **Multi-shard parallel transaction bundles (`x-bundle-processing-logic: parallel`):** Allowed in `Elastic2PC` mode and executed atomically inside the ambient `TransactionScope`. If any shard fails or hits a validation error (for example, ETag conflict or `AllowCreate = false`), the entire 2PC scope rolls back across all touched shards and every allocated `dbo.Transactions` row is marked failed outside the scope.
  - **Mixing `SearchParameter` (Control DB) and shard resources:** Still rejected with 400 before writing anything. `SearchParameter` resources are pinned to the Control DB, which is not patched with the Branch 1 SQL script or enlisted in the shard 2PC scope.
  - **Sequential transaction bundles (`x-bundle-processing-logic: sequential`):** Still rejected with 400 if any entry targets a shard, because sequential bundles bind a single `SqlTransaction` to the Control DB connection.
  - **`TransactionMode = "None"`:** Keeps Branch 0's single-database transaction rule unchanged.

## What to Benchmark

Following Sergey's guidance, test `$import` throughput scaling on the standard hospital dataset starting with **1 shard vs 2 shards first** before scaling out to 4 → 32 shards (if 1 → 2 shards isn't close to ~2×, higher shard counts will only get worse).

Compare all three configurations on the same build:
1. Branch 0 baseline: `TransactionMode = "None"`
2. Branch 1 sequential: `TransactionMode = "Elastic2PC"`, `Elastic2PCShardExecution = "Sequential"`
3. Branch 1 parallel: `TransactionMode = "Elastic2PC"`, `Elastic2PCShardExecution = "Parallel"`

Track:
- Sustained `$import` throughput (resources/sec) at 1, 2, 4, ... shards
- Batch write latency (p50 / p95 / p99) and time spent in `TransactionScope.Dispose()` (prepare/commit)
- SQL lock wait time / `dbo.Transactions` watermark lag
- 2PC abort, timeout, and 50409 conflict/retry rates

## Setup (SQL Patch + Config)

1. Apply the idempotent V122 patch to every shard database after schema initialization:

   ```powershell
   sqlcmd -S myserver.database.windows.net -d shard_000 -G -i docs/sharding-poc/sql/branch-1-elastic-2pc-patch.sql
   ```

   Repeat for each shard (`shard_001`, ..., `shard_NNN`). On the first multi-shard Elastic 2PC write, the app verifies the `Sharding.Elastic2PCPatch` marker across all shards and fails fast if any shard was missed.

2. Partition `dbo.ResourceSurrogateIdUniquifierSequence` per shard using the `ALTER SEQUENCE` slice documented in `docs/sharding-poc/branch-0-base.md` (this applies to Elastic 2PC too, since each shard still allocates its own surrogate IDs and transaction IDs locally).

3. Turn on `Elastic2PC` in configuration (set `TransactionMode` to `"None"` to run Branch 0 baseline on the same build):

   ```json
   {
     "SqlServer": {
       "ConnectionString": "Server=myserver.database.windows.net;Database=fhir_ctrl;Authentication=Active Directory Managed Identity;Encrypt=True;",
       "Sharding": {
         "Enabled": true,
         "ShardCount": 2,
         "TransactionMode": "Elastic2PC",
         "Elastic2PCShardExecution": "Sequential",
         "ElasticTransactionTimeout": "00:05:00",
         "ShardConnectionStringTemplate": "Server=myserver.database.windows.net;Database=shard_{0:D3};Authentication=Active Directory Managed Identity;Encrypt=True;"
       }
     }
   }
   ```

## Not Included Here

- Application-level cross-shard transactions / saga compensation (Branch 2).
- Schema version bump past V122 (use the shard-only patch script on V122 shards).
- Live Azure SQL integration tests (automated tests in this branch are mock-based xUnit unit tests covering coordinator wiring, `DependentClone` concurrency, patch-marker verification, Begin-outside-scope + abort cleanup, outer retry gating, and timeout validation).
