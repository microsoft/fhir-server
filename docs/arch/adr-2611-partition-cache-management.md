# ADR 2611: Partition cache management

## Context
- With multi-tenancy (`adr-2610-multitenancy`), one app serves a FHIR service that contains several partitions. Each partition is an independent FHIR server with its own database, addressed as `<base-url>/partition/<partition-name>`.
- The server keeps about 18 caches, listed in [multitenancy-cache-catalogue.md](multitenancy-cache-catalogue.md). Today each one is a singleton or static loaded from the single database, and each class has its own load and refresh logic. This makes it hard to know what is cached, where it is used and how it is refreshed.

## Decision
We will centralize caching in a small set of generic cache classes. Each type of cached data gets its own cache, and each cache holds the data for every partition. Callers ask for the type they need and get the value for the current partition.

1. **Cache classes.**
   - `GlobalCache<T>` (singleton): one value per app. Used for built-in and FHIR service caches (e.g. spec search parameters, roles).
   - `PartitionCache<T>` (singleton): one value per partition, keyed by partition ID. Used for partition caches (e.g. custom search parameters, SQL ID maps).
   - `ScopedCache<T>` (scoped): a view of `PartitionCache<T>` for the current request's partition. Most callers inject this.
   - Each cache type subclasses `GlobalCache<T>` or `PartitionCache<T>` and implements only how to load its data. The concrete classes are the DI service types; no separate interfaces.
2. **Placement.** The generic classes live in `Microsoft.Health.Fhir.Core`. An abstract `SqlPartitionCache<T>` in `Microsoft.Health.Fhir.SqlServer` holds the common "connect to this partition's database" code for SQL-loaded caches (SQL ID maps, custom query procedures, SQL statistics, `dbo.Parameters` values). Like the rest of partition routing, it uses the one connection string, with `SqlServer:MaxPoolSize` applied as `SqlRetryService` does, so all partitions share one connection pool with the rest of the server, and qualifies object names with the partition's database through `SqlObjectNameFormatter` (e.g. `[FhirDB_A].dbo.Parameters`). It also runs the query and disposes the connection itself, so each cache supplies only its SQL and how to read a row.
3. **Sync and async access.** Caches expose `Get()` and `GetAsync()`, sharing one loader, `GetRemoteDataAsync(partition, bool async, CancellationToken)`, as in the Azure SDK: `async: false` uses synchronous SQL calls, so `Get()` never blocks on a task (`.Result`, `.GetAwaiter().GetResult()`); a loader that awaits anyway fails fast instead of blocking. Values are keyed by partition ID, but the loader receives the partition already resolved for the request (`ScopedCache<T>` passes `RequestContext.Partition`), so it isn't looked up again; `null` is the unpartitioned value. `SqlPartitionCache<T>` gets the database from the partition through the same helper request routing uses. Existing synchronous callers keep using `Get()`, so we don't make code async where it has no need to be. A cache may offer only `GetAsync()`.
   - Where an operation already runs async (search, merge), it can `await` the value once and pass it into synchronous code, such as the SQL query generator context and the TVP row generators.
   - System and quantity code IDs are get-or-insert on a miss. They are resolved with `GetAsync()` before TVP rows are generated, so row generation only reads memory.
   - Sync `Get()` suits the heavily used caches (search parameters, built-in reference data, schema version, profile validator, search helper lookups): they are read deep inside synchronous code and are preloaded or refreshed in the background, so a read never needs to fetch. The catalogue's "Sync or async access" section lists the access style per cache.
