# ADR 2611: Shard Coordinator for Petabyte-Scale SQL Server Storage
Labels: [SQL](https://github.com/microsoft/fhir-server/labels/Area-SQL)

## Context

A single FHIR service must be able to hold petabytes of data. Azure SQL Hyperscale, our largest SQL target, is capped at
128 TB per database with a single writer. Azure HorizonDB (PostgreSQL-compatible, preview) has the same 128 TB / single-writer
ceiling, so changing engines does not remove the limit. Any engine needs horizontal partitioning to reach petabyte scale.

Constraints that shape this design:

- **Search indexes are about 50% of a SQL database.** Moving raw JSON and history to Blob storage helps, but at 1 PB of
  logical data the search index alone is about 500 TB. The index must be sharded, so at least 5–8 Hyperscale databases are
  needed (8–16 with headroom).
- **Customers routinely search across patients**, for example by location, practitioner, or diagnosis code. No partition
  key makes these queries single-shard, so the design must make cross-shard search efficient instead of avoiding it.
- **Standard FHIR queries must keep working on the same endpoint.** An earlier sharding approach put a shim in front
  of the FHIR server with limited query support. It was rejected because it required clients to know which queries
  were allowed and to group their data by patient. Sharding must be invisible to clients, apart from documented latency and
  transaction-scope limits.
- **Existing seams.** Core already talks to storage through `ISearchService`, `IFhirDataStore`, `IFhirOperationDataStore`,
  `IQueueClient`, and `ISearchParameterStatusDataStore`. The Cosmos DB provider already runs every search across
  partitions (partition key `{ResourceType}_{Id}`, `ResourceKeyExtensions.cs:14`; parallel queries in
  `FhirCosmosSearchService.cs:421-550`). That is precedent for a scatter-gather coordinator.

### Prior art

| System | Approach | Trade-off |
|---|---|---|
| Google Cloud Healthcare API, AWS HealthLake | Generic hash sharding | Search indexes are eventually consistent: a newly written resource can be read by ID immediately but may not appear in search results yet |
| Smile CDR | About 15,000 logical partitions grouped by patient, moved between databases as needed | Placement depends on resolving each resource's patient |
| Earlier shim approach | Shim in front of the FHIR server with limited query support | Rejected (see above) |

## Decision

We will add a **shard coordinator** layer between Core and N SQL Server (Hyperscale) databases. Each shard reuses the existing SQL provider
and schema unchanged where possible. The coordinator is implemented as decorators over the existing Core interfaces.

```mermaid
graph TD
    Core["Core handlers (Search, CRUD, Bundle, Jobs)"]
    subgraph Coordinator["Shard coordinator (new)"]
        SR["ShardedSearchService : ISearchService"]
        DS["ShardedFhirDataStore : IFhirDataStore"]
        MAP["IShardMap (bucket -> shard)"]
        LOC["IResourceLocator"]
    end
    CAT[("Catalog DB: shard map, JobQueue, SearchParam registry + dictionaries, schema orchestration")]
    S1[("Shard 1 (Hyperscale)")]
    S2[("Shard 2 (Hyperscale)")]
    SN[("Shard N (Hyperscale)")]
    BLOB[("Blob/ADLS: raw JSON + history (separate ADR)")]
    Core --> SR
    Core --> DS
    SR --> MAP
    DS --> MAP
    DS --> LOC
    MAP --> CAT
    SR --> S1 & S2 & SN
    DS --> S1 & S2 & SN
    S1 & S2 & SN -.-> BLOB
```

### 1. Data placement

| Resource class | Placement | Rationale |
|---|---|---|
| **Patient** | Bucket = `hash(Patient.id) mod B` | Anchor of the patient compartment |
| **Patient-compartment resources** (Observation, Encounter, Condition, …) | **On first write**, the bucket of the resource's *primary* patient. Fixed for the resource's lifetime | Keeps `$everything`, compartment search, SMART patient scope, `_revinclude` from Patient, and patient-chained search on one shard |
| **Types with a configured placement rule** (default: `Linkage` placed by its `source` search parameter, which R4 defines as `Linkage.item.resource` for every item, and `Device` placed by `Device.patient`) | Bucket of the patient referenced by the rule's path, on first write | Neither type has a Patient compartment parameter in R4, so without a rule every lookup would query every shard. In some large datasets Linkage is a large share of all storage |
| **Reference types** (configurable; default: Practitioner, PractitionerRole, Organization, Location, HealthcareService, Medication, Substance, plus conformance resources) | **Replicated to every shard**; authoritative copy on a designated home shard | Chains and includes such as `Encounter?location.name=X` or `Observation?performer.name=Y` run as local joins on each shard. Only types whose volume does not grow with the number of patients are replicated, so `Device` is patient-placed |
| **Everything else** (no patient reference on first write, not a reference type) | Bucket = `hash(ResourceType, id)` | Even distribution |

- **Buckets.** Use B virtual buckets (for example 16,384) mapped to N shards in the catalog. This lets us rebalance by moving
  buckets without rehashing.
- **Placement uses only the resource's own references.** The primary patient comes from `ResourceWrapper.CompartmentIndices`
  (built by `CompartmentIndexer.Extract`, `CompartmentIndexer.cs:28`). Placement never follows a chain of references or
  looks up other resources, so load order does not matter. A resource whose patient link is indirect, or appears only in a
  later version, is hashed and reached through a pointer (below). It is never misplaced. The one proposed exception is
  identifier placement (below), which adds a single index seek and stays order-independent.
- **Placement and compartment membership use the same rule.** Membership in a patient compartment is defined only by a
  direct, local `Patient/{id}` reference in a compartment parameter. The existing SQL compartment rewriter applies the same
  test. A resource with no such reference (encounter-only, Specimen-only, contained, absolute or foreign URL) is hashed by
  `(type, id)` and is in no patient compartment, which matches single-database behavior.
- **Primary patient.** The first patient reached through the `CompartmentDefinition` parameters, in a fixed priority order
  (`subject` / `patient` / `beneficiary` …). The bucket is recorded in `ResourceLocator` (section 3).

#### Home shard fixed on first write

Once a resource's bucket is chosen it **never changes**, even if a later version references different patients. All
versions stay on one shard, so read-by-ID, vread, instance `_history`, `If-Match`/ETag checks, and conditional writes on that
resource are always single-shard. This replaces an earlier draft's "relocation saga" (copy the version chain, write, delete),
which needed cross-shard coordination on the write path and had partial-failure and concurrent-update races.

#### Compartment pointers

A resource can belong to several patient compartments. In R4, 22 types have more than one Patient compartment parameter
(for example `Observation.subject`/`performer`, `Communication.subject`/`sender`/`recipient`, `CareTeam.participant`).
`Group.member` and `Appointment.actor` can reference many patients. For every patient in a resource's compartment that is
not stored on the resource's own shard, the coordinator writes a pointer row on **that patient's** shard:

```
CompartmentPointer(PatientId, ResourceTypeId, ResourceId, HomeBucket)
```

- **Queries scoped to one patient** run on the patient's shard as before, and read that patient's pointers in the same
  pass. If pointers exist, the coordinator sends a targeted follow-up (`_id` filter plus the original predicates) only to
  the shards they name, and merges the results. Most patients have no pointers, so the cost is one extra index seek.
- **The home shard's search indexes are the source of truth.** Pointers are routing hints only, and the follow-up
  re-applies the patient predicate on the home shard.
- **Invariant: pointers ⊇ actual secondary memberships.** A spare pointer costs one hop that returns nothing; a missing
  pointer would silently drop results. The ordering guarantees this without a distributed transaction:
  - When a version **adds** a patient, write the pointer first, then the resource.
  - When a version **removes** a patient, write the resource first, then delete the pointer.
  - A crash between the two steps leaves at most a spare pointer, which a watchdog removes.
- **Large membership lists** (`Group`, `List`) produce one pointer per member on another shard. That is the same number of
  rows as today's membership search index. Updates write only the pointers for members that changed. Pointer writes and
  deletes are batched into one call per target shard, sent in parallel, and follow-up searches are grouped per shard, so
  fan-out is bounded by N rather than by the number of members.
- **External Patient references.** A plain `?subject=Patient/X` also matches absolute references such as
  `http://other/Patient/X`. Placement ignores these, so they also get pointers, keyed by the Patient id. Pointer-routed
  searches therefore find them without a broadcast. An absolute URL that matches the server's own base is indexed as local.
  It can therefore set placement like any other local reference.
- **Pointer rule.**
  - Every Patient reference in a Patient compartment parameter, local or foreign, yields a pointer
    `(PatientId, Type, Id, HomeBucket)` on the shard of `hash(PatientId)`.
  - The pointer is skipped only when `hash(PatientId)` equals the resource's home bucket. The comparison is on buckets, not
    shards, so moving buckets between shards (section 7) never invalidates a skipped pointer.
  - Rule-placed types (Linkage, Device) also get pointers for every Patient their rule parameter references other than
    the one that placed them, such as a second local `source` or a foreign `Device.patient`. This keeps
    `Linkage?source=Patient/X` and `Device?patient=Patient/X` routable and correct when a reference is foreign. These
    pointers do not make the resource a member of a compartment.
- **`Patient.link`.** R4 puts Patient in the Patient compartment through `link`. Patient A with `link.other = Patient/B`
  therefore writes the pointer `(B, Patient, A, bucket(A))` on B's shard, like any other secondary. A itself is still placed
  by `hash(A)`.

#### Patient identifiers as an additional placement key (proposed)

Some sources reference the patient only by a business identifier, such as an MRN, as a logical reference:
`"subject": {"identifier": {"system": "...", "value": "..."}}` with no `reference`. Conditional references
(`Patient?identifier=...`) are not affected, because the server resolves them to `Patient/{id}` before the write. Under the
rules above, logical references give no placement key, so these resources are hashed by `(type, id)` and spread across
every shard, and `subject:identifier=` searches broadcast. If a large share of a customer's data uses them, that broadcast
cost grows with it.

The proposal is to use the identifier **in addition to** the id, not instead of it:

- **The id stays the primary key.** Patients are still placed by `hash(Patient.id)`. Direct `Patient/{id}` references,
  reads by id, compartment membership and pointers are unchanged, and a direct reference always wins over an identifier.
- **Identifier index.** For identifier systems the account configures (for example its MRN system), each Patient write
  records `PatientIdentifier(System, Value, PatientId, PatientBucket)` on the shard of `hash(system|value)`. A version that
  adds an identifier writes the row before the Patient; a version that removes one deletes it after, so the index never
  misses a current identifier.
- **Placing a resource with only an identifier reference** to a configured system takes one seek on that shard:
  - If the identifier maps to exactly one Patient, the resource goes to that patient's bucket and is co-located with it.
  - If the Patient has not arrived yet, or the identifier maps to more than one Patient, the resource goes to the
    identifier's own bucket, `hash(system|value)`. All resources for that identifier still land together, so order never
    scatters them.
  - When the Patient arrives later, the re-home job (below) moves the identifier-bucket resources to the patient's bucket.
    Co-location then catches up in the background; correctness never depends on arrival order.
- **Search.** `subject:identifier=system|value` (and `patient:identifier`) goes to the identifier's shard and, if the index
  names a Patient, that patient's shard: at most two shards instead of a broadcast. Identifiers without a system, or with a
  system the account did not configure, keep today's hashed placement and broadcast.
- **Compartment semantics are unchanged.** FHIR defines compartment membership only by references, so these resources stay
  out of the patient compartment, matching single-database behavior. Co-location makes them cheap to reach, but whether
  `$everything` or compartment search should include them is a separate decision (open question 11).

This adds one index seek to each identifier-only write, one index row per configured identifier per Patient, and more
re-home work when Patients arrive after their data. It is not implemented in the spike, and the test dataset did not
measure identifier-only references.

#### Changing patients and re-homing

- **A resource updated to a different patient** stays on its home shard. The coordinator adds a pointer for the new patient
  and deletes the old patient's pointer, following the ordering above. The write path never moves data.
- **Patient merges** (`Patient/$merge`, `Patient.link`) are expected to be the main source of re-assignment. They can
  repoint many resources at once, so until they are re-homed, queries for the surviving patient touch two shards.
- **Re-home job.** A background job reuses the bucket-move machinery (section 7) to move resources whose primary patient
  no longer matches their bucket, and, with identifier placement, resources parked in an identifier bucket whose Patient
  has since arrived. It updates `ResourceLocator` and removes the pointer once the move completes. This runs
  outside the write path and limits how far data drifts.

### 2. Shared state: catalog vs. shard

| State | Location | Notes |
|---|---|---|
| Shard map (bucket → shard, map version) | Catalog | Cached on each instance; the map version is embedded in continuation tokens |
| `ResourceLocator` (resource → bucket) | Per shard, on shard `hash(type, id)` | Written once on create. Changed only by the re-home job or a bucket move |
| `CompartmentPointer` (patient → resources stored on other shards) | Per shard, on the patient's shard | Routing hints that may contain spare rows. A watchdog removes stale rows |
| `JobQueue` (export, import, reindex, bulk delete, bulk update) | Catalog | One queue; work items gain a `ShardId` |
| `SearchParam` registry and status, `Parameters` | Catalog (authoritative) | Keeps the single-writer optimistic concurrency of ADR 2603 |
| Dictionaries: `ResourceType`, `SearchParam`, `System`, `QuantityCode`, `CompartmentType`, `ClaimType` | Catalog assigns IDs and pushes identical IDs to every shard | **These are local identity columns today.** Query generation uses cached IDs, so they must match across shards |
| `Resource`, search-param tables, `Transactions`, `ResourceChangeData`, `EventLog`, `WatchdogLeases` | Per shard | Watchdogs run once per shard, using the existing per-database lease |
| Schema version | Per shard, orchestrated from catalog | An upgrade completes only when every shard reaches version V; instance compatibility is the minimum across shards |

### 3. Write routing (`ShardedFhirDataStore : IFhirDataStore`)

`IFhirDataStore` (`UpsertAsync`, `MergeAsync`, `HardDeleteAsync`, `GetAsync`) is the routing seam. The wrapper already
carries search and compartment indices when it reaches the data store (`ResourceWrapperFactory.cs:72-111`).

- **Single resource.** Compute the bucket, resolve the shard, and delegate to that shard's `SqlServerFhirDataStore`.
  Version checks and ETags stay shard-local (`MergeResources.sql` version comparison).
- **Reference types.** Write to the home shard first, so it is the authority for versions and ETags. Then fan out to the other
  shards with an idempotent, version-guarded merge through a catalog queue. Replicas are eventually consistent, per ADR 2505.
- **Resource locator.** A resource's shard depends on its patient, not its ID, so read-by-ID needs a lookup:
  - Patient, reference types, and hashed resources need no lookup because their placement can be computed from the key.
  - Patient-compartment resources get a row in a `ResourceLocator(ResourceTypeId, ResourceId) -> Bucket` table. The row is
    stored on shard `hash(type, id)`, so the locator is itself spread across shards.
  - A read takes at most 2 hops. The locator row is written before the resource. Orphaned locator rows are harmless and
    are cleaned up by a watchdog.
  - Locator and pointer writes are **not** enlisted in the bundle's transaction. Enlisting them would turn a single-shard
    bundle whose routing rows live on another shard into an elastic transaction. That happened for 21 of 49 bundles in
    the dev postload. A failed write therefore leaves spare rows. On failure, the coordinator first removes, on a
    best-effort basis, the locator rows it added and the pointer rows it added for newly referenced patients, including
    pointers from failed updates. It keeps any pointer the resource's committed version still references. Spare pointers
    never change search results, because search re-checks membership on the home shard.
  - **Orphan watchdog** (per shard, lease-based, batched). It removes locator rows whose resource does not exist on the
    home shard, and pointer rows whose home-shard resource no longer references that patient. It touches only rows older
    than a grace period that exceeds the maximum transaction timeout, so in-flight writes are never removed. Each cycle
    scans a bounded number of rows from a cursor persisted on the shard, so a full pass takes (table size / scan limit) ×
    period. At the default 100,000 rows every 5 minutes, that is about 6 days for 177 million locator rows per shard. A
    `LastWriteDate` index would shorten it if that delay matters.
  - *Optional optimization:* for server-assigned IDs (`ResourceIdProvider`, currently `Guid.NewGuid()`), place the bucket
    in a GUID prefix so lookups skip the locator. Client-assigned IDs still use the locator.

### 4. Search routing (`ShardedSearchService : ISearchService`)

The decorator receives the parsed `SearchOptions`, including the expression tree, and classifies the query:

| Class | Detection | Execution |
|---|---|---|
| **Single-patient** | `CompartmentSearchExpression(Patient, X)`, a SMART patient scope with one patient, or a `patient`/`subject = Patient/X` predicate on compartment types | Run on the patient's shard, reading the patient's `CompartmentPointer` rows in the same pass. A targeted follow-up goes only to the shards the pointers name (section 1) |
| **Reference-type only** | All target types are replicated | Run on the home shard, which is consistent |
| **Cross-patient** | Everything else | **Broadcast** to all shards in parallel and merge |

**Merging (k-way).**

- **Default sort** (`_lastUpdated`, i.e. `ResourceSurrogateId`). Surrogate IDs are time-ordered (`ResourceSurrogateIdHelper`)
  but only unique within one database. Order by the composite key `(ResourceSurrogateId, ShardOrdinal)`, which is a total
  order. Each shard returns its top `_count` rows, the coordinator merges them, and returns `_count`.
- **Continuation token.** A single global cursor `{mapVersion, sortValue?, surrogateId, shardOrdinal}`. Because every shard
  sorts on the same key, each shard resumes with `(sid > c.sid) OR (sid = c.sid AND shard > c.shard)`. The token **does not
  grow with N**, unlike a vector of per-shard positions.
- **Custom `_sort`.** Same approach using `(sortValue, sid, shard)`. This requires a new `SortValue` on `SearchResultEntry`
  (today `SearchResultEntry` exposes only `Resource` and `SearchEntryMode`). Each shard keeps the existing SQL two-phase
  sort for missing values. **Spike deviation:** the spike's `_sort` token carries one position per shard (each shard
  resumes after its last consumed `(sortValue, sid)`) instead of a single global cursor. It is correct, but the token grows
  with N. Moving it to a single cursor is a follow-up before more than a few shards. Tie order among equal sort values
  (for example, missing values) differs from a single database. FHIR leaves it unspecified.
