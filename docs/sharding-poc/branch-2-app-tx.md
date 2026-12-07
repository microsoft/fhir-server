# Branch 2 — App-Level Cross-Shard Transactions

This branch tests application-level cross-shard transactions on top of Branch 0's sharding base. Instead of holding distributed SQL locks (2PC), writes allocate one global `TransactionId` in the Control DB, write to all touched shards in parallel, and become visible together once the Control DB watermark advances. Search queries then filter by that watermark and deduplicate rows with `ROW_NUMBER()`.

When `SqlServer:Sharding:Enabled` is `false` and `EnableAppLevelTxSearchRewrite` is unset (default), single-DB behavior is unchanged.

## What Changed

### 1. Global Transaction Coordinator & Watermark
In `src/Microsoft.Health.Fhir.SqlServer/Features/Storage/Sharding/`:
- **`ShardTransactionMode`** — Adds `None` (Branch 0 default) and `AppLevelTx` (Branch 2).
- **`SqlGlobalTransactionStore`** (`IGlobalTransactionStore`) — Talks to the Control DB (`dbo.BeginGlobalTransaction`, `dbo.CompleteGlobalTransaction`, `dbo.GetGlobalTransactionVisibility`) to allocate monotonic global transaction IDs, mark them committed/aborted, and read the visibility watermark.
- **`CachedGlobalTransactionVisibilityProvider`** (`IGlobalTransactionVisibilityProvider`) — Caches the Control DB visibility snapshot (`BoundaryTransactionId` + aborted tx IDs) for `VisibilityBoundaryCacheTtlMs` (default `1000` ms) so searches don't hit the Control DB on every request. Also supports `StaticVisibilityBoundary` for single-shard A/B testing without the Control DB tables.
- **`AppLevelTransactionShardMergeCoordinator`** — Selected automatically when `Enabled = true` and `TransactionMode = AppLevelTx`. Allocates one global `TransactionId`, runs all touched shard writes in parallel (`Task.WhenAll`, no ambient transaction or 2PC locks), then marks the global transaction `Committed` (or best-effort `Aborted` if any shard fails).
- **`SqlServerFhirDataStore`** — Passes `@ExternalTransactionId` to `dbo.MergeResources` / `dbo.MergeResourcesAndSearchParams` only when a global `TransactionId` is present.

### 2. Relaxed Unique Index & Merge/Read Safety
In `src/Microsoft.Health.Fhir.SqlServer/Features/Schema/Sql/`:
- **`Tables/Resource.sql`** — Relaxes `IX_Resource_ResourceTypeId_ResourceId` (`WHERE IsHistory = 0`) from `UNIQUE NONCLUSTERED` to `NONCLUSTERED`.
- **`Sprocs/MergeResources.sql` & `MergeResourcesAndSearchParams.sql`** — Accept optional `@ExternalTransactionId bigint = NULL` and stamp it on `dbo.Resource.TransactionId` (and `HistoryTransactionId`) while keeping the shard's local `@TransactionId` for surrogate IDs and `dbo.Transactions`. Also handle multiple `IsHistory = 0` rows safely via `OUTER APPLY (SELECT TOP 1 ... ORDER BY ResourceSurrogateId DESC)` and mark all prior `IsHistory = 0` rows as historical on update.
- **`Sprocs/GetResources.sql`** — Picks the latest `IsHistory = 0` row (`ORDER BY ResourceSurrogateId DESC`) with `CROSS APPLY (SELECT TOP 1 ...)` when `Version IS NULL` so point reads never return duplicate keys.

### 3. Search Query Rewrite (SQL Plan Benchmarking)
In `src/Microsoft.Health.Fhir.SqlServer/Features/Search/`:
- **`SqlQueryGenerator.cs`** — When the rewrite is active for current-resource (`IsHistory = 0`) searches:
  - Filters rows by `(r.TransactionId IS NULL OR r.TransactionId <= @pBoundary)` and excludes aborted tx IDs (`NOT IN (...)`).
  - Deduplicates with `ROW_NUMBER() OVER (PARTITION BY ResourceTypeId, ResourceId ORDER BY ResourceSurrogateId DESC) AS RowNum` and `WHERE RowNum = 1`.
  - Defers `TOP (N)` until after `ROW_NUMBER() = 1` (removing early `TOP` pushdown from the `Top` CTE so we can directly measure the SQL plan impact).
  - Applies the same visibility + dedup logic to `CountOnly` queries, while leaving history (`IsHistory = 1`) searches unchanged.