4. **Preload.** A `CacheInitializer` hosted service loads every cache for every partition at startup. For each partition it creates a DI scope, sets that partition on the scope's request context (a `FhirRequestContext` with `IsBackgroundTask = true`), and calls `GetAsync()` on each `ScopedCache<T>`. The caches are listed explicitly, so no common cache interface is needed; a cache missing from the list loads on its first `Get()`. The list is built by registration: `services.AddPartitionCache<TCache, T>()` or `services.AddGlobalCache<TCache, T>()` registers a cache and adds it to the list, since Core can't name the SQL cache types. Global caches are registered and injected as their concrete class, so their value types needn't be unique. Built-in and FHIR service caches are loaded once with `GlobalCache<T>.GetAsync()`, before the partition caches. Preloading starts in the background on `IHostApplicationLifetime.ApplicationStarted`, after every hosted service including schema initialization has started (the server uses the legacy web host, which never calls `IHostedLifecycleService.StartedAsync`). A failed preload is logged and that cache loads on first use. A global cache registered with `required: true` (e.g. roles) is instead loaded while the app starts, before it accepts requests, so invalid data stops startup. Required caches load before schema initialization and outside any partition, so only global caches that don't need the database can be required (enforced at startup). Partition data shouldn't stop the app, since one bad partition would take every partition down; partition caches that must be loaded before use (e.g. search parameters, SQL ID maps) keep today's approach of returning 503 or reporting unhealthy until ready, made per partition when they move over. No eviction for now; an LRU can be added later as an incremental change, since we don't want to keep many partitions loaded permanently.
5. **Dependent caches.** Caches stay separate. A cache that is built from another cache (e.g. SQL ID maps and search helper lookups from search parameters, `/metadata` from search parameters and profiles) takes it as a dependency and listens for its change notifications, similar to `IOptionsMonitor<T>`. Notifications include the partition ID.
6. **Refresh.** Each cache keeps its current refresh behavior and interval, run per partition. A cache can set an expiry, after which the next read reloads it. By default, if a reload fails the previous value is returned and the next read tries again, as custom queries do today, and a first load that fails is not cached. A cache whose data is optional can instead handle the failure in its loader, as `dbo.Parameters` values do today by using defaults until the next reload. A cache whose load is slow, or that must never make a reader wait once loaded, can instead refresh in the background (`refreshInBackground`; used by skewed search parameters, whose load can take seconds, and by identity provider endpoints, signing keys and registry tokens): only the first read waits for a load; after that, reads return the current value while one background load replaces it. A failed load keeps the current value (the type's default if nothing has loaded) and is tried again after 5 minutes, or after the expiry if that is shorter. We can revisit intervals once they live in one place.
7. **Cache key.** Partition caches are keyed by partition ID only. Adding the FHIR service to the key later is a small change.
8. **Background work.** Code that runs outside a request (refresh timers, jobs) either calls `PartitionCache<T>` with a partition (from `IPartitionManager`) or creates a `FhirRequestContext` with `IsBackgroundTask = true` and its `Partition`. Background jobs already create such a context but don't set a partition yet; until they do, they read the unpartitioned value. `ScopedCache<T>` is registered as scoped so it's only used where a request context exists.
9. **Rollout.** One group of caches per PR, as listed in the catalogue's rollout phases (phase 1 is split into 1a and 1b to keep PRs reviewable). Single-partition behavior stays unchanged throughout.

```
Core                                        SqlServer
GlobalCache<T>      (singleton, per app)    SqlPartitionCache<T> : PartitionCache<T>
PartitionCache<T>   (singleton, per partition)   SqlIdMapCache, CustomQueryCache, …
ScopedCache<T>      (scoped, current partition)
CacheInitializer    (preloads all caches for all partitions)
```

Example: `GET <base-url>/partition/b/Patient?name=Smith` → the request context holds partition `b` → `SqlServerSearchService` injects `ScopedCache<SqlIdMaps>` → it returns `SqlIdMapCache`'s value for partition `b`.

## Status
Proposed

## Consequences
### Benefits
- A partition never uses another partition's cached data.
- One mechanism and one place to see what is cached and how it is loaded and refreshed.
- Each cache type stays separate and can be loaded, refreshed and later evicted independently.
- Existing synchronous callers don't need to become async.

### Adverse effects
- Large refactor: search parameters and SQL ID maps are each used in about 30 files. The phased rollout keeps each PR reviewable.
- Memory use grows with the number of partitions while everything is preloaded. Not measured yet.

### Neutral effects
- **One FHIR service per app for now.** Hosting several FHIR services in one app would key caches by FHIR service and partition, and also needs routing, configuration and connections per FHIR service.
- **Depends on PR #6017** (merged) for the partition in the request context (`IFhirRequestContext.Partition`).

## References
- [multitenancy-cache-catalogue.md](multitenancy-cache-catalogue.md)
- `adr-2610-multitenancy` (multi-tenancy design)
- [adr-2603-load-independent-search-param-cache-sync.md](adr-2603-load-independent-search-param-cache-sync.md) (search parameter cache sync across instances, which becomes per partition)
- Azure SDK sync/async pattern: [TaskExtensions.cs](https://github.com/Azure/azure-sdk-for-net/blob/515a1f7193a0f514dd0b4215f6f511977dd987bc/sdk/core/Azure.Core/src/Shared/TaskExtensions.cs#L27)