- **String sort order follows the column collation.** String sort values (`StringSearchParam.Text`,
  `Latin1_General_100_CI_AI_SC`) cannot be merged with .NET or ICU comparison. The collation's word sort ignores `'` and
  `-` at the primary level, so `Dach` sorts before `D'Amore`, and SQL Server exposes no collation sort key. When two or
  more shards contribute string sort values to a page, the coordinator sends the page's distinct values to one shard and
  ranks them with `DENSE_RANK() OVER (ORDER BY value COLLATE Latin1_General_100_CI_AI_SC)`, then merges by
  `(rank, sid, shard)`. Values the collation treats as equal get the same rank, so the merge matches each shard's own
  order and the per-shard continuation positions stay valid. This costs one read-only round trip (about 5 ms) only on
  string-sorted pages that merge more than one shard. If the ranking query fails, the search fails; it does not fall back
  to an approximate order.
- **Over-fetch.** A broadcast page reads up to `N × _count` rows to return `_count`. Mitigation: adaptive per-shard limits,
  starting near `_count / N × k` and refilling only shards whose results run out.
- **`_total=accurate` / `_summary=count`.** Sum the per-shard counts in parallel.

**Includes and chains on a shard.** Patient co-location plus replicated reference types make most joins local to each shard:

| Construct | Example | Shard-local? |
|---|---|---|
| Forward chain to patient | `Observation?subject:Patient.name=X` | ✅ co-located |
| Forward chain to reference type | `Encounter?location.name=X` | ✅ replicated |
| Reverse chain `_has` | `Patient?_has:Observation:patient:code=X` | ✅ co-located |
| `_include` of subject / performer | `Observation?_include=Observation:performer` | ✅ |
| `_revinclude` onto reference type | `Practitioner?_revinclude=Encounter:participant` | Broadcast; the primary search runs on the home shard and the revinclude runs everywhere |
| Chain or include to *another patient's* resource | `Observation.focus` → other Patient | ❌ Inner-first fan-out (below); resolve includes with the locator |
| Chain or `_has` through a non-patient, non-reference type | `Observation?specimen.subject=Patient/X`, `Patient?_has:Linkage:item:...`, multi-level chains | ❌ Inner-first fan-out, one round across shards per hop. Placement rules (section 1) remove the most common case |

