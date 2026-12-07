# Branch 0 — Sharding Base (No Cross-Shard Transactions)

This is the baseline for Sharding POC #3 (transactions). Writes are split across shards and each shard commits on its own, with no cross-shard transaction. We use it to measure raw write throughput from 1 to 32 shards before Branch 1 (Elastic 2PC) and Branch 2 (app-level transactions) add their transaction overhead. When `SqlServer:Sharding:Enabled` is `false` (default), nothing changes.

## How It Works

- **Control DB + shard DBs:** The Control DB (`SqlServer:ConnectionString`) holds the job queue, parameters and lookup tables. Resources are routed to a shard by `SHA256(ResourceId) % ShardCount`.
- **`SearchParameter` resources stay on the Control DB**, so a bundle that mixes them with other resources touches more than one database.
- **`IShardedMergeCoordinator`** decides how a multi-shard write runs. Here (`ParallelIndependentShardMergeCoordinator`) each touched shard runs its own local write in parallel. Branches 1 and 2 plug in their own coordinator.

## Transactions

There is no cross-database transaction in this branch, so a transaction bundle is accepted only if all its entries go to one database:

- **One shard (or only `SearchParameter` resources):** The bundle runs as a normal single-database transaction, so it is still all-or-nothing.
- **More than one database:** The bundle is rejected with 400 before anything is written.
- **Sequential transaction bundles** use a transaction that is tied to the Control DB connection, so they are rejected with 400 if any entry goes to a shard. Send transaction bundles with the header `x-bundle-processing-logic: parallel` (the default in `appsettings.json` is sequential).

## Partial Failures

Shards in a multi-shard write commit on their own. If one shard fails, the other shards stop retrying, but shards that already committed stay committed:

- **Batch bundles:** Committed entries come back as successes. Entries on the failed shard come back as errors.
- **Other writes (including `$import`):** The original error is thrown, and the committed and failed shards are logged. Rerunning a failed `$import` reports the already committed resources as duplicates, the same as when an earlier import batch fails today.

## Transaction and Surrogate IDs

Transaction IDs and surrogate IDs come from `milliseconds * 80000 + value from dbo.ResourceSurrogateIdUniquifierSequence`. Each database has its own sequence, so two shards can hand out the same IDs. Using a different start or step per shard does not help, because each write takes a contiguous range of values.

To avoid this, give each shard its own slice of the 0..79999 range. With `N` shards, run this on shard `k` (0-based), where `size = 80000 / N`, `lo = k * size`, and `hi = lo + size - 1`:

```sql
ALTER SEQUENCE dbo.ResourceSurrogateIdUniquifierSequence RESTART WITH <lo> MINVALUE <lo> MAXVALUE <hi>
```

- A single write (and the `$import` transaction size) must be at most `size` resources (2,500 with 32 shards).
- Run it again after any schema upgrade that recreates the sequence.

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

All shards must already have the FHIR schema (V122) applied.

## Transaction Limitations

- No cross-shard transactions (Branch 1 tests Elastic 2PC; Branch 2 tests app-level transactions). See [Transactions](#transactions).
- The transaction watchdog only rolls forward or cleans up writes on the Control DB, so an unfinished write on a shard is not repaired.
