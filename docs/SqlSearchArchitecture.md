# SQL Server search architecture

The SQL Server backend compiles shared search expressions into a search plan, and the plan into SQL statements.
The [search architecture](SearchArchitecture.md) describes extraction and shared expression parsing.
The [SQL Server search flow](flow%20diagrams/search-sql-server.md) shows query execution and result construction.

## SQL generation

`SqlServerSearchService` compiles each search in phases:

1. `SearchPlanner` turns a Core expression and `SearchCompilationInput` into a `SqlSearchPlan`.
   The plan specifies the resource types, versions, surrogate ID range, filter, order, page, includes, and projection.
2. `ISearchStatementExecutor` chooses a physical strategy for each attempt. The service calls `SearchSqlEmitter`
   with that strategy and the plan to produce a `SearchStatement`.
3. `SqlSearchStatementExecutor` runs the batch. `SearchRowReader` reads each row in projection order.

`Matched` selects resource keys. The first positive index predicate can supply those keys.
`SemiJoin` checks additional index predicates with `EXISTS`. If SQL Server cannot produce a query plan
(error 8623), `KeyJoin` joins those indexes on distinct keys instead. A negative predicate uses `NOT EXISTS`,
so a resource with no row for that parameter can still match. A chain checks each target through
`dbo.ReferenceSearchParam` and applies the target's access restrictions there.

`Matched` filters versions and excludes hard-delete markers before `Fetched` limits the page.
`Fetched` requests one extra key to detect a next page. For includes, the first statement stores these keys
in `@FilteredData`. The second reads `PageMatches`, which excludes the extra key before it follows references.
`KeysOnly` returns `NULL` in the resource body column.

A plan whose filter cannot match, such as a search for two different resource types at once, returns an empty
result without a statement.

Three searches bypass the emitter. A read by ids of one resource type goes to the data store. A first page
filtered by one token parameter over one resource type runs `dbo.GetResourcesByTokens`. A background job that
passes a surrogate id range runs `dbo.GetResourcesByTypeAndSurrogateIdRange`.

### Query shape comments

Each statement carries a comment with the value-free FHIR query shape, the plan hash, and the statement name:

```sql
SELECT /* fhir=Patient?birthdate&name plan=<plan-hash> stmt=page */ ...
```

`stmt` is `page`, `count`, `match`, or `includes`. A search with includes has a `match` statement that stores
the page of matches and an `includes` statement that reads the result, and both carry the comment. The comment
follows `SELECT`, or `WITH` in the `match` statement. No comment is prepended to the batch or appended after a
statement, so Query Store keeps the comment and the slow-query text lookup can match the statement.

When SQL query-plan reuse is disabled and the statement has parameters to hash, the parameter hash comment
follows:

```sql
/* HASH <parameter-hash> params=@p0,@p1 */
```

The plan hash identifies the shape of the plan and the types of its parameters. Parameter values and the FHIR
query shape do not change it. To replace the statements of a plan, create a stored procedure named
`dbo.CustomQuery_v2<plan-hash>` that takes the parameters of the statement. The search then runs the procedure
instead. The search logs the hash of each statement as `SQL Search Service query hash`. A procedure named
`CustomQuery_<hash>` without the `v2` prefix was created for the previous SQL generator. Such a procedure is
never used, and the search logs a warning that names it.

With query-plan reuse enabled, identical plans and FHIR query shapes produce identical SQL across
parameter-value and input-name-order changes. Different FHIR query shapes produce different SQL text and may
use separate plan-cache entries even with reuse enabled.

`SearchOptionsFactory` creates the shape from the search scope and the parsed query parameter names
already supplied to the search pipeline. Ordinary searches use `Patient?...`, history searches use
`Patient/_history?...`, and compartment searches omit the compartment ID and use
`Patient/$compartment/Observation?...`. Names are sorted using ordinal ordering and repeated names are retained,
so changing parameter values or query-string order does not change the annotation. Parameter values and
compartment IDs are never included. Unsafe comment and control characters are replaced. Output longer than 1024
characters is truncated to 1023 characters plus `~`.

This SQL generation path is used by ordinary, compartment, and history searches, including the internal
search phases used by Patient `$everything`. The annotation describes the generated target-resource query
shape. It does not attempt to identify the originating HTTP operation. Include and reverse-include syntax is
preserved when those parameter names are present.

## Calendar-date equality