**Cross-shard chains and `_has` (inner-first fan-out).** When a hop's target type is neither co-located nor replicated,
the coordinator evaluates the innermost search first across shards (pruned by classification), collects the matching ids,
and rewrites the outer predicate as a reference `In` list (for `_has`, as an `_id` `In` list). The rewritten query is then
routed like any other search. The intermediate id set is capped (configurable, default 10,000). Above the cap the search
returns `400` with an `OperationOutcome` instead of partial results. This cap is a behavior difference from a single
database and is `NotSupported` in v1 (see "Accepted `NotSupported` behaviors"); the spike reports how often real query
corpora hit it.

**Outer-first when the outer side is small.** When the outer query is already narrow, such as an `_id` list or one
patient, the coordinator evaluates the outer candidates first and tests the inner condition only for them. For example,
`Patient?_id=X&_has:Observation:subject:code=Y` checks the Observations of X, routed through X's shard and pointers,
instead of collecting every Observation with code Y. The inner-first cap must not reject a query whose outer side is under
the cap. Differential testing found such queries returning `400` where the single database returned one match.

**Cross-shard include completion.** After the page is assembled, the coordinator completes includes whose targets live on
other shards:
- **Forward includes** read each match's reference keys on its own shard, then fetch the targets from their home shards.
- **Reverse includes** run a routed search for resources that reference the matches, through patient shards plus pointer
  shards.

**Completion favors latency over compute.** Every step runs on all relevant shards in parallel and over-fetches, so that
the number of sequential round trips does not grow with the number of shards:
- **Reverse includes.** One parallel round queries every routed shard for the remaining include capacity + 1. Each shard
  runs the search and its own-target reference check in the same task. Results merge in a deterministic order (shard,
  then `(typeId, sid)`). The page keeps up to the capacity, and the extra row shows that more exist. Another round runs
  only for shards whose rows were all filtered out or duplicates while capacity remains.
- **Forward includes.** One parallel round reads target keys for every (include parameter, source shard) pair. Targets
  that are on the source shard, already returned, or before the cursor are dropped before the locator lookup. This is
  followed by at most one locator read and one fetch of capacity + 1.
- **No probe.** The extra-resource probe runs only when the capacity + 1 reads could not show whether more exist.
- **Cost.** The over-fetch reads up to `S × (C + 1)` rows per reverse include per round, where S is the number of routed
  shards and C is the remaining capacity. That is up to S times the rows of a sequential walk, in exchange for one round
  trip instead of about 2·S plus a probe. Unused rows are read again when paging resumes.
- **Status.** Implemented after the full-size runs, so the full-size include and revinclude numbers below measured the
  earlier sequential walk. They need to be re-measured.

Completion stops when the include count is reached and the response carries the standard truncated-include warning and
`related` link. Pages fetched through that `$includes` continuation token **must** complete across shards in the same way,
including targets reached only through pointers (for example, foreign-subject references). Otherwise a truncated include
silently loses resources that the single database returns. Completion must return resources unchanged. It must not
re-serialize them in a way that changes decimal precision (`70` must not become `70.0`). The following are not completed
across shards and are `NotSupported` in v1:
- `:iterate`;
- reverse completion beyond the remaining include capacity;
- wildcard `_revinclude=*` completion, which has no continuation and returns one page with the truncated-include warning;
- de-duplication across `$includes` pages of a resource reached through two different include parameters (it can appear
  on more than one page);
- an exact include count: the `$includes` count is approximate across shards.

**Fine-grained access control fails closed.** Under fine-grained access control, the coordinator neither completes
includes across shards nor rewrites chains inner-first. Fine-grained access control here means a SMART compartment
restriction, granular scopes, or scopes with search-parameter restrictions.
- **Why.** Both mechanisms read other shards outside the shard's own SQL. In a single database, that SQL applies the SMART
  filters, so going around it could return resources the token may not see.
- **What happens instead.**
  - Each shard evaluates chains and `_has` over its own data, with its normal SMART filtering.
  - The bundle carries a warning that cross-shard includes or chain matches may be missing.
  - Results can be fewer than a single database would return, but never unauthorized.
- **Metrics.** `Sharding.Search.CrossShardIncludesWithheld` and `Sharding.Search.ChainsEvaluatedPerShard` track how often
  this happens.
- **Status.** `NotSupported` in v1. Lifting it means applying the SMART filters inside the coordinator's
  cross-shard reads.

A local join is exact only when both ends are on the same shard. A reference to a secondary patient, or to a patient
whose resources have not yet been re-homed, crosses shards. For those, the coordinator runs a second pass driven by
`CompartmentPointer` rows, so the extra cost is proportional to the number of pointers, not to N.

**Tail latency.** A broadcast query returns only when its slowest shard does. If one database's
query time has distribution F, the broadcast time has distribution F^N. With N = 10, the median broadcast time equals the
single-database p93, and the broadcast p90 equals the single-database p99. A query averaging 1 s with a 10 s p90 on one
database averages about 10 s across 10 shards. Earlier measurements matched this model. Mitigations:
- **Prune shards.** Classification, placement rules, and pointers send as many queries as possible to one shard or a few.
- **Hedged requests.** If a shard has not answered by its own p95, send the same query to a readable secondary and use
  whichever answers first.
- **Per-shard timeouts** that return a clear partial-failure `OperationOutcome` instead of waiting for the slowest shard.
- The spike's pass/fail criterion is broadcast p50/p99 against the F^N prediction, using production-shaped queries.

