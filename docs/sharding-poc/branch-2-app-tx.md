# Branch 2 — App-Level Cross-Shard Transactions

## In Short

No distributed transaction. The Control DB gives each multi-shard write a global ID, each shard writes its part on its own, and the Control DB then marks the write as committed. Reads only show data from writes that are fully committed. They use a "visibility boundary": everything at or below the boundary is visible, and anything above it is still in flight.

- **Writes:** fast and independent, with no locks held across shards, so throughput should grow with the number of shards. If a write fails partway, a cleanup step removes what was already written.
- **Reads:** this is where the cost moves. A resource can briefly have two "current" versions, so every search has to remove duplicates and keep the latest version. That makes "give me the first 10" harder, because the database can't just take the first 10 rows.
- **What we measure:** write throughput as shards scale up, plus how much slower searches get on large data because of the duplicate removal. A faster search variant sits behind a switch so the two can be compared.

Compared with Branch 1 (Elastic 2PC): Branch 1 keeps reads simple and makes writes pay; Branch 2 keeps writes fast and makes reads pay.

## Details

This branch tests application-level cross-shard transactions on top of Branch 0's sharding base, following Sergey Galuzo's Dec 4 design model:

- **Writes** allocate one global `TransactionId` in the Control DB (using the same `datediff_big(ms, '0001-01-01', utc) * 80000 + uniquifier` scheme as `MergeResourcesBeginTransaction`), write all touched shards in parallel with no distributed SQL locks, mark the transaction `Committed` or `Aborted`, and then finalize each shard to clean up old versions or compensate failed writes.
- **Reads and searches** filter `dbo.Resource.TransactionId` against a single scalar visibility watermark (`BoundaryTransactionId`), and current-resource searches deduplicate overlapping `IsHistory = 0` rows with `ROW_NUMBER() OVER (PARTITION BY ResourceTypeId, ResourceId ORDER BY ResourceSurrogateId DESC) = 1`.
- **Main schema untouched:** All SQL changes live only in the standalone patch script (`docs/sharding-poc/sql/branch-2-app-tx-patch.sql`), verified via `dbo.Parameters` markers. Single-DB / non-AppLevelTx deployments keep calling the original V122 stored procedures and generate byte-identical search SQL.

## What Changed

### 1. Control DB Global Transaction Store & Visibility Watermark
In `src/Microsoft.Health.Fhir.SqlServer/Features/Storage/Sharding/`:
- **`SqlGlobalTransactionStore`** (`IGlobalTransactionStore`) — Calls Control DB sprocs:
  - `dbo.BeginGlobalTransaction`: allocates a global `TransactionId` (`datediff_big(ms)*80000 + sequence`) and inserts the `InProgress` row atomically under a shared `sp_getapplock('GlobalTxBoundary')` so the visibility watermark can never skip an allocating transaction.
  - `dbo.RenewGlobalTransactionLease`: heartbeat that extends `LeaseExpiresUtc` during long writes.
  - `dbo.CompleteGlobalTransaction`: transitions `InProgress -> Committed (1)` or `Aborted (2)`, checking `@@ROWCOUNT` so a commit after lease expiry fails loudly instead of succeeding silently.
  - `dbo.GetGlobalTransactionVisibility`: takes an exclusive `sp_getapplock('GlobalTxBoundary')`, expires stale leases (`InProgress -> Aborted`), and returns one scalar: `BoundaryTransactionId = ISNULL(MIN(TransactionId WHERE State IN (0, 2)) - 1, 9223372036854775807)`. No aborted-ID list is ever sent to SQL search queries.
  - `dbo.GetUnfinalizedGlobalTransactions`, `dbo.MarkGlobalTransactionFinalized`, and `dbo.PurgeFinalizedGlobalTransactions` for crash-recovery sweeping and retention cleanup.
- **`AppLevelTxPatchVerifier`** (`IAppLevelTxPatchVerifier`) — Checks `dbo.Parameters` once per DB (cached) for `Sharding.AppLevelTxPatch.Control` / `Sharding.AppLevelTxPatch.Shard` (version >= 2) and fails fast with a clear message if the patch was not applied.
- **`CachedGlobalTransactionVisibilityProvider`** (`IGlobalTransactionVisibilityProvider`) — Caches `BoundaryTransactionId` for `VisibilityBoundaryCacheTtlMs` (default `1000` ms), kicks off best-effort background sweeps of unfinalized transactions when `AppLevelTx` is active, and supports `StaticVisibilityBoundary` for single-shard A/B search benchmarking without Control DB tables.