- **`SqlServerSearchService.cs`** — Fetches the cached visibility snapshot when `IsAppLevelTxSearchRewriteEnabled` is true, passes it to `SqlQueryGenerator`, and bypasses `GetResourcesByTokens` so token searches also go through the rewritten SQL plan.

## How Writes, Failures, Reads, and Searches Behave

- **Writes:** One round-trip to Control DB allocates a global `TransactionId` (`State = InProgress`, with a lease). All shards write in parallel with no distributed locks. Once every shard succeeds, Control DB marks it `Committed` and advances `BoundaryTransactionId`.
- **Failures:** If any shard fails, the coordinator marks the global `TransactionId` as `Aborted` (best-effort) and rethrows the original error. If an app instance crashes mid-write, its lease expires (`GlobalTransactionLeaseSeconds`, default `300`s) and `GetGlobalTransactionVisibility` auto-aborts it so the watermark never stalls forever.
- **Reads & Searches:** Readers only see rows with `TransactionId <= BoundaryTransactionId` (or legacy `NULL`) and not in the aborted list, and pick the newest visible row per `(ResourceTypeId, ResourceId)` via `ROW_NUMBER() = 1`. Uncommitted and aborted rows on other shards stay hidden.

## Applying the SQL Patch (V122 Hyperscale DBs)

Run the standalone idempotent patch script in `docs/sharding-poc/sql/branch-2-app-tx-patch.sql`:

1. **Part 1 → Control DB:** Creates `dbo.GlobalTransactionIdSeq`, `dbo.GlobalTransactions`, `dbo.GlobalTransactionState`, and the three sprocs (`BeginGlobalTransaction`, `CompleteGlobalTransaction`, `GetGlobalTransactionVisibility`).
2. **Part 2 → Every Shard DB:** Drops the unique `IX_Resource_ResourceTypeId_ResourceId`, recreates it as non-unique, and updates `dbo.MergeResources`, `dbo.MergeResourcesAndSearchParams`, and `dbo.GetResources`.

(For single-DB testing, you can run both parts on the same database.)

## Config Examples

### Multi-shard App-Level Tx (writes + searches)
```json
{
  "SqlServer": {
    "ConnectionString": "Server=myserver.database.windows.net;Database=fhir_ctrl;Authentication=Active Directory Managed Identity;Encrypt=True;",
    "Sharding": {
      "Enabled": true,
      "ShardCount": 4,
      "ShardConnectionStringTemplate": "Server=myserver.database.windows.net;Database=shard_{0:D3};Authentication=Active Directory Managed Identity;Encrypt=True;",
      "TransactionMode": "AppLevelTx",
      "VisibilityBoundaryCacheTtlMs": 1000,
      "GlobalTransactionLeaseSeconds": 300
    }
  }
}
```

### A/B Benchmarking Search Plans on a Single `HS_PRMS_80` Shard
You can toggle the search rewrite independently on a single already-populated shard — no multi-shard setup or Control DB tables required:

```json
{
  "SqlServer": {
    "Sharding": {
      "Enabled": false,
      "EnableAppLevelTxSearchRewrite": true,
      "StaticVisibilityBoundary": 9223372036854775807
    }
  }
}
```

Flip `EnableAppLevelTxSearchRewrite` between `false` (baseline) and `true` (visibility filter + `ROW_NUMBER()` dedup + deferred `TOP`) against the exact same shard and compare execution plans, logical reads, memory grants, and latency.

## Not Included Here

- Background garbage collection / compaction of aborted rows or old duplicate `IsHistory = 0` rows.
- Cross-shard fan-out search aggregation (this branch measures write throughput and per-shard SQL search plan impact).
- Version-aware point-read visibility filtering inside `GetResources` (POC focuses write coordination and search query plan impact).