**Include paging.** The `$includes` continuation token carries one position per routed shard that still has results:
that shard's SQL continuation token, or its `(typeId, last examined sid)` when a page ended partway through that shard's
rows. A shard with no entry has finished. Each page resumes every shard from its own position in parallel. Tokens with no
positions, null positions or a repeated shard are rejected as invalid.

**Read by ID / vread / history.** Route through the locator. Instance history (`_history` on one resource) runs on one shard.
Type-level and system-level `_history` are broadcast and merged on `(sid, shard)`.

### 5. Bundles and transactions

**Why rollback across shards is hard.** Updates replace rows in place: `MergeResources` marks
the previous version `IsHistory=1` and deletes its search-index rows (`MergeResources.sql:113-137`). Once shard A commits its
part of a bundle, A's previous current version and its index rows are gone, so a failure on shard B cannot be undone on A.
Deferring visibility until every shard commits would add a "pending" state to every row and every query. Today every
search filters on `IsHistory=0` and gets its default order free from the surrogate-ID clustered index. Adding pending rows
would complicate both. This ADR keeps pending writes out of `Resource` and the search tables entirely: they are staged in
separate tables and applied with the existing `MergeResources` only after the transaction is decided (below).

**Patient grouping keeps most transactions on one shard.** Under plain hash sharding, the entries of a transaction land on
independent shards, so a k-entry bundle stays on one shard with probability (1/N)^(k-1). For a 5-entry bundle on 10 shards that
is 0.01%. With that design, "no cross-shard transactions" means effectively no transactions. Under this ADR's placement,
the common bundle (one patient and their clinical resources, or an update to existing resources of one patient) is
single-shard by construction. The fixed home shard also means that an update which changes a resource's patient does not
move the resource, so it does not make the bundle span shards.

`BundleOrchestratorOperation` already collects all transaction entries into one `IFhirDataStore.MergeAsync` call
(`BundleOrchestratorOperation.cs:335-410`). By then, `BundleHandler` has resolved `urn:uuid` references
(`BundleHandler.cs:680-712`) and each wrapper carries its
compartment indices. The coordinator assigns each entry a shard before anything is written:
- an existing resource goes to its home shard, from the locator;
- a new resource goes to the shard chosen by the placement rules.

| Bundle shape | Handling | Guarantee |
|---|---|---|
| **All entries on one shard** | Delegate to that shard's `SqlServerFhirDataStore` as today (`MergeResourcesBeginTransaction` … `Commit`) | Fully atomic and isolated, unchanged |
| **One shard plus compartment pointers** on other shards (an entry references a second patient) | Write the pointers first, outside the transaction, then run the single-shard transaction | Fully atomic. If the bundle fails, the pointers are spare and a watchdog removes them (section 1) |
| **One shard plus reference-type *creates*** (Synthea-style bundle that creates a Practitioner or Organization) | Write the creates into the local replica inside the shard transaction, together with an outbox row. After commit, the outbox replicates them to the home shard and the other shards | Atomic on the patient shard. Creates have no prior version to conflict with. A client-assigned ID that already exists on the home shard is detected during replication and handled as a conflict |
| **One shard plus reference-type conditional creates that match** (`ifNoneExist` finds the Practitioner) | No write is issued for that entry | Unchanged |
| **Entries on several shards** (several patients, or reference-type updates) | **Azure SQL elastic database transaction** (below), validated on Hyperscale from Linux by the spike | Atomic and isolated, like a single database. Only the commit phase is not simultaneous across shards |

#### Cross-shard transactions: Azure SQL elastic database transactions

Cross-shard transactions are required. The preferred mechanism is Azure SQL **elastic database transactions**: two-phase
commit that the Azure SQL service coordinates itself. One participating database acts as coordinator, and the service
recovers in-doubt transactions. No MSDTC is involved.

**Environment.** The public documentation still describes elastic transactions with .NET Framework 4.6.1+. The code paths
that implement them are not Framework- or Windows-specific:
- `Microsoft.Data.SqlClient` (the server uses 7.1.1, `Directory.Packages.props:99`) requests the `GlobalTransactions` TDS
  feature on every login. When the server acknowledges it, the client promotes through
  `Transaction.EnlistPromotableSinglePhase(notification, promoterType)` with Azure SQL's non-MSDTC promoter ID, using
  reflection that is compiled for both .NET and .NET Framework (`SqlConnectionInternal.EnlistNonNull`,
  `SqlUtil.SysTxForGlobalTransactions`, `SqlDelegatedTransaction.Promote`).
- In `System.Transactions` on .NET 7 and later, the non-MSDTC promotion states (`TransactionStatePromotedNonMSDTC*`) compile on
  every platform. Only the MSDTC path (`DtcProxyShim`) is Windows-only, and only that path checks
  `TransactionManager.ImplicitDistributedTransactions`.

So the current runtime (.NET on Azure Linux, `build/docker/Dockerfile:90`) should support elastic transactions with no
change of OS, container image, or driver. This is inferred from the code, not documented, and is the first thing the spike
must prove. The spike must also prove that elastic transactions work on Hyperscale, which the documentation does not exclude.

**Spike result: go.** The elastic transaction spike (`tools/ElasticTransactionSpike`, README "Azure results") ran on Ubuntu
24.04, .NET 11 and `Microsoft.Data.SqlClient` 7.1.2. It ran against two Hyperscale databases on one logical server, two
Hyperscale databases on separate servers joined by a communication link, and General Purpose for comparison. All three
configurations went from promotion to commit:
- **Promotion.** The non-MSDTC promoter is used. The client's `DistributedIdentifier` equals the server's
  `transaction_uow` on both participants, and the non-delegating participant shows a `DTCXact` enlistment. The first, cold
  promotion takes about 330–420 ms; after that, promotion takes about 3 ms.
- **Cost.**
  - Two rows per transaction: p50 goes from about 5.4 ms to about 13.5 ms, roughly 2.5 times. Throughput is 40–50% of a
    single database at the same concurrency, and lock hold time is about 3 times longer.
  - `MergeResources` on both shards: p50 goes from about 21 ms to about 31 ms, roughly 1.45 times, and lock hold time
    doubles (8.9 to 17.6 ms).
  - The cross-server configuration costs the same as the same-server one within noise.
- **Faults.** 15 scenarios, each repeated 3 times across all configurations and workloads, never produced a partial
  outcome. The scenarios include:
  - killing either participant before or after `Complete()`;
  - a timeout on the client or on a participant;
  - a client crash before, after, or during commit.
- **Soak.** A 10-minute soak at concurrency 16 committed 415K distributed transactions (about 690 per second, p99 47 ms) with
  no failures and no partial outcomes.

Still open: database failover during commit was not injected, and Azure SQL team support for this configuration is
unconfirmed (Open question 2).

**Infrastructure requirements.**
- All shards are single databases in Azure SQL Database. Elastic transactions cannot span Azure SQL Database and Managed
  Instance.
- Put all of an account's shards on one logical server where possible. Shards on different logical servers need a
  communication link for every pair of servers (`New-AzSqlServerCommunicationLink`), which grows as n² links.
- Keep a transaction below about 100 participating databases. The documentation gives this as guidance, not an enforced
  limit, and it is not a real constraint at the sizes this ADR targets.

**How the coordinator uses them.**
1. Open a `TransactionScope` (`TransactionScopeAsyncFlowOption.Enabled`, with an explicit timeout) around the merge on
   every participant shard. The second shard's connection promotes the transaction.
2. Each shard runs the existing `MergeResources` within the scope. Version checks, `If-Match`, and search-index writes are
   unchanged.
3. Surrogate-ID reservation (`MergeResourcesBeginTransaction`), heartbeats, and `MergeResourcesCommitTransaction` run with
   `TransactionScopeOption.Suppress`. They are bookkeeping in each shard's `Transactions` table. If they enlisted, the
   watermark would be tied to the distributed outcome. The shard's `Transactions` row is committed only after the scope
   completes. If the scope aborts, the row stays incomplete and `TransactionWatchdog` finds no resources to roll forward.
   None of this may run on the enlisted connection. In the dev postload, `MergeResourcesCommitTransaction` ran inside the
   enlisted `MergeResources`. That held the `Transactions` row's lock until the distributed outcome, so the request's own
   heartbeat blocked on it until the 60 s scope timeout aborted the bundle. This also requires `TransactionWatchdog` to
   run on every shard (section 2). Otherwise shard visibility never advances, and incomplete rows are never timed out.
4. Retries are not allowed inside the scope. `SqlRetryService` must retry the whole transaction, never a single command on an
   enlisted connection.