### 2. Coordinator, Shard Finalization & Crash Recovery
- **`AppLevelTransactionShardMergeCoordinator`** (`IShardedMergeCoordinator`, `IAppLevelTransactionSweeper`) — Active when `Enabled = true` and `TransactionMode = AppLevelTx`:
  1. Verifies Control DB and touched shard patches (cached).
  2. Allocates one global `TransactionId` reserving slots for the total resource count across all touched shards, assigning each shard a disjoint `SurrogateIdOffset` so `ResourceSurrogateId = globalTxId + offset + index` is globally unique and ordered across shards. Because all shard writes get their IDs from this single Control DB allocator, Branch 0's per-shard `ALTER SEQUENCE` surrogate-ID slicing workaround is **unnecessary** when `AppLevelTx` is active.
  3. Starts a background lease-renewal heartbeat (`RenewGlobalTransactionLease`) while shards write in parallel (`Task.WhenAll`, no ambient transaction).
  4. On each shard, `SqlServerFhirDataStore` registers the global `TransactionId` in the shard's `dbo.Transactions` table via `dbo.MergeResourcesBeginExternalTransaction` (so `TransactionWatchdog`, `HistoryTransactionId`, and `GetResourcesByTransactionId` keep working) and calls `dbo.MergeResources` with `@IsAppLevelTx = 1`.
  5. At write time, `MergeResources` does **not** flip the previous `IsHistory = 0` row or delete its search params — the new row coexists as a second `IsHistory = 0` row and is logged in `dbo.GlobalTransactionWrites`.
  6. Once all shards succeed, the coordinator marks the global tx `Committed` in Control DB. If commit fails (e.g., lease expired), it compensates by deleting the written rows on every touched shard.
  7. After commit (when safe) or abort, **`SqlShardTransactionFinalizer`** calls idempotent `dbo.FinalizeGlobalTransaction` on every touched shard:
     - **Commit:** flips older `IsHistory = 0` rows to history (respecting `KeepHistory` and invisible history), deletes their old search params, writes deferred change-capture rows, and clears `GlobalTransactionWrites`.
     - **Abort:** deletes the newly written rows and their search params and marks the shard's `dbo.Transactions` row failed — so aborted writes never lose or hide prior data.
  8. If an app instance crashes before finalizing, the lease expires, `GetGlobalTransactionVisibility` moves it to `Aborted`, and `SweepUnfinalizedTransactionsAsync` (run automatically on visibility refresh) finalizes it across shards and advances the watermark.

- **Multi-shard transaction bundles:** Because `AppLevelTransactionShardMergeCoordinator` exposes `SupportsMultiShardAtomicTransactions = true`, parallel transaction bundles (`x-bundle-processing-logic: parallel`) that span multiple shards are **allowed** in `AppLevelTx` mode (unlike `TransactionMode = None`, which still rejects them with `400`). Transaction bundles that mix Control-DB-pinned `SearchParameter` resources with shard resources, and sequential (enlisted) transactions targeting a shard, still return `400` before any write runs.

