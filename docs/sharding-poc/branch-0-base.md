# Branch 0 — Sharding Base (No Cross-Shard Transactions)

This branch adds basic SQL sharding so we can measure raw throughput scaling (1 to 32 shards) before adding any cross-shard transaction overhead. When `SqlServer:Sharding:Enabled` is `false` (default), nothing changes.

## What Changed

All new code is in `src/Microsoft.Health.Fhir.SqlServer/Features/Storage/Sharding/`:

- **`SqlServerShardingConfiguration`** — Reads `SqlServer:Sharding` (`Enabled`, `ShardCount`, and either `ShardConnectionStrings` or a `ShardConnectionStringTemplate`).
- **`Sha256ShardRouter`** — Maps each resource to a shard using `SHA256(ResourceId) % ShardCount`, so the same resource always lands on the same shard across restarts and instances. The routing key is the `ResourceId` only (not the resource type). Never change the key, the hash, or `ShardCount` after data is written: existing resources would be looked up on the wrong shard.
- **`ShardSqlClientFactory`** — Creates and caches a `SqlStoreClient` and retry service per shard, reusing the auth/timeout settings from `SqlServer`.
- **`IShardedMergeCoordinator`** — Hook that decides how a multi-shard write runs. Here (`ParallelIndependentShardMergeCoordinator`), each touched shard runs its own local write in parallel with no cross-shard transaction. Branches 1 and 2 swap in their own coordinator here.
- **`SqlServerFhirDataStore`** — Splits `$import` and `Merge` batches by shard and routes point reads (`GetAsync`) and `HardDeleteAsync` to the owning shard.

## How It Works

- **One Control DB (`SqlServer:ConnectionString`):** Keeps `dbo.JobQueue`, `dbo.Parameters`, and lookup tables (`ResourceType`, `SearchParam`, `System`, `QuantityCode`) in one place so every app instance shares the same `$import` queue and ID mappings.
- **Shard DBs:** Each shard stores its own resources and search parameters. Every `$import` batch is split by `ResourceId` and written to the touched shards in parallel.
- **`SearchParameter` resources stay on the Control DB.** Writes, reads, and hard deletes of `SearchParameter` resources (and their status rows) always use the Control DB. This keeps them next to the search parameter status table, the `JobQueue` reindex checks, and the startup search, which only reads the Control DB.

## Transactions

There is no cross-database transaction in this branch, so a transaction bundle is accepted only if all its entries go to one database:

- **One shard (or only `SearchParameter` resources):** The bundle runs as a normal single-database transaction, so it is still all-or-nothing.
- **More than one database:** The bundle is rejected with 400 before anything is written.
- **Sequential transaction bundles** use a transaction that is tied to the Control DB connection, so they are rejected with 400 if any entry goes to a shard. Send transaction bundles with the header `x-bundle-processing-logic: parallel` (the default in `appsettings.json` is sequential).

## Partial Failures

Shards in a multi-shard write commit on their own. If one shard fails, the other shards stop retrying, but shards that already committed stay committed:

- **Batch bundles:** Committed entries come back as successes. Entries on the failed shard come back as errors.
- **Other writes (including `$import`):** The original error is thrown, and the committed and failed shards are logged. Rerunning a failed `$import` reports the already committed resources as duplicates, the same as when an earlier import batch fails today.

## Shard Provisioning: Surrogate IDs

Surrogate IDs and transaction IDs come from `milliseconds * 80000 + value from dbo.ResourceSurrogateIdUniquifierSequence`. Each database has its own sequence, so two shards can hand out the same IDs. Using a different start or step per shard does not help, because each write takes a contiguous range of values.

To avoid this, give each shard its own slice of the 0..79999 range. With `N` shards, run this on shard `k` (0-based), where `size = 80000 / N`, `lo = k * size`, and `hi = lo + size - 1`:

```sql
ALTER SEQUENCE dbo.ResourceSurrogateIdUniquifierSequence RESTART WITH <lo> MINVALUE <lo> MAXVALUE <hi>
```

- A single write (and the `$import` transaction size) must be at most `size` resources (2,500 with 32 shards).
- Run it again after any schema upgrade that recreates the sequence.
- Without it, IDs can repeat across shards. This breaks anything that treats surrogate IDs as unique across the server, such as continuation tokens, `$export` surrogate ID ranges, and merging results from several shards.

## Config Example

```json
{
  "SqlServer": {
    "ConnectionString": "Server=myserver.database.windows.net;Database=fhir_ctrl;Authentication=Active Directory Managed Identity;Encrypt=True;",
    "Sharding": {
      "Enabled": true,
      "ShardCount": 2,
      "ShardConnectionStringTemplate": "Server=myserver.database.windows.net;Database=shard_{0:D3};Authentication=Active Directory Managed Identity;Encrypt=True;"
    }
  }
}
```

Use `ShardConnectionStrings` instead if each shard lives on a different server. All shards must already have the FHIR schema (V122) applied.

## Not Supported / Known Limitations

Everything below still runs only against the Control DB, so it does not see resources stored on shards. These features do not fail with an error; they return incomplete results. Use this branch for write and point-read throughput tests only.

- Cross-shard transactions (Branch 1 tests Elastic 2PC; Branch 2 tests app-level transactions). See [Transactions](#transactions).
- Search, `_include`/`_revinclude`, compartment search, and `$everything`.
- Conditional create, update, and delete. The existence check searches the Control DB only, so a conditional create can add a duplicate.
- `_history`, the change feed, `$export`, `$reindex`, and bulk delete/update.
- Background watchdogs. In particular, the transaction watchdog only rolls forward or cleans up writes on the Control DB, so an unfinished write on a shard is not repaired.
- Surrogate ID collisions across shards unless the sequence slices above are set up.
- Auto-creating shard schemas or changing `ShardCount` on existing data.