5. **In-doubt outcomes.**
   - When the coordinating participant dies, the client gets `TransactionInDoubtException`. In the spike these always
     resolved to rolled back, but the coordinator must treat the outcome as unknown.
   - It re-reads the entries' current versions on every participant, then reports either success or a retryable failure.
     It never assumes the transaction aborted.
   - Losing a non-coordinating participant aborts the transaction with error 40197, which is retryable as a whole.

**Guarantees and cost.** Writers on every shard hold normal SQL locks until the distributed commit, so isolation is the same
as on a single database. Readers under RCSI are not blocked. During the commit phase, which lasts milliseconds, a reader
can briefly see one shard committed and another not yet committed. Cost: one extra prepare round trip coordinated by the
service, and locks held on every participant for the duration of the transaction. Single-shard transactions never promote
and are unchanged.

#### Fallback: staged two-phase commit (not needed)

The spike showed that elastic transactions work on Linux and Hyperscale at an acceptable cost, so this fallback will not be
built. It is kept for reference, in case a future deployment cannot use elastic transactions (for example, a mix of Azure SQL
Database and Managed Instance). The
coordinator then runs its own commit protocol. It follows Percolator: the decision is recorded on one participant, the
**primary shard**, so the catalog is not on the commit path and no participant ever needs to roll back a visible write.

```mermaid
sequenceDiagram
    participant C as Coordinator
    participant P as Primary shard
    participant S as Secondary shards
    C->>P: Prepare (lock, validate, stage)
    C->>S: Prepare (lock, validate, stage)
    Note over C: Any prepare failed: abort, discard staged rows, return error
    C->>P: Commit point: insert decision row + apply staged writes (one local transaction)
    C->>S: Apply staged writes (parallel, idempotent)
    C-->>C: Return 200 after every shard has applied
```

1. **Plan.** Assign every entry to its shard (section 3), generate a `TxId`, and choose the primary shard (the one with the
   most entries).
2. **Prepare, in parallel, one local SQL transaction per shard.**
   - Insert a `TransactionLock(ResourceTypeId, ResourceId, TxId, PrimaryShard, ExpiresAt)` row for every entry. A row
     already locked by another transaction fails the prepare.
   - Check `If-Match` and expected versions against the current version, and compute the new versions.
   - Write the fully built wrappers (compressed raw resource plus search and compartment indices) to a `StagedWrite` table,
     and write any compartment pointers.
   - Nothing becomes visible: `Resource`, the search tables, and `Transactions` are untouched.
3. **Abort** if any prepare fails: insert an `Aborted` decision row on the primary, delete the staged rows and locks
   everywhere, and return the failing entry's outcome. Nothing was ever visible, so there is nothing to undo.
4. **Commit point.** On the primary, in one local transaction: insert the `Committed` decision row, run the existing
   `MergeResources` over the primary's staged rows, and delete its staged rows and locks. Once this commits, the
   transaction is committed.
5. **Apply secondaries, in parallel.** Each shard runs `MergeResources` over its staged rows and deletes them and its
   locks in one local transaction. Applying is idempotent: a shard whose staged rows are gone has already applied.
6. **Respond** only after every shard has applied, so the client that sent the bundle always reads its own writes.

**Recovery.** A per-shard watchdog looks for expired locks and reads the decision row on the lock's primary shard:
`Committed` → apply the staged rows (roll forward); `Aborted` → discard them. If there is no decision row, the watchdog
inserts `Aborted`. The decision row's primary key is `TxId`, so a late coordinator commit and a watchdog abort cannot both
succeed: whichever inserts first wins. Rolling forward is not new; `TransactionWatchdog` already rolls forward incomplete
single-database transactions (`TransactionWatchdog.cs:68-92`).

**Surrogate IDs** are reserved when each shard applies (`MergeResourcesBeginTransaction`), not when it prepares. A
reservation held across the prepare phase would keep that shard's `Transactions` row incomplete, and the existing
`TransactionWatchdog` would time it out and advance the visibility watermark past rows not yet written.

**Interaction with other requests.**
- **Writers.** `MergeResources` refuses to write a resource that has a live `TransactionLock` row, so a concurrent
  single-resource write retries and then fails with `409`. This is one index seek per written resource against a
  table that is almost always empty, and locks are held only from prepare to apply.
- **Read by ID / vread.** A read that finds a lock whose decision is `Committed` applies the staged rows first (helping
  the roll forward), so reads by ID never see the transaction partly applied.
- **Search.** Searches do not check locks. A search by another client can see the primary applied and a secondary not yet
  applied, for the duration of the apply phase (one parallel round of local transactions; longer only if the coordinator
  crashes, until the watchdog rolls forward). A single database never shows this. It is the main guarantee this design
  gives up, and the spike must measure how long the window is.

**Cost.** A cross-shard transaction takes three sequential steps (parallel prepare, primary commit, parallel apply)
instead of one, and writes its payload twice (staged, then merged). Single-shard transactions, which are the common case
under patient grouping, do not use this protocol and pay only the lock check.

**Optional optimization: co-locate creates.** Because the home shard is fixed on first write and pointers record patient
membership, the coordinator may place every *new* resource in a bundle on the primary shard, with pointers on the other
patients' shards. A bundle that only creates resources is then single-shard. A Patient created this way is not on its
hash-computed shard, so reading Patient by ID needs a locator fallback, and the re-home job later moves these resources to
their natural shards. Adopt this only if the spike shows that create-only multi-patient bundles are common.

**Alternatives considered for cross-shard atomicity.**
- **Change the runtime environment to get MSDTC** (Windows containers with `TransactionManager.ImplicitDistributedTransactions`).
  Not needed: Azure SQL elastic transactions do not use MSDTC, and Azure SQL Database cannot join an MSDTC transaction in any case.
- **Azure SQL Managed Instance with server trust groups.** Supports elastic transactions from .NET and server-side
  `BEGIN DISTRIBUTED TRANSACTION` over linked servers. Rejected as the shard tier: an instance has far less storage than
  Hyperscale, so many more shards are needed, and it requires VNet-injected instances with peering between them.
- **Deferred visibility in the `Resource` table.** Write the new versions as pending on every shard, then make them
  current once all shards confirm.   This closes the search window above, but it is a large schema and query
    change: a pending state on every row and every `IsHistory=0` query.
  - **Versioned search parameters**. Searches use a consistent snapshot of index versions until every shard
  reports success. This also closes the search window, at the cost of a new versioning concept across all search tables.
  It is the upgrade path if the measured window is not acceptable.
- **Compensating saga.** Undo committed shards on failure. This fails for updates, because the previous version has already
  been overwritten.
- **Rejecting cross-shard transactions.** Simplest. Rejected because customers need
  transactions that span patients.

**Conditional create/update/delete** search before writing (`ConditionalResourceHandler.cs:55`). These checks are already best
effort (`ConditionalUpsertResourceHandler.cs:49-65`). When the criteria are patient-scoped they route to one shard. Otherwise
they broadcast, and the race window widens across shards. This is documented, not newly guaranteed.

### 6. Background operations

| Operation | Sharded behavior |
|---|---|
| `$export` | The orchestrator splits work by `(shard × resourceType × surrogate-ID range)` using `GetResourceSurrogateIdRanges` per shard, the same pattern as Cosmos `FeedRange` export. Output files can carry duplicate reference-type resources from replicas, so reference types are exported from the home shard only |
| `$import` | Processing jobs compute buckets and group resources by shard before calling the bulk merge |
| `$reindex`, bulk delete, `$bulk-update` | Each job works on one `(shard, type, range)`; reference types are processed on the home shard and replicated |
| `$changes` feed | Each shard has its own `ResourceChangeData` stream. The consumer token becomes a vector of per-shard positions, or consumers read each shard's feed separately |
| Watchdogs | `TransactionWatchdog`, invisible-history cleanup, event-log cleanup, defrag and `OrphanCleanupWatchdog` run once per shard, each with its own lease in that shard's `WatchdogLeases`. Job monitoring, geo-replication lag and expired-resource cleanup run once against the catalog; expired-resource cleanup enqueues a bulk delete that already fans out |

**Spike status.** The spike implements only `$import`, bulk delete, single-resource `$reindex` and the watchdogs above.
Until the range-based jobs in this table are built, sharded mode rejects `$export` (including anonymized export), bulk
`$reindex` and `$bulk-update` with `400`, and leaves them out of the capability statement. Before this, they returned `202`
and then failed in the background because `GetResourceSurrogateIdRanges` has no sharded implementation.

### 7. Rebalancing

To move bucket b from shard A to shard B: mark it migrating in the catalog, copy rows (this needs a `BucketId` column on
`Resource`; search rows follow by surrogate ID), dual-write during catch-up, switch the map, increment the map version, and
delete from A. Continuation tokens with an old map version are rejected with a "re-run search" response, the same behavior as
an expired token.