### 3. Visibility on Reads & Search Query Rewrites
- **Point reads, vreads, If-Match, and surrogate-range reads:** `SqlServerFhirDataStore` passes `@VisibilityBoundary` to patched `dbo.GetResources` (and `SqlServerSearchService` passes it to patched `dbo.GetResourcesByTypeAndSurrogateIdRange`) **only** when `AppLevelTx` is active. History searches (`_history`) also get the `(TransactionId IS NULL OR TransactionId <= @pN)` filter without `ROW_NUMBER()` dedup.
- **Unfiltered internal paths:** `GetResourceVersionsAsync` (used by bulk import duplicate checking) and `HardDeleteAsync` operate on physical rows and are intentionally not filtered by `VisibilityBoundary`.
- **Search query rewrite (`SqlQueryGenerator.cs`):** Gated by `IsAppLevelTxSearchRewriteEnabled`. When off, generated SQL is byte-identical to Branch 0. When on for current-resource searches, it injects `(r.TransactionId IS NULL OR r.TransactionId <= @pN)`, deduplicates with `ROW_NUMBER() OVER (PARTITION BY ResourceTypeId, ResourceId ORDER BY ResourceSurrogateId DESC) = 1`, filters `IsDeleted = 0` after `RowNum = 1` (so an unfinalized delete cannot resurrect an older row), and defers `TOP (N+1)` until after dedup.
- **Two benchmarkable rewrite modes (`AppLevelTxSearchRewriteMode`):**
  - **`FullDedup` (default — Sergey's baseline):** Carries full projected columns (including `RawResource`) through `ROW_NUMBER()` and defers `TOP` until the outer select. This directly measures the worst-case sort/spill cost Sergey asked to test on large record sets.
  - **`KeyOnlyDedup`:** Runs visibility filtering, `ROW_NUMBER() = 1`, `ORDER BY`, and `TOP (N+1)` over narrow key columns only (`ResourceTypeId, ResourceId, IsDeleted, ResourceSurrogateId` — covered by the patched shard index without touching `RawResource`), then joins `dbo.Resource` once on `(ResourceTypeId, ResourceSurrogateId)` for the surviving `<= N+1` page rows.
  - **Remaining cost (honest note):** Both modes still inspect all matching visible candidates before `TOP (N+1)` because duplicate `IsHistory = 0` rows prevent early `TOP` pushdown without risking under-filled pages. `KeyOnlyDedup` eliminates `RawResource` I/O and sort spill during dedup, but it is still `O(matching candidates)` for wide unselective searches.

## Operational Trade-offs & Limits

- **Read-your-writes & cache TTL:** With the default `VisibilityBoundaryCacheTtlMs = 1000`, a read right after a write may observe a watermark up to 1 second old (returning the previous committed version until the cache refreshes). Set `VisibilityBoundaryCacheTtlMs = 0` for strict read-your-writes at the cost of one Control DB read per search/read.
- **Control DB throughput ceiling (static estimate — unverified on live SQL):** Every coordinated write makes 2 Control DB calls (`BeginGlobalTransaction` + `CompleteGlobalTransaction`) plus 1 finalize call (`MarkGlobalTransactionFinalized`) after shard cleanup. The singleton `GlobalTransactionState` row has been removed, and `BeginGlobalTransaction` uses a shared `sp_getapplock` so concurrent writers do not block each other, while `GetGlobalTransactionVisibility` takes an exclusive `sp_getapplock` at most once per cache TTL per app instance. Exact write-TPS limits depend on Control DB log throughput and network RTT and have not been benchmarked on live Azure SQL Hyperscale yet.
- **Retention:** `PurgeFinalizedGlobalTransactions` deletes `State = 3` rows older than `FinalizedTransactionRetentionMinutes` (default `60` min) during background sweeps so `dbo.GlobalTransactions` does not grow without bound.

## Applying the SQL Patch (V122 Hyperscale DBs)

Run `docs/sharding-poc/sql/branch-2-app-tx-patch.sql` (idempotent; leaves the shipped V122 schema files untouched):

1. **Part 1 → Control DB:** Creates `dbo.GlobalTransactionUniquifierSequence`, `dbo.GlobalTransactions` (with filtered indexes), the 7 Control DB sprocs, and writes `dbo.Parameters` marker `Sharding.AppLevelTxPatch.Control = 2`.
2. **Part 2 → Every Shard DB:** Relaxes `IX_Resource_ResourceTypeId_ResourceId` to non-unique (`INCLUDE (Version, IsDeleted, TransactionId)`), creates `dbo.GlobalTransactionWrites`, adds `dbo.MergeResourcesBeginExternalTransaction` and `dbo.FinalizeGlobalTransaction`, patches `dbo.MergeResources`, `dbo.MergeResourcesAndSearchParams`, `dbo.GetResources`, and `dbo.GetResourcesByTypeAndSurrogateIdRange`, and writes `dbo.Parameters` marker `Sharding.AppLevelTxPatch.Shard = 2`.

## Config Examples

### Multi-shard App-Level Tx (writes + reads + searches)
```json
{
  "SqlServer": {
    "ConnectionString": "Server=myserver.database.windows.net;Database=fhir_ctrl;Authentication=Active Directory Managed Identity;Encrypt=True;",
    "Sharding": {
      "Enabled": true,
      "ShardCount": 4,
      "ShardConnectionStringTemplate": "Server=myserver.database.windows.net;Database=shard_{0:D3};Authentication=Active Directory Managed Identity;Encrypt=True;",
      "TransactionMode": "AppLevelTx",
      "AppLevelTxSearchRewriteMode": "FullDedup",
      "VisibilityBoundaryCacheTtlMs": 1000,
      "GlobalTransactionLeaseSeconds": 300,
      "FinalizedTransactionRetentionMinutes": 60
    }
  }
}
```

### A/B Benchmarking Search Plans on a Single `HS_PRMS_80` Shard
Toggle search rewriting on a single populated shard without setting up Control DB tables:

```json
{
  "SqlServer": {
    "Sharding": {
      "Enabled": false,
      "EnableAppLevelTxSearchRewrite": true,
      "AppLevelTxSearchRewriteMode": "FullDedup",
      "StaticVisibilityBoundary": 9223372036854775807
    }
  }
}
```

Compare `EnableAppLevelTxSearchRewrite: false` (baseline) vs. `true` with `FullDedup` vs. `true` with `KeyOnlyDedup` on the same shard for execution plans, logical reads, memory grants, and latency. Note: setting `EnableAppLevelTxSearchRewrite: true` with `Enabled: false` requires `StaticVisibilityBoundary` (failing fast otherwise so it never calls Control DB sprocs against an unpatched shard).