`FhirSqlServer:EnableScalarTemporalEqualityRewriter` optimizes full UTC-day equality for built-in calendar-date search parameters.
It requires `FhirServer:CoreFeatures:EnableSearchParameterTemporalClassification` before definitions initialize.
Both flags default to `false`. Their environment variables are `FhirSqlServer__EnableScalarTemporalEqualityRewriter`
and `FhirServer__CoreFeatures__EnableSearchParameterTemporalClassification`.
Restart after changing these settings. Derived `TemporalType` metadata is not serialized, and existing definition instances retain their classification on reload.
If scalar optimization is enabled without classification, the server logs a startup warning and uses existing SQL.

Eligibility requires `IsSystemDefined`, search type `Date`, no components, and `TemporalType.Date`.
Homogeneous date unions qualify, including built-in birthdate expressions.
`ClaimResponse.payment.date` qualifies in R4, R5, and STU3. `Basic.created` qualifies in R4 and STU3, but is `dateTime` in R5.
Custom definitions and `DateTime`, `Instant`, `Period`, `Timing`, `Mixed`, or `Unknown` classifications do not qualify.

The short-date branch uses `IsLongerThanADay = 0 AND EndDateTime = endOfDay`.
With default overlap semantics, a disjoint OR branch retains month/year rows and their existing endpoint predicates.
`EnableFhirDateContainment` still selects containment semantics independently.
Partial query precision, timestamps, and range or approximate operators keep their existing paths.
No temporal union, schema change, reindex, or result-set change is required.
See [the scalar temporal equality ADR](arch/adr-2605-scalar-temporal-equality-rewriter.md) for the invariant and rollout limits.

## Instant date predicates

`FhirSqlServer:EnableInstantDateTimeRewriter` enables single-column date predicates for model-proven FHIR `instant` search parameters.
The setting defaults to `false`. Its environment variable is `FhirSqlServer__EnableInstantDateTimeRewriter`.
It also requires `FhirServer:CoreFeatures:EnableSearchParameterTemporalClassification` to be enabled at startup
(environment variable `FhirServer__CoreFeatures__EnableSearchParameterTemporalClassification`).
If the SQL setting is enabled while Core classification is off, the server logs a startup warning and uses
the existing SQL. The settings are independent of `EnableFhirDateContainment` and `EnableScalarTemporalEqualityRewriter`.

The instant converter creates equal UTC `Start` and `End` values, including fractional seconds.
The date row generator passes both endpoints through the precision-7 table-valued parameter (TVP).
Merge SQL stores them in `StartDateTime` and `EndDateTime` as `datetime2(7)`.
The rewrite substitutes `StartDateTime` for `EndDateTime` in eligible predicates.
Operators, boundaries, Boolean structure, and chain scope stay unchanged.

Eligibility requires a system-defined scalar date parameter with derived `TemporalType.Instant` metadata
whose complete definition is a resource-qualified property path, not a union.
Core [classifies temporal types during definition loading](SearchArchitecture.md#derived-temporal-type-metadata)
using the active FHIR model. The SQL rewriter consumes that result rather than walking model metadata per query.
The model must resolve every property with exact casing, without choices or mixed types, to a terminal `instant`.
For example, the built-in `Slot-start` parameter uses `Slot.start`.
An instant-valued path alone does not establish eligibility. The path must belong to a qualifying built-in search parameter.
The query literal's precision does not establish eligibility.

Custom parameters retain their existing SQL and are not classified, even when their current path resolves to `instant`.
Mutable definitions can leave stale definition caches and index rows on other instances.
Dates, dateTimes, Periods, composites, unresolved paths, unions, functions, and casts also retain their existing SQL.
Even homogeneous instant unions are excluded: shared type knowledge is broader than this optimization's policy.
An unclassified definition remains `Unknown` and is not rewritten. If the classifier's supported expression
grammar expands in the future, SQL eligibility must be reviewed separately rather than inferred from the leaf type alone.

`InstantDateTimeRewriter` runs after the bounds of one parameter are combined and before bounded-range expansion.
For example, `Slot?start=ge2026-10-01&start=lt2026-10-02&schedule.actor=Location/example` keeps its combined date range but uses `StartDateTime` for both bounds.
That range no longer needs separate predicates for short and long periods. The actor chain does not change.

This optimization changes SQL predicates only. Both stored columns and all existing indexes remain.
It requires no schema migration or reindexing and does not change Cosmos DB queries.