**Existing accounts.** A current single-database account becomes shard 0, owning all B buckets:
1. Add the `BucketId` column and backfill it with the same placement rules. Resources already linked to several patients get
   pointers at this stage.
2. Add shards and move buckets out using the procedure above.

Moving buckets while the account accepts writes is the hard part. The first version may make each bucket
read-only while it moves, which pauses writes for the patients in that bucket only, not for the whole account.

## Alternatives considered

- **Plain hash sharding on `(type, id)`**, as Google and AWS do. This is the simplest placement. Patient grouping looks
  unreliable because data loads out of order, some patient links cannot be resolved at write time, and customers may not
  group their data by patient. This ADR keeps patient grouping because:
  - placement uses only references inside the resource itself, so load order does not matter;
  - links that cannot be resolved at write time fall back to hashing plus pointers, so they are never misplaced;
  - grouping is internal, so customers do not have to group their own data;
  - without grouping, `$everything`, compartment search, SMART patient-scoped apps, and nearly every transaction bundle
    would span shards (section 5).

  Plain hash remains the fallback if the spike shows the bookkeeping for pointers and the locator costs more than it saves.
  The [query study](adr-2611-query-study/README.md) compares the two placements across production, customer and published
  query mixes.
- **Eventually consistent search indexes** (Google, AWS). This would decouple writes from index updates across shards, but
  it gives up read-your-writes for search, which the server provides today. It is not proposed.
- **A sharding layer in front of the FHIR server** (the earlier shim approach). Rejected: it cannot support standard FHIR
  queries on the same endpoint.
- **HorizonDB as a single store.** It has the same 128 TB single-writer ceiling, so it does not remove the need to shard.
  It remains a candidate shard engine.

## Validating patient-centric placement

Patient-centric sharding has been set aside before, for these reasons:

- customers would have to load data already grouped by patient;
- not every resource has a clear reference to a patient;
- shared resources would have to be loaded into every shard;
- references can be chained;
- one resource can reference more than one patient.

The spike must show that each of these is handled. Reasoning alone is not enough. For each concern, the table below gives the design's answer and the evidence the spike must produce.

| Concern | Design answer | Evidence the spike must produce |
|---|---|---|
| Data must be pre-grouped by patient | The server places each resource on its own, from that resource's own references (section 1). It never looks up the Patient or other resources, so load order and file layout do not matter | Load customer-shaped NDJSON through the sharded server's `$import`: Synthea and bulk-export layout, shuffled, with children before their Patients, and nothing partitioned by the client. Report the share of resources that are patient-placed vs hashed, and load throughput against the single-database baseline. Pre-partitioned input is measured only as an optional optimization |
| No clear patient reference (encounter-only, Specimen-only, contained, absolute or foreign URL, a Patient that arrives later) | Hashed by `(type, id)`. Compartment membership in FHIR is defined only by direct references, so these resources are in no patient compartment and compartment search stays correct. Absolute-URL Patient references get pointers so `?subject=Patient/X` still finds them. Cross-patient search reaches the rest by broadcast | Every such resource in the test dataset is found by every query that the single database returns it for |
| Shared resources must be in every shard | Only reference types whose volume does not grow with patient count are replicated. They are written synchronously to every shard; a failed replica write is queued for repair and never fails the client write. Backlog and lag are reported as metrics | Replica lag and repair backlog stay near zero under the write mix. Reference-type chains return the same results as the single database |
| Chained references and `_has` | Chains stay local when the target is co-located or replicated. Otherwise the coordinator resolves the inner query across shards first and rewrites the outer query as an id list, capped at 10,000 intermediate ids (section 4) | Chains and reverse chains whose hops cross shards return the same results as the single database. Report how often the cap is hit |
| A resource references several patients | A compartment pointer goes on each secondary patient's shard (section 1). The invariant is that pointers are a superset of actual memberships | The test dataset is deliberately cross-patient: at least 15% of compartment resources reference two or more patients, at least 30% of patients have inbound pointers, and Groups have up to 10,000 or more members. Updates add and remove secondary patients. Queries for secondary patients return the same results as the single database. Report pointer fan-out (p50, p99, max) and the latency of pointer-path searches |
| Conditional and `urn:uuid` references in transactions | Placement uses the resolved Patient id | Transaction bundles that use these reference forms place resources correctly, and reading them back returns the same results as the single database |

**Differential correctness is the acceptance gate.** The same dataset is loaded into the sharded deployment and into a single-database baseline. A query corpus then runs against both and the full result sets are compared: ids, versions, totals, includes, and order when the query sorts. The corpus covers:

- compartment search and `$everything` for primary and secondary patients
- resources with no clear patient
- cross-shard chains and `_has`
- `_include` and `_revinclude`
- `Group?member`
- sort and paging
- counts
- history
- conditional writes
- transaction bundles

The full R4 end-to-end search, CRUD, and bundle suites must also pass against the sharded server. A difference is either a bug or an explicitly documented `NotSupported` behavior.

**Spike result.** On the dev environment (2 Hyperscale shards vs. one database, about 1.56 million resources after the
cross-patient load and a second load of mixed transaction and update bundles), all 599 corpus queries across 15
categories returned the same results as the single database. Tie order among equal sort values and server-assigned ids
were compared as sets. Bugs found during the dev runs, all fixed: `_sort` reading the sort column twice,
string sort ignoring the collation, include continuation pages not completing across shards, decimal precision lost in
include completion, the inner-first chain cap rejecting queries with a small outer side, and pointers left behind by
failed update bundles. Against 3 local shards, the R4 end-to-end suites had 8 failures beyond the single-database run,
all expected: 6 `:iterate` include tests, a too-many-parameters `POST` search that returns `200`, and an export
permission test that gets `400` because export is disabled (section 6).

**Accepted `NotSupported` behaviors (v1).** These differences from a single database were reviewed and accepted for the
first version. Each returns an error or a warning, or is documented, rather than silently returning wrong results:
- include `:iterate`, reverse include completion beyond the remaining include capacity, the 100,000 `$includes` match cap
  and the 100,000 wildcard `_revinclude` key cap;
- the inner-first chain and `_has` cap: `400` above 10,000 intermediate ids when the outer side is not small;
- multi-parameter, relevance and vector `_sort`;
- an approximate `$includes` count, possible duplicates across `$includes` pages through two include parameters, and no
  continuation for wildcard `_revinclude`;
- under SMART fine-grained access control, cross-shard includes and chain matches are withheld with a warning;
- a `POST` search with too many parameters returns `200` instead of `400`;
- `$export`, `$bulk-update` and bulk `$reindex` are disabled (`400`) until the range-based jobs in section 6 exist.

### Design review concerns (December 2026)

A team design review raised these objections to patient-centric sharding. Each is answered below. Gaps are listed with
the work that closes them.

