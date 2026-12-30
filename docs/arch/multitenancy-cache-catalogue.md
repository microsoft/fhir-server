# FHIR Server Cache Catalogue for Multi-Tenancy

Feature 206292 · US 210971 (catalogue) · US 211098 (cache management) · ADR `adr-2610-multitenancy` · Design: [adr-2611-partition-cache-management.md](adr-2611-partition-cache-management.md)

## Context

- **FHIR service** = the product a customer provisions. One app (one or more instances) serves all of its partitions.
- **Partition** = one independent FHIR server inside a FHIR service, with its own database. Addressed as `<base-url>/partition/<partition-name>/...`.
- Each type of cached data gets its own cache, which holds the data for every partition (`PartitionCache<T>`), or one value per app for shared caches (`GlobalCache<T>`). (Earlier drafts and PR #6017 call partitions "tenants".)
- The generic cache classes live in **Microsoft.Health.Fhir.Core**; SQL-loaded caches build on `SqlPartitionCache<T>` in **Microsoft.Health.Fhir.SqlServer**.
- All code that reads cached data will go through these caches instead of keeping its own copy. Callers move over in phases, one cache type at a time.
- The cache management design is described in [adr-2611-partition-cache-management.md](adr-2611-partition-cache-management.md). This document is the inventory of caches it covers.

**Decisions**
- Only FHIR spec search parameters (`search-parameters.json`) are shared, at built-in level. Microsoft default (`ms-search-parameters.json`) and custom search parameters are per partition, because they can change and need reindex per database.
- Each cache keeps its current refresh behavior and timer, run per partition.
- `dbo.Parameters` values stay per partition.
- The customer-managed key is per FHIR service.
- Every partition's caches stay loaded (no lazy loading or eviction).

**Levels used below**
- **Built-in** – built into the server, so identical for every FHIR service running the same build. One copy per app.
- **FHIR service** – comes from the FHIR service's configuration. One copy per FHIR service (one per app today), shared by all of its partitions.
- **Partition** – comes from one partition's database. One copy per partition.

Built-in and FHIR service caches use `GlobalCache<T>`; partition caches use `PartitionCache<T>`.

## Summary

| # | Cache | What it does | Loaded | Refreshed | Level | Refactor effort | Phase |
|---|---|---|---|---|---|---|---|
| 1 | Spec search parameters | Search parameters defined by the FHIR specification | App startup | Never | Built-in | Medium | 2 |
| 2 | Built-in reference data | Compartments, code system map, compiled FHIRPath, FHIR spec package | Startup or first use | Never (spec package re-read every 4 h) | Built-in | Medium | 2 |
| 3 | App configuration caches | RBAC roles, identity provider endpoints and keys, container registry tokens | Startup | Roles never; endpoints 24 h, signing keys 12 h, registry tokens 30 min | FHIR service | Low | 1 |
| 4 | Customer-managed key health | Whether the customer-managed encryption key is healthy | First health check | Set by the shared package | FHIR service | Low | 1 |
| 5 | Custom and Microsoft default search parameters, and statuses | Search parameters that can change per database, and the status of every parameter | Startup | Every 20 s, and before any SearchParameter write | Partition | High | 2 |
| 6 | SQL ID maps | Maps resource types, search parameters, claim and compartment types to SQL IDs | Startup | On schema upgrade; new search parameter IDs added by #5 | Partition | High | 2 |
| 7 | Code system and unit IDs | Maps token systems and quantity units to SQL IDs | Startup, then on first use of a value | Entries expire after 24 h | Partition | Medium | 2 |
| 8 | Schema version | Decides which SQL features and procedures can be used | Startup | Polled by the shared schema package | Partition | Medium | 2 |
| 9 | Capability statement | Built capability statement used for "is X supported?" checks | First request that needs it | Never | Partition | High | 3 |
| 10 | Metadata document | The finished `/metadata` response returned to clients | First `/metadata` request | Cleared every 4 h or when search parameters or profiles change; rebuilt on next request | Partition | Medium | 3 |
| 11 | Profiles | Customer StructureDefinition, ValueSet and CodeSystem resources for validation | First use | Every 4 h; other instances detect changes within ~5 min | Partition | Medium | 3 |
| 12 | Profile validator | Reused Firely validator wired to the spec package and the partition's profiles | First validation | Every 30 min | Partition | Medium | 3 |
| 13 | Custom query procedures | Hand-tuned stored procedures used for specific searches | First search | Expires after 60 s | Partition | Low | 1 |
| 14 | SQL statistics list | Which SQL statistics already exist, so they aren't created again | Startup or first search | Never; searches add new ones | Partition | Low | 1 |
| 15 | `dbo.Parameters` values | Feature flags and settings ops change in the database | First use | Expires after 10 min | Partition | Low | 1 |
| 16 | Skewed search parameters | Parameters with uneven data, where query plans shouldn't be reused (off by default) | Startup or first search | Every 1 h, in the background | Partition | Low | 1 |
| 17 | Change feed resource type names | Converts resource type IDs to names in the change feed | First change feed read | Never | Partition | Low | 2 |
| 18 | Search helper lookups | Query generator, composite value type and reference targets per search parameter | First use | Never | Partition | Low | 2 |

Refactor effort = how hard it is to move existing callers to read from the new caches.

## Rollout phases

Each phase is one PR. Phases are ordered by dependency, so each PR can merge on its own.

| Phase | Caches | Why together |
|---|---|---|
| 1a | Cache classes + #13 Custom query procedures, #15 `dbo.Parameters` values (search and merge), roles from #3 | Adds `GlobalCache<T>`, `PartitionCache<T>`, `ScopedCache<T>`, `SqlPartitionCache<T>` and the `CacheInitializer`, with at least one real user of each. Low risk; sets the pattern. |
| 1b | Rest of #3 App configuration caches, #14 SQL statistics list, rest of #15, #16 Skewed search parameters | Moves the remaining small, mostly independent caches onto the agreed classes, and adds background refresh for slow loads. #4 is per FHIR service and already correct; it moves once the shared package makes its key check public (see its entry). |
| 2 | #1 Spec search parameters, #2 Built-in reference data (except the FHIR spec package), #5 Custom and Microsoft default search parameters, #6 SQL ID maps, #7 Code system and unit IDs, #8 Schema version, #17 Change feed resource type names, #18 Search helper lookups | Tightly linked: they load together at startup, the search parameter refresh feeds the SQL ID maps, and the helper lookups are built from search parameters. Splits shared spec parameters from per-partition ones. Largest PR; can be split further if needed. #8 depends on the shared-package schema work. |
| 3 | #9 Capability statement, #10 Metadata document, #11 Profiles, #12 Profile validator, FHIR spec package from #2 | Built on top of phase 2: the capability statement and metadata document use search parameters and profiles, and the validator uses profiles and the spec package. |

## Sync or async access

Caches are loaded at startup and refreshed in the background, so most reads are in-memory lookups. Where callers are synchronous, a sync `Get()` avoids making large parts of the code async for no benefit.

| Access | Caches | Why |
|---|---|---|
| Sync `Get()` | #1, #2, #5, #8, #12, #18 | Read deep inside synchronous code: search URL parsing, the search indexer, sorting, the SQL query generator, TVP row generators and the Firely validator (about 25 files read search parameters alone). The data is preloaded or refreshed in the background, so a read never needs to fetch. |
| Async once, then sync | #6, #7 | Read by the synchronous query generator and TVP row generators. The async search and merge methods call `GetAsync()` once and pass the value in; new system and unit IDs are resolved before rows are generated. |
| `GetAsync()` | #3, #4, #9, #10, #11, #13, #14, #15, #16, #17 | Callers are already async (authorization, health checks, `/metadata`, profile resolver, SQL search, merge, SQL retry, change feed). SQL search loads #13, #14 and #16 before it opens its connection and passes the values into the synchronous query generator. |

---

## Built-in caches

### 1. Spec search parameters
- **What it does:** Definitions of the search parameters from the FHIR specification.
- **Loads from:** Embedded `search-parameters.json`.
- **When:** App startup.
- **Refresh:** Never. Spec parameters are treated as always enabled for every partition, so they need no per-partition status or reindex. Today each database also stores a status for every spec parameter (new ones start as `Supported` until reindex); that per-database status stops being used.
- **Used by:** Search, indexing, sorting, capability statement.
- **Code:** `SearchParameterDefinitionManager` (Core).
- **Refactor effort:** Medium – today all search parameters live in the same dictionaries, and statuses are stored on the shared objects. Spec parameters need to be split out.

### 2. Built-in reference data
- **What it does:** Compartment definitions, resource path to code system map, compiled FHIRPath expressions, FHIR spec package used by the validator.
- **Loads from:** Embedded files and compiled code.
- **When:** Startup or first use.
- **Refresh:** Never. The validator's copy of the spec package is re-read every 4 hours.
- **Code:** `CompartmentDefinitionManager` (`compartment.json`), `CodeSystemResolver` (`resourcepath-codesystem-mappings.json`), compiled FHIRPath, `ProfileValidator` (Firely `specification.zip` through `CachedResolver`). Compiled FHIRPath is in `TypedElementSearchIndexer` on this branch; on `main` it has moved to `CompiledFhirPathCache` in the FHIRPath providers (`FirelyFhirPathProvider`, `IgnixaFhirPathProvider`; #5801), a bounded cache (4,096 expressions) keyed by expression text. None of these vary by database; they depend only on the FHIR version.
- **Refactor effort:** Medium – `TypedElementSearchIndexer` and `ProfileValidator` also hold per-partition caches (#18, #12), so the shared parts need to be split out of those classes. Compiled FHIRPath is keyed by expression text, so partitions can share it; their custom expressions share its capacity, so many partitions can cause recompiles but never wrong results.

## FHIR service caches

### 3. App configuration caches
- **What it does:** RBAC roles, identity provider endpoints and signing keys, container registry tokens and templates.
- **Loads from:** App settings (`roles.json`), identity provider, Azure Container Registry.
- **When:** Startup: roles while the app starts; the others are preloaded after it starts.
- **Refresh:** Roles never. Endpoints every 24 hours and registry tokens every 30 minutes, in the background. Signing keys every 12 hours, as IdentityModel's `ConfigurationManager` did.
- **Code:**
  - Roles: `RoleCache : GlobalCache<IReadOnlyDictionary<string, Role>>` (Core), roles keyed by name. Registered as a required cache, so it loads while the app starts and an invalid `roles.json` still stops startup; `RoleBasedFhirAuthorizationService` reads it directly (previously `RoleLoader` copied roles into `AuthorizationConfiguration.Roles`).
  - Identity provider endpoints: `OidcEndpointsCache : GlobalCache<IReadOnlyDictionary<string, OidcEndpoints>>` (Core), the discovery result for the authentication authority and, if set, the SMART authority, falling back to the Entra ID URL pattern. Read by `SecurityProvider` (`/metadata`) and `GetSmartConfigurationHandler`. Replaces `OidcDiscoveryService`, which cached any authority it was asked for.
  - Signing keys: `SigningKeyCache : GlobalCache<IReadOnlyCollection<SecurityKey>>` (Api), loaded with IdentityModel's `OpenIdConnectConfigurationRetriever` from the authentication authority's discovery document and its `jwks_uri`, both required to be HTTPS. Each 12-hour background reload reads the discovery document again, so a moved `jwks_uri` is picked up. Read by `DefaultTokenIntrospectionService`, replacing its own `ConfigurationManager`.
  - Registry tokens: `ContainerRegistryTokenCache` (Core), a token per registry in `ConvertData.ContainerRegistryServers`, used by `$convert-data` (`ContainerRegistryTemplateProvider`) and anonymized export (`AnonymizationConfigurationArtifactProvider`). When a registry's token fails to reload, its previous token is kept while unexpired. A token past its own expiry, or for a registry that isn't configured or has no token, is fetched directly; a fetched token isn't written back, as only the loader updates the cache. If the registry rejects a token, the call is retried once with a new one, as dropping the token did before. Replaces a token `MemoryCache` in each provider; the anonymization provider's was never reused because the provider is transient.
- **Not moved:** `ContainerRegistryTemplateProvider` still caches template providers by the template reference in each request (5 minutes), and the template library caches image layers in its own `MemoryCache`. Both are keyed by request input and the second is owned by the library. `DefaultTemplateProvider` caches the built-in templates.
- **Refactor effort:** Low – done, except the template caches above.
### 4. Customer-managed key health
- **What it does:** Whether the customer-managed encryption key is healthy, so health checks do not hit the database every time.
- **Loads from:** Database / Key Vault check in the shared package.
- **When / Refresh:** Set by the shared package.
- **Code:** `ValueCache<CustomerKeyHealth>` (shared package; registered in SqlServer, read by `SqlStatusReporter`).
- **Refactor effort:** Low – one key per FHIR service, so already correct with partitions. Planned move once the shared package makes its key check (`IKeyTestProvider`) public: a `CustomerKeyHealthCache : GlobalCache<CustomerKeyHealth>` that runs the check itself, refreshed in the background every key validation period, replacing the shared package's background service and `ValueCache`.

---

## Partition caches

### 5. Custom and Microsoft default search parameters, and statuses
- **What it does:** Customer-defined and Microsoft default search parameters, the status of every parameter (enabled, supported, disabled, pending delete), and a per-resource-type hash of the search parameters that is stored on each written resource and used by reindex.
- **Loads from:** Embedded `ms-search-parameters.json`; SearchParameter resources in `dbo.Resource`; statuses in `dbo.SearchParam`.
- **When:** Startup, after the SQL ID maps are loaded.
- **Refresh:** Every 20 seconds (`SearchParameterCacheRefreshIntervalSeconds`), reading only rows changed since the last refresh. Also refreshed before any SearchParameter write. Each instance logs its progress to `dbo.EventLog`; reindex uses this to check that all instances are in sync.
- **Used by:** Search, indexing, sorting, reindex, capability statement.
- **Code:** `SearchParameterDefinitionManager`, `SearchParameterStatusManager`, `SearchParameterOperations`, `SearchParameterCacheRefreshBackgroundService` (Core).
- **Refactor effort:** High – `ISearchParameterDefinitionManager` is used in about 30 files. Microsoft default parameters are per partition because they can change between releases and need reindex per database.

### 6. SQL ID maps
- **What it does:** Maps names to the small integer IDs stored in SQL tables: resource types, search parameters, claim types, compartment types.
- **Loads from:** `dbo.ResourceType`, `dbo.SearchParam`, `dbo.ClaimType`, `dbo.CompartmentType` (via `dbo.InitializeBase`).
- **When:** Startup and after a schema upgrade. New search parameter IDs are added by the refresh in #5.
- **Refresh:** No timer. IDs never change once assigned.
- **Used by:** Every SQL write (index rows) and every search query.
- **Code:** `SqlServerFhirModel` (SqlServer).
- **Refactor effort:** High – `SqlServerFhirModel` / `ISqlServerFhirModel` are used in about 30 files, including all row generators. Highest risk: one partition's IDs used against another partition's database writes wrong index rows.

### 7. Code system and unit IDs
- **What it does:** Maps token code systems and quantity units to integer IDs.
- **Loads from:** `dbo.System`, `dbo.QuantityCode`. On a miss, `dbo.GetSystemId` / `dbo.GetQuantityCodeId`.
- **When:** Preloaded at startup, then on first use of each value.
- **Refresh:** Entries expire after 24 hours. Limit of 50 MB per cache.
- **Used by:** Token and quantity index writes and searches.
- **Code:** `SqlServerFhirModel` (`_systemToId`, `_quantityCodeToId`).
- **Refactor effort:** Medium – already a separate class (`FhirMemoryCache`).

### 8. Schema version
- **What it does:** The database schema version, which decides which SQL features and stored procedures can be used.
- **Loads from:** Application database: the shared `Microsoft.Health.SqlServer` package's schema initializer and schema job (`dbo.UpsertInstanceSchema`). Partition databases: the highest completed version in `dbo.SchemaVersion` that this build supports, read the way the shared schema job reads a read-only database. Partition databases are upgraded outside the app.
- **When:** Application database at startup. Partitions are preloaded at startup; otherwise on first use.
- **Refresh:** The shared schema job polls the application database every `SchemaOptions.JobPollingFrequencyInSeconds` (60 seconds by default). A partition's version expires after the same interval and is reloaded on the next read.
- **Code:** `SchemaVersionCache : SqlPartitionCache<SchemaInformation>` (SqlServer). The unpartitioned value is the application's `SchemaInformation` itself, so single-database behavior is unchanged. The cache reports each partition's version, including one below the minimum supported version; it doesn't block that partition. A partition whose version can't be read, or that has no completed version (not initialized, which the shared schema job also leaves unset), fails with `ServiceUnavailableException`; a failed first load isn't cached, so the next request tries again, and a failed refresh keeps the previous version. `SqlServerSearchService` reads it once per search through `ScopedCache<SchemaInformation>` and carries it in `SqlSearchOptions` to the query generator and rewriters (it applies `PartitionEliminationRewriter` only on partitioned-table schemas). `SqlServerFhirDataStore` reads it once per merge.
- **Not moved:** Code outside a partition's requests keeps the application's `SchemaInformation`: `SqlServerFhirModel` initialization (moves with #6), `PurgeOperationCapabilityProvider` (capability statement, #9), `GeoReplicationLagWatchdog`, `SqlQueueClient.IsInitialized` (job hosting), and schema initialization and the schema job. `SqlServerSortingValidator` also stays on the application's version: its checks (`PartitionedTables`, V9, and `AddMinMaxForDateAndStringSearchParamVersion`, V18) are far below the minimum supported version, so every supported partition gives the same answer, and a per-partition read would only add a synchronous load on the request thread. `SqlServerFhirResourceChangeDataStore` (change feed procedure version) moves with #17. `SqlStoreClient` and `SqlServerSearchParameterStatusDataStore` take a `SchemaInformation` but don't read it.
- **Refactor effort:** Medium – done for searches and merges. Follow-ups: the change feed (above), and per-partition readiness (503 for a partition below the minimum version, on every path).

### 9. Capability statement
- **What it does:** The built capability statement used to answer checks such as "does this server support update on Patient?", plus the cached answers to those checks.
- **Loads from:** Built from #1, #5, #11 and app configuration. Includes the partition's base URL.
- **When:** First request that needs it (`/metadata`, format checks, "is X supported?" checks).
- **Refresh:** Never. It is built once; the cached answers are also never cleared.
- **Code:** `SystemConformanceProvider` (`_listedCapabilityStatement`), `CapabilityStatementBuilder`, `ConformanceProviderBase` (cached answers) (Core).
- **Refactor effort:** High – singleton with its own background loop, shared with #10.

### 10. Metadata document
- **What it does:** The finished `/metadata` response returned to clients.
- **Loads from:** Built from the capability statement builder (#9) with the latest search parameters and profiles.
- **When:** First `/metadata` request.
- **Refresh:** Cleared every 4 hours (`SystemConformanceProviderRebuildIntervalSeconds`), when #5 picks up a search parameter change, or when #11 detects a profile change (checked every 60 seconds). Rebuilt on the next `/metadata` request.
- **Code:** `SystemConformanceProvider` (`_metadata`) (Core).
- **Refactor effort:** Medium – moves together with #9.

### 11. Profiles
- **What it does:** The customer's StructureDefinition, ValueSet and CodeSystem resources.
- **Loads from:** `dbo.Resource` (search by resource type).
- **When:** First use.
- **Refresh:** Every 4 hours (`ValidateOperationConfiguration.CacheDurationInSeconds`). After a profile write on the same instance, reloaded on next use. Other instances detect changes within about 5 minutes (`BackgroundProfileStatusCheckIntervalInSeconds`).
- **Used by:** `$validate`, profile validation on create/update, supported profiles in the capability statement.
- **Code:** `ServerProvideProfileValidation` (Shared.Core).
- **Refactor effort:** Medium – used in about 13 files, but the class is self-contained.

### 12. Profile validator
- **What it does:** A reused Firely validator wired to the spec package and the partition's profiles, so it is not rebuilt per request.
- **Loads from:** FHIR spec package (#2) + the partition's profiles (#11).
- **When:** First validation.
- **Refresh:** Rebuilt every 30 minutes (hard-coded).
- **Code:** `ProfileValidator` (Shared.Core).
- **Refactor effort:** Medium – moves together with #11.

### 13. Custom query procedures
- **What it does:** Lets a search use a hand-tuned stored procedure (`CustomQuery_<hash>`) when one exists for its query hash.
- **Loads from:** `sys.objects` in the partition's database.
- **When:** Preloaded at startup for each partition; otherwise on first search.
- **Refresh:** Expires after 60 seconds; reloaded on the next search.
- **Code:** `CustomQueryCache : SqlPartitionCache<CustomQueryProcedures>` (SqlServer), read by `SqlServerSearchService` through `ScopedCache<CustomQueryProcedures>`. Moved; previously the static `CustomQueries`, which read `sys.objects` on the search connection and so always used the default database.
- **Refactor effort:** Low – done.

### 14. SQL statistics list
- **What it does:** Remembers which SQL statistics already exist on search tables so they are not created again.
- **Loads from:** `sys.stats` (via `dbo.GetResourceSearchParamStats`).
- **When:** Preloaded at startup for each partition; otherwise on first search.
- **Refresh:** Never reloaded; searches add the statistics they create.
- **Code:** `ResourceSearchParamStatsCache : SqlPartitionCache<ExistingResourceSearchParamStats>` (SqlServer), a thread-safe set read by `SqlServerSearchService` through `ScopedCache<ExistingResourceSearchParamStats>`. If it can't load, the search skips creating statistics and the next search tries again. Moved; previously the static `_resourceSearchParamStats`, loaded once with a blocking `.Wait()` from whichever partition searched first and shared by all.
- **Refactor effort:** Low – done.

### 15. `dbo.Parameters` values
- **What it does:** Settings ops can change in the database without redeploying: feature flags (for example `MergeResources.RawResourceDeduping.IsEnabled`), long-running query thresholds, read replica traffic ratio, event log connection string.
- **Loads from:** `dbo.Parameters`.
- **When:** First use.
- **Refresh:** Expires after 10 minutes. The event log connection string now refreshes too; before, it was read once per process.
- **Code:** `DatabaseParameterCache : SqlPartitionCache<DatabaseParameters>` (SqlServer), one query per partition for all numeric (`Number`) and text (`Char`) parameters. Search and merge read it through `ScopedCache<DatabaseParameters>`; `SqlRetryService` (a singleton) reads the request partition's replica traffic ratio and event log connection string through `PartitionCache<DatabaseParameters>`. Moved; previously six static `CachedParameter` fields and two static handlers in `SqlRetryService`, all reading the default database. Not moved: `SqlServerParameterStore` (no callers in this repo).
- **Refactor effort:** Low – done.

### 16. Skewed search parameters
- **What it does:** Search parameters with very uneven data, for which SQL should not reuse a cached query plan.
- **Loads from:** SQL statistics (via `dbo.GetResourceSearchParamStatsProperties`) and `dbo.SearchParam`.
- **When:** Preloaded at startup for each partition; otherwise on the first search that reuses query plans. Off by default (`EnableQueryPlanReuseChecker`); while off, it loads nothing.
- **Refresh:** Every `QueryPlanReuseCheckerRefreshPeriod` (1 hour), in the background: the statistics procedure reads every statistic's histogram (about 3.5 seconds for 1,948 statistics locally), so searches keep using the current list while it reloads. A failed load keeps the current list and is tried again after 5 minutes; until a partition's first load succeeds, its searches reuse query plans.
- **Code:** `SkewedSearchParameterCache : SqlPartitionCache<SkewedSearchParameters>` (SqlServer), read by `SqlServerSearchService` through `ScopedCache<SkewedSearchParameters>` before the search opens its connection. Moved; previously `QueryPlanReuseChecker`, a background service with a timer that read the default database. Its refresh read the `smallint` search parameter ID as a string, so it failed whenever a skewed statistic existed and never reported one.
- **Refactor effort:** Low – done.

### 17. Change feed resource type names
- **What it does:** Converts resource type IDs back to names when reading the change feed.
- **Loads from:** `dbo.ResourceType`.
- **When:** First change feed read.
- **Refresh:** Never.
- **Code:** `SqlServerFhirResourceChangeDataStore` (static).
- **Refactor effort:** Low – duplicates #6; replace with #6.

### 18. Search helper lookups
- **What it does:** Small lookups built from search parameter definitions: query generator per parameter, value type of composite parameters, target types of reference parameters.
- **Loads from:** Computed from #1 and #5.
- **When:** First use.
- **Refresh:** Never.
- **Code:** `SearchParamTableExpressionQueryGeneratorFactory`, `SearchParameterToSearchValueTypeMap`, `TypedElementSearchIndexer`.
- **Refactor effort:** Low – keyed by URL, so the same custom URL defined differently in two partitions would collide.
