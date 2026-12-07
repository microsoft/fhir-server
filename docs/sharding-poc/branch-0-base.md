# Branch 0 — Sharding Base (No Cross-Shard Transactions)

This branch adds basic SQL sharding so we can measure raw throughput scaling (1 to 32 shards) before adding any cross-shard transaction overhead. When `SqlServer:Sharding:Enabled` is `false` (default), nothing changes.

## What Changed

All new code is in `src/Microsoft.Health.Fhir.SqlServer/Features/Storage/Sharding/`:

- **`SqlServerShardingConfiguration`** — Reads `SqlServer:Sharding` (`Enabled`, `ShardCount`, and either `ShardConnectionStrings` or a `ShardConnectionStringTemplate`).
- **`Sha256ShardRouter`** — Maps each `ResourceId` to a shard using `SHA256(ResourceId) % ShardCount`, so the same resource always lands on the same shard across restarts and instances.
- **`ShardSqlClientFactory`** — Creates and caches a `SqlStoreClient` and retry service per shard, reusing the auth/timeout settings from `SqlServer`.
- **`IShardedMergeCoordinator`** — Hook that decides how a multi-shard write runs. Here (`ParallelIndependentShardMergeCoordinator`), each touched shard runs its own local write in parallel with no cross-shard transaction. Branches 1 and 2 swap in their own coordinator here.
- **`SqlServerFhirDataStore`** — Splits `$import` and `Merge` batches by shard and routes point reads (`GetAsync`) and `HardDeleteAsync` to the owning shard.

## How It Works

- **One Control DB (`SqlServer:ConnectionString`):** Keeps `dbo.JobQueue`, `dbo.Parameters`, and lookup tables (`ResourceType`, `SearchParam`, `System`, `QuantityCode`) in one place so every app instance shares the same `$import` queue and ID mappings.
- **Shard DBs:** Each shard stores its own resources and search parameters. Every `$import` batch is split by `ResourceId` and written to the touched shards in parallel.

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

## Not Included Here

- Cross-shard transactions (Branch 1 tests Elastic 2PC; Branch 2 tests app-level transactions).
- Cross-shard search, `$export`, `$reindex`, or background watchdogs.
- Auto-creating shard schemas or changing `ShardCount` on existing data.