| Concern raised | Answer | Status |
|---|---|---|
| Patients reference other patients (`Patient.link`, `RelatedPerson`, `Person`) | All three are in the R4 Patient compartment (`link`, `patient`, `patient`). Each extra patient gets a compartment pointer. `Patient.link` writes `(B, Patient, A, bucket(A))` on B's shard (section 1) | Addressed. `Patient.link` and secondary-patient queries are in the differential corpus |
| `Group` and `List` hold many patients | Groups and Lists are placed once, on one home shard. One pointer row is written per member on another shard. This is the same row count as today's membership index, not a copy of the resource. The cross-patient test dataset includes large Groups | Addressed |
| `Appointment`, `Encounter`, `Provenance`, `AuditEvent` can reference several patients | Each is placed by its primary patient. Pointers are written for the others. Provenance and AuditEvent are in the compartment through `patient` | Addressed |
| Writing a multi-patient resource to several shards needs a cross-shard transaction, and duplicates data | Nothing is duplicated except the small reference types. A multi-patient write is one resource write on its home shard, plus pointer writes ordered so that pointers are always a superset of memberships. This is a business-level protocol with no distributed transaction (section 1). Elastic transactions are used only for transaction bundles that span shards (section 5) | Addressed. In the full-size load (343.5 million resources, 10 shards) the 5.5 million pointers verified exact, with 0 orphans |
| Chains (resource → resource → patient) cannot be placed on load | Placement never follows chains. A resource with no direct patient reference is hashed by `(type, id)`, exactly as in generic sharding. It is in no compartment, matching single-database semantics. Cross-shard chains resolve inner-first (section 4) | Addressed. The inner-first cap of 10,000 ids is a v1 limit. A generic-sharding coordinator would move up to about a million ids per hop. Raising the cap is an open question |
| Some customers link patients through extensions, and the links can be close to half of all data | Extension links are not compartment references, so these resources hash generically and cross-patient queries over them broadcast. Linkage and Device already use **placement rules**: a search parameter whose Patient reference sets placement. **Gap:** placement rules must accept customer-defined search parameters, so such a customer can opt their link paths in to co-location | Gap. Make placement rules configurable per account, including custom search parameters |
| Generic sharding is simpler, and every exception defeats patient-centric sharding | The design is already the hybrid that was suggested in the review: generic `(type, id)` hashing is the default for anything without a direct patient reference. Co-location is an opt-in on known paths: the compartment definition plus configured placement rules. No resource is ever misplaced; at worst it is reached by broadcast or through a pointer. Plain hash remains the fallback (Alternatives) | Addressed by design |
| Routing should be one shard or all shards, never "some" | Unanchored searches broadcast to all shards. Single-patient searches go to the patient's shard, plus a follow-up only to the shards that its pointers name. These follow-ups are batched per shard, so they are bounded by N. The "some shards" case exists only for patients with inbound pointers, and its correctness was verified in the differential corpus. In the full-size load, 0.7% of resources had more than one patient, and pointer fan-out per patient was p50 5, p99 91, max 153 pointers. The pointers are batched per shard, so a search touches at most N shards | Partly addressed. Fall back to broadcast above a threshold if fan-out is high |
| Targets of 32–64 shards, each on dedicated vCores; elastic pools are not suitable | The design does not depend on pools; each shard is an independent Hyperscale database. Under independent shard latencies, broadcast median latency equals the single-database p97.8 at N = 32 and p98.9 at N = 64. Correlated latency across shards, as noted in the review, reduces this amplification | Gap. The spike measured 2 and 10 shards. Fan-out cost, catalog load and connection counts at 32–64 shards are untested |
| Rebalancing needs shardlets | Buckets are shardlets: 16,384 virtual buckets map to shards in the catalog, and a bucket moves with all its resources. The same mechanism serves patient-placed and hashed resources (section 7) | Designed, not built. Online bucket moves are the main remaining engineering risk |
| Loading a petabyte in about a week | Both generic and patient-centric sharding scale load with shards: each shard has its own log rate. In the full-size test the sharded deployment loaded about 6.6K resources per second against about 3.5–4.5K for a single HS80. Shard CPU stayed under about 20%, and the limit was the app tier | Partly addressed. One petabyte in a week needs about 100 times that throughput. Measure per-shard and per-app-replica import scaling |

Two of the review's points change the plan (see the open questions and next steps):
1. **Customer-configurable placement rules.** This is the opt-in co-location paths suggestion. Placement rules accept custom search parameters,
   and changing them applies only to new writes. Existing resources move through the re-home job.
2. **Scale validation at 32–64 shards** before committing to the design, including the tail-latency model under
   correlated load.

## Full-size experiment results (December 2026)

The spike was run at full size against a single-database baseline with equal vCores. Both environments have since been
torn down; all run data (harness results, Query Store, logs, metrics and configuration) was archived first.

| | Sharded | Baseline |
|---|---|---|
| Databases | Catalog HS_Gen5_2 + 10 × HS_Gen5_8 shards (82 vCores) | 1 × HS_Gen5_80 (80 vCores) |
| App tier | Container Apps, 8 replicas × 4 vCPU / 8 GiB | Same |
| Data | 343.5 million resources, about 1 TB, deliberately cross-patient and loaded unsorted | Same dataset |
| Image | `852f29188`, schema 126 (rerun after fixes; first run on `c51c7f26d4b3`) | Same |

The harness ran two load sweeps, 300 s per step, at concurrency 32–512. Sweep A is a realistic mix of 30 call types with
5% or 20% cross-shard transaction bundles. Sweep B is reweighted toward secondary-patient and pointer-path queries. Responses
`408` and `409` were counted as errors and not retried.

**Correctness.** The differential corpus returned the same results as the single database at full size: 489 of 489
queries on data the load sweeps did not touch. Two mismatches were traced to a harness write that changed one
Observation on the baseline only, so both servers were correct for their own data. Every sweep step had 0 bundle-span
mismatches. The 5.5 million compartment pointers verified exact, with 0 missing and 0 orphans.

**Load.** The sharded deployment loaded about 6.5–6.7K resources per second against 3.5–4.5K for the baseline. Shard
CPU stayed under about 20%; the app tier was the limit.

**Throughput.** Successful requests per second after the fixes:

| Mix | c32 | c64 | c128 | c256 | c512 | Sharded / baseline |
|---|---|---|---|---|---|---|
| Sweep A, 5% cross-shard: sharded | 20.4 | 21.4 | 22.4 | 22.8 | 24.3 | 0.26–0.38× |
| Sweep A, 5% cross-shard: baseline | 53.7 | 65.0 | 82.2 | 86.5 | 78.8 | |
| Sweep A, 20% cross-shard: sharded | 16.7 | 21.0 | 18.4 | 21.0 | 23.1 | 0.22–0.34× |
| Sweep A, 20% cross-shard: baseline | 59.4 | 70.4 | 84.3 | 81.8 | 67.2 | |
| Sweep B (pointer stress): sharded | 12.7 | 14.7 | 14.3 | 15.5 | 19.4 | 0.12–0.14× |
| Sweep B (pointer stress): baseline | 93.9 | 118.0 | 109.8 | 126.8 | 137.7 | |

The fixes below raised sharded throughput by 8–51% on Sweep A and by 29–75% on Sweep B at c32–c128.

**Latency by call type** (sharded p50 / baseline p50 at c32, Sweep A 5%):
- **Parity (0.9–1.5×):** read by id, create and update, same-shard and cross-shard transaction bundles, Group and
  participant changes. Single-shard work behaves like a smaller single database.
- **Moderate (2–4×):** compartment search, `$everything`, sort, count, identifier lookup, `Patient.link`, narrow code
  and date search. These pay one broadcast or one pointer hop.
- **Severe (7–36×):** `_revinclude` onto Coverage (36×), Observation `_include` of subject (32×), secondary-patient
  compartment search (23×), Coverage by subscriber (14×), external-reference search (11×) and `Group?member` (8×). These
  combine a broadcast with pointer follow-ups or cross-shard include completion. At c512 the worst of them still time out
  or fail for 14–99% of calls. These runs measured the sequential include walk. Include completion now runs in parallel
  (section 4) and these cases need to be re-measured.

**Why.** Two effects explain most of the gap:
1. **Broadcast fixed cost.** A cross-patient search runs on 10 databases instead of one. Total index work is similar, but
   parse, compile, plan and per-query overhead is paid 10 times, and at equal vCores that capacity is not available to other
   requests.
2. **Skew.** The hottest shard ran at 94–100% CPU from c32 onward while the shard mean was 59–96%, so one shard set the
   throughput ceiling. Part of this was a harness query that always read the same 20 patients, but the pattern appeared at
   every concurrency.

**Cross-shard transactions.** In the full-size mixed load, cross-shard bundles ran at 0.9× the baseline's p50 at c32: the
extra round trips measured on dev (see Performance trade-offs) were hidden by queueing.

### Findings

The full-size runs found 13 issues; 12 are fixed on `feature/patient-centric-sharding`.

| Finding | Applies to | Fix |
|---|---|---|
| `ObservationBySubjectCodeDate` slow at high concurrency (p50 69 s at c512) | Sharded | Open |
| Compile storm on the all-types Patient compartment query for pointer shards | Sharded | `671dac9b0` |
| Pointer-shard patient search chose a row-goal plan | Sharded | `9b0a6d941` |
| Cancel or timeout during `MergeResources` left an open transaction on a pooled connection; the heartbeat blocked behind it | Main | `d9d783f1d`, `6c28b35bc` |
| Deadlock (1205) inside a transaction bundle returned `500` | Main | Fixed; now `409` |
| Locator touch query scanned | Sharded | Schema 126 (`4ce81db57`) |
| 60 s elastic transaction timeout aborted same-shard bundles at c512 | Sharded | 120 s, `408` (`17424a1b8`) |
| Distributed transaction cancelled (1206) without a timeout returned `500` | Sharded | Retry, then `409` (`3e639b4c4`) |
| Retry of a throttled (`429`) bundle entry reused consumed request and response streams | Main | `77beb24c2` |
| Enlisted shard sessions stayed open 5–6.5 minutes after the client disconnected | Sharded | Unenlist on completion (`d849e3b7c`) |
| A shard reached its 800-worker limit (Msg 10928) at c512 | Sharded | `SqlServer:Sharding:ShardMaxPoolSize` (`335848b90`) |
| Type-scoped date searches skipped the bounded date-range rewrite and scanned millions of rows | Main | `06036c881` |
| Harness computed the expected bundle shard span from the wrong patient | Harness | Fixed in the harness |

Seven issues apply to today's single-database server, independent of sharding: four are fixed (the open-transaction
leak, the deadlock `500`, the throttled-retry streams and the date-range rewrite), two are open (a row-goal plan that makes
`Observation?subject=X&_count=1` take about 170 s at scale, and `$import` dropping or duplicating NDJSON lines that span
multi-byte UTF-8 boundaries), and one is unconfirmed (`$import` read phase not retrying execution timeouts).

### Conclusions

- Patient-centric placement is **functionally correct** at 1 TB on a deliberately messy, cross-patient dataset, and
  cross-shard transactions work through elastic transactions with no partial outcomes.
- It **removes the 128 TB ceiling**, loads faster than one database, and keeps writes, reads by id and transactions at
  parity.
- At equal vCores it delivers **0.26–0.38× the baseline's throughput on a realistic mix and 0.12–0.14× on a pointer-heavy
  mix**. Cross-patient search with includes, revincludes or pointer follow-ups is 7–36× slower at the median.
- The direction stands, but this ADR should not be accepted for production until cross-patient cost per vCore improves
  materially, 32–64 shard behavior matches the tail-latency model, and online bucket moves work.

## Performance trade-offs vs. a single SQL database

| Workload | Effect |
|---|---|
| Single-patient reads and searches, `$everything`, SMART patient apps | Same or better, because each shard is smaller |
| Selective cross-patient search (code, location, provider) | About N times the per-query fixed cost, plus tail-latency amplification: broadcast time is distributed as F^N, so at N = 10 the median equals the single-database p93. Total index work stays about the same because each shard holds 1/N of the data. Measured at N = 10: p50 2–4× the baseline for plain broadcasts, 7–36× with includes, revincludes or pointer follow-ups |
| Overall throughput at equal vCores (measured, 10 shards) | 0.26–0.38× the single database on a realistic mix, 0.12–0.14× on a pointer-heavy mix. The hottest shard saturates first |
| Broad scans, `_total=accurate`, analytics-style search | Parallelism across N shards can make these faster than today |
| Writes | Single shard, roughly the same as today (measured 0.9–1.0× p50 at c32); reference-type writes cost N; writes that add a second patient add one pointer write. Bulk load was about 1.6× faster than one database |
| Single-patient transaction bundles | Same as today (atomic on one shard) |
| Cross-shard transaction bundles | Atomic through elastic transactions, with locks held on every participant until commit. Measured cost: about 1.45 times single-shard `MergeResources` latency (p50 21 → 31 ms) and twice the lock hold time; simple two-row transactions add about 8–10 ms at p50. End to end on the dev environment (2 Hyperscale shards vs. one database), a warm two-entry cross-shard bundle took p50 172 ms vs. 85 ms. Per-call SQL latency was the same (about 5 ms). The extra time came from about 5 more round trips (locator, pointer and home-shard lookups; 25–35 ms), opening, enlisting and promoting the second shard's connection (15–20 ms), and the two-phase commit (about 22 ms). Mixed cross-shard bundles from the dev write tests (creates, conditional references and updates) took p50 630 vs. 429 ms |
| Read by client-assigned ID for compartment resources | Up to 2 hops (locator) |

## Status
Proposed. The full-size spike is complete (see Full-size experiment results). Acceptance waits on the gating work in
Next steps.

## Consequences

### Positive
- Removes the 128 TB per-database ceiling while reusing the existing SQL provider, schema, and query generator on each shard.
- Patient-centric workloads scale linearly, and most chains and includes stay local to a shard.
- Engine-agnostic: the coordinator lives above `ISearchService`/`IFhirDataStore`, so a shard could later use a different engine
  such as HorizonDB or PostgreSQL.

### Negative / risks
- Every cross-patient search fans out, which multiplies DTU/vCore cost by about N for selective queries and amplifies tail latency.
  At 10 shards and equal vCores this cut overall throughput to 0.26–0.38× of one database on a realistic mix.
- Load skew matters more than total vCores: one hot shard saturated at 94–100% CPU while the mean was far lower, and a single
  shard hit its worker limit. Per-shard connection pools (`ShardMaxPoolSize`) and MAXDOP need tuning per deployment.
- Distributed transactions add new failure modes. The spike found and fixed enlisted sessions left open after client
  disconnect, and cancelled distributed transactions (1206) that needed retry handling.
- Reference-type replicas are written synchronously, but a failed replica write is repaired in the background. Until it is repaired, a join against that replica can return stale results.
- Cross-shard transactions depend on elastic transactions from .NET on Linux against Hyperscale. The spike proved that this
  works, but the documentation still describes only .NET Framework, so Azure SQL team support must be confirmed.
- Cross-shard transactions hold locks on every participant across extra round trips, so contention on hot resources gets worse.
- Compartment pointers and the re-home job add bookkeeping: pointer ordering, a sweeper, and drift after patient merges.
- Operational surface grows: N databases to provision, upgrade, back up, and keep geo-replicated; shard-aware monitoring is needed.
- Dictionary ID synchronization and schema orchestration across shards are new failure modes.

### Open questions
1. Which resource types are replicated reference types, and is eventual consistency for them acceptable to customers?
2. Will the Azure SQL team support elastic transactions from `Microsoft.Data.SqlClient` on .NET on Linux against Hyperscale,
   given that the documentation still describes only .NET Framework? The spike showed that this configuration promotes and
   commits, with `MergeResources` running inside the scope, and that faults never leave a partial outcome. Database failover
   during commit is still untested.
3. Should server-assigned IDs encode the bucket (a behavior change visible to clients)?
4. How often are resources re-assigned to a different patient (merges, `Patient.link`, corrections)? This sets the re-home
   job's load and how far data drifts.
5. What fraction of production searches are single-patient vs. cross-patient (from search telemetry)? This sets the real cost of broadcast.
   *Studied in the [query study](adr-2611-query-study/README.md). It finds that this fraction matters less than whether
   bundles are single-patient and how cheaply a read by id finds its shard. Its proposed ADR updates are not yet applied.*
6. What fraction of transaction bundles span patients or update reference types? This sets the expected load of distributed
   commits and their lock contention.
7. What fraction of resources belong to more than one patient, and how much Linkage data do large customers have? This sets
   the pointer volume and which placement rules to ship.
8. Should accounts be able to configure placement rules, including rules on custom search parameters, so that
   customer-specific link paths (for example, extension-based patient links) are co-located instead of hashed?
9. Should the 10,000-id inner-first cap for chains and `_has` be raised toward the roughly one million ids that a
   coordinator can move per hop in about a second? Raising it trades memory and latency for fewer `400` responses.
10. Above what pointer fan-out should a patient-scoped search broadcast to all shards instead of following its pointers?
11. How much customer data references patients only by identifier (logical references), and with which identifier systems?
    This decides whether to build identifier placement (section 1), which systems to configure by default, and whether
    `$everything` should optionally include identifier-referenced resources.

### Next steps
1. **Spike (done; see Full-size experiment results).** Built on 2–3 local shards, then validated on 2 and 10 Hyperscale
   shards against a single-database baseline with about 1 TB of cross-patient data.
2. **Elastic transaction spike (done: go; see section 5).** Remaining: failover injection and confirming support with the
   Azure SQL team. Original scope: run the
   Linux container image against two Hyperscale databases on one logical server, then on two servers joined by a
   communication link. Run a `TransactionScope` around `MergeResources` on both. Inject faults: kill the client before and
   after `Complete()`, and fail over one database. Measure latency and lock duration against single-shard transactions, and
   confirm with the Azure SQL team that this configuration is supported.
3. Analyze telemetry for the single-patient vs. cross-patient search mix and for transaction bundles that span patients.
   (Done for the search and bundle mix; see the [query study](adr-2611-query-study/README.md).)
4. Write companion ADRs: raw resource and history offload to Blob; catalog dictionary synchronization.
5. Validate at 32–64 shards: broadcast latency against the F^N model under correlated load, catalog and connection
   load, and import throughput per shard and per app replica.
6. Design account-configurable placement rules, and how the re-home job applies a rule change to existing data.
7. Port the four fixes that apply to today's single-database server (open-transaction leak, deadlock `500`, throttled
   bundle retry, type-scoped date range), and fix the two open ones (row-goal plan for `subject` with `_count=1`, and
   `$import` multi-byte line splitting).
8. Reduce cross-patient cost per vCore before any acceptance decision: lower per-shard fixed cost (plan reuse, smaller query
   shapes), batch pointer follow-ups further, prune broadcasts with placement rules, and fix the open
   `ObservationBySubjectCodeDate` plan.
9. Address skew: tune `ShardMaxPoolSize` (suggested starting point 40–50 for 8 pods on 8-vCore shards) and shard MAXDOP
   (2–4), and evaluate hedged reads.
10. Re-run the severe include and revinclude cases with parallel include completion, and report the over-fetch cost
    (rows read per page) alongside the latency.
11. Build online bucket moves and the re-home job (section 7), the main remaining engineering risk.
