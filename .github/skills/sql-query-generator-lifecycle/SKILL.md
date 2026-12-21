---
name: sql-query-generator-lifecycle
description: TLA+ model, bound to the C# by TlaLink, of how SqlQueryGenerator and the SQL Server search rewriters build the CTE chain of a search (the input of each CTE, regular and SMART scope unions, split filters, chains, :missing and :not seeds, Sort, _include and $includes). Use before changing SqlQueryGenerator (VisitSqlRoot, VisitTable, the HandleTableKind* handlers, union generation), IncludeSqlWriter.AppendInclude, ResourceVersionSqlWriter.AppendDeletedClause, ConcatenationRewriter, MissingSearchParamVisitor, ResourceColumnPredicatePushdownRewriter, SearchParamTableExpressionReorderer or the $includes checks in SqlServerSearchService.SearchAsync, and whenever this model's TlaLink or TLC check fails.
---

# SQL query generator CTE lifecycle

`SqlQueryGenerator.VisitSqlRoot` turns the table-expression list built by the rewriters into a chain of CTEs (`cte0`, `cte1`, ...). Each CTE must read the right earlier CTE, select only columns that CTE projects, and pass on every restriction the search asked for. A union is one list entry but emits several CTEs, and the `_include` boundary rewinds the CTE counter, so the right input depends on everything emitted before. Unit tests cover the shapes someone thought of. The model covers every shape within its bounds.

- `formal/SqlQueryGeneratorLifecycle.tla`: one behavior is one search. `Init` picks an input shape and `RunAll` compiles it in the order the C# emits CTEs. The invariants then judge the CTE log: each CTE's id, statement, projected columns, the CTEs it reads, and the restrictions its rows satisfy.
- TlaLink (annotation version 4) binds 54 operators to the C# member, and usually the exact statement or condition, they model. When a bound statement changes, the link check fails until someone rereads the operator.
- The bindings live only in `@link` comments in the model. Keep the C# free of them: `git grep -n "@link" -- '*.cs'` must print nothing.

**Why TLA+/TLC and TlaLink.** The defects here are orderings over shared cursor state (`_tableExpressionCounter`, `_cteInput`, the union, sort and replay flags), across many list shapes. A model checker enumerates every shape within the bounds. TlaLink keeps the model tied to Roslyn symbols and statement tokens, so edits to bound statements fail a check instead of drifting silently (changes to unbound lines still require reading the coverage table below).

## Coverage and sync commit

The model was confirmed against `151f21515` plus the change that adds this skill (PR #6111). That change introduced the single `_cteInput` cursor in `SqlQueryGenerator.VisitTable` and the fixes the mutations below re-create.

The sync commit is the commit that added this file. To list covered code changed since then:

```bash
sync=$(git log --diff-filter=A --format=%h -1 -- .github/skills/sql-query-generator-lifecycle/SKILL.md)
git diff --stat "${sync:-151f21515}" -- \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/QueryGenerators/SqlQueryGenerator.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/QueryGenerators/IncludeSqlWriter.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/QueryGenerators/ResourceVersionSqlWriter.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/ConcatenationRewriter.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/MissingSearchParamVisitor.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/NotExpressionRewriter.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/ResourceColumnPredicatePushdownRewriter.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/Expressions/Visitors/SearchParamTableExpressionReorderer.cs \
  src/Microsoft.Health.Fhir.SqlServer/Features/Search/SqlServerSearchService.cs
```

Move the sync point forward only after you have done three things at the new commit: both checks below pass, you have reread every bound member that changed, and the model still describes it. Then replace the `sync=` line with `sync=` followed by that commit's hash.

If a diff touches any member below, run both checks before merging. Paths are relative to `src/Microsoft.Health.Fhir.SqlServer/Features/Search/`.

| File | Members | Model operators |
| --- | --- | --- |
| `Expressions/Visitors/QueryGenerators/SqlQueryGenerator.cs` | `_tableExpressionCounter`, `VisitSqlRoot` (remaining CTE, `_include` boundary replay), `VisitTable` (`_cteInput`, `_startsUnionLeg`, chain indexes, Concatenation body, Include scope/sort args), `RestrictingPredecessorIndex`, `FindRestrictingPredecessorTableExpressionIndex`, `IsInSortMode`, `AppendIntersectionWithPredecessor` (3 parameters), `HandleTableKindNormal`, `HandleTableKindChain`, `HandleTableKindAll`, `HandleTableKindNotExists`, `HandleTableKindSort`, `HandleTableKindTop`, `HandleParamTableUnion`, `AppendNewSetOfUnionAllTableExpressions`, `AppendSmartNewSetOfUnionAllTableExpressions` | `CteCounter`, `CteInput`, `RestrictingPredecessorIndex`, `FindImpl`, `IsInSortMode`, `IntersectWithPredecessor`, `RootReplay*`, `ReplayWithoutSort`, `ReplayRestoreSort`, `RootRemaining*`, `Union*`, `Smart*`, `ChainJoinsCteInput`, `*Predecessor`, `JoinOnChainTarget`, `ConcatJoinsLikeFirstHalf`, `NotExists*`, `IncludeScopeCte`, `IncludeUnionSortValue`, `SortVisited`, `TopSetsMainSelect`, ... |
| `Expressions/Visitors/QueryGenerators/IncludeSqlWriter.cs` | `AppendInclude` (the `:iterate` source CTE), `AppendLimit`, `AppendUnionAll` | `IncludeLimitCte` (plus `ILH`, `IUH`) |
| `Expressions/Visitors/QueryGenerators/ResourceVersionSqlWriter.cs` | `AppendDeletedClause` | `DeletedClause` (bound at `HandleParamTableUnion` call site) |
| `Expressions/Visitors/ConcatenationRewriter.cs` | `VisitSqlRoot`, `ConcatenateUnionLegs` | `SplitCarrier`, `SmartLegs` |
| `Expressions/Visitors/MissingSearchParamVisitor.cs` | `VisitSqlRoot` | `SeedAllT` |
| `Expressions/Visitors/NotExpressionRewriter.cs` | `VisitSqlRoot`, `VisitTable` | Pipeline order & `:not` seed shape (`NotExistsH`) |
| `Expressions/Visitors/ResourceColumnPredicatePushdownRewriter.cs` | `VisitSqlRoot` | `AllT`, `SeedAllDropped` |
| `Expressions/Visitors/SearchParamTableExpressionReorderer.cs` | `VisitSqlRoot` | `ChainsBeforeSort` |
| `SqlServerSearchService.cs` | `SearchAsync` (paged `$includes` rejects `:iterate`), `CreateDefaultSearchExpression` (rewriter order) | `IncludesRejectIterate`, `Valid(r)` |

These are the Roslyn documentation IDs the `@link` comments bind. `formal/scope.json` requires all 54 bindings.

```text
F:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator._tableExpressionCounter
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.VisitTable(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.RestrictingPredecessorIndex
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.FindRestrictingPredecessorTableExpressionIndex
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.IsInSortMode(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendIntersectionWithPredecessor(Microsoft.Health.SqlServer.IndentedStringBuilder.DelimitedScope,Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,System.String)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNormal(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindChain(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindAll(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindNotExists(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindSort(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleTableKindTop(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.HandleParamTableUnion(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.SqlQueryGenerator.AppendSmartNewSetOfUnionAllTableExpressions(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,Microsoft.Health.Fhir.Core.Features.Search.Expressions.UnionExpression,System.Boolean)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.QueryGenerators.IncludeSqlWriter.AppendInclude(Microsoft.Health.Fhir.Core.Features.Search.Expressions.IncludeExpression,Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,System.String,System.String,System.String,System.String,Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SmartCompartmentMembershipContext)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ConcatenationRewriter.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ConcatenationRewriter.ConcatenateUnionLegs(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SearchParamTableExpression,System.Object)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.MissingSearchParamVisitor.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.ResourceColumnPredicatePushdownRewriter.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.Visitors.SearchParamTableExpressionReorderer.VisitSqlRoot(Microsoft.Health.Fhir.SqlServer.Features.Search.Expressions.SqlRootExpression,System.Object)
M:Microsoft.Health.Fhir.SqlServer.Features.Search.SqlServerSearchService.SearchAsync(Microsoft.Health.Fhir.Core.Features.Search.SearchOptions,System.Threading.CancellationToken)
```

## Properties

Every property must hold on the current code. Each mutation re-creates one known-broken edit, and its configuration must violate the property in the last column (`formal/expectations.txt`).

| Invariant | Promise | Harm if broken | Mutation that breaks it |
| --- | --- | --- | --- |
| `NoDanglingCteRef` | Every CTE reads only CTEs defined earlier in its own statement, and only columns they project. | SQL Server rejects the query: HTTP 500. | `ChainAfterSort`, `PagedIterate` |
| `FinalSelectResolves` | The final `SELECT` reads a CTE of its statement that projects the selected columns. | HTTP 500. | `IncludeUnionDropsSort` |
| `UniqueCteNamesPerStatement` | No statement defines the same CTE name twice. | HTTP 500. | `NoCounterRestore` |
| `SortValueFromProjector` | Every `SortValue` that is read or projected comes from the Sort CTE. | HTTP 500, or results ordered by the wrong value. | `NotExistsDropsSort` |
| `UnionBranchesAgree` | The branches of a `UNION ALL` project the same columns. | HTTP 500. | `RegularLegC3` |
| `LegIsolation` | A union leg is restricted only by its own predicates. | Resources that match only that leg go missing. | `LegStartsWithPredecessor` |
| `SplitHalvesShareInput` | Both halves of a split filter (a Normal plus a Concatenation, as for numeric ranges) read the same input in the same way. | The two halves filter different rows: missing or extra results. | `ConcatTakesOwnInput` |
| `JoinOnT2RequiresT2Projection` | A CTE joins on `T2`/`Sid2` only when its input projects them. | HTTP 500. | `JoinT2Always` |
| `NeverWiderThanAsked` | Every restriction the search asked for reaches the result: each filter, both halves of a split filter, each union, and the `_id` predicate. | The search returns resources that do not match it. | `LegacyListSlot`, `SeedAllKept` |
| `NeverNarrowerThanAsked` | The result is never cut down to one half of a split filter, one union leg or part of a union. | Matching resources go missing. | `SplitSmartCarrier` |
| `ResourceRowsExcludeDeleted` | A CTE that starts from the Resource table without a predecessor filters out deleted resources. | Deleted resources are returned. | `LegNoDeleted` |
| `ReplayMatchesFirstPass` | The SMART scope union that the `_include` statement repeats is the union of the first statement. | HTTP 500, or includes computed from a different set. | `ReplayKeepsSort` |
| `IncludesReadScopeUnion` | With SMART scopes, every include reads the scope union CTE of its own statement. | HTTP 500, or includes that are not restricted like the matches. | `IncludeWithoutScopeUnion` |
| `TypeOK` | Model sanity: the CTE counter never falls below -1 and there are at most two statements. | None; a violation is a modelling error. | (none) |

Six mutations re-create bugs that were fixed together with this skill. Keep them, because each one shows that the check can still fail:

| Mutation | Known-broken edit | What users saw |
| --- | --- | --- |
| `LegacyListSlot` | A root-level filter takes its input from `FindRestrictingPredecessorTableExpressionIndex()`, the list slot at the CTE counter, instead of `RestrictingPredecessorIndex()`. | After a union, a filter restricted the wrong CTE: a filter was dropped, or only half of a split filter applied. |
| `SeedAllKept` | `ResourceColumnPredicatePushdownRewriter` keeps the seed `All` of `MissingSearchParamVisitor`. | `_id` was ignored with a leading `:missing=true` or an ascending sort. |
| `ReplayKeepsSort` | The `_include` boundary replays the SMART union with `_sortVisited` still set. | Sorted searches with `_include` under SMART scopes produced invalid SQL. |
| `ChainAfterSort` | `SearchParamTableExpressionReorderer` leaves a chain after Sort. | A chained `:not` search with `_sort` produced invalid SQL. |
| `PagedIterate` | A paged `$includes` request with `_include:iterate` is not rejected. | The iterate CTE read itself. Such requests now get HTTP 400. |
| `SplitSmartCarrier` | `ConcatenationRewriter` copies a SMART carrier whose leg holds a numeric comparison. | Two unions were generated and the single-value matches were lost. |

The other nine mutations each remove one guard that the code relies on.

The skill was proven once on a scratch change to the real code:

1. In `VisitTable`, the `_cteInput` switch called `FindRestrictingPredecessorTableExpressionIndex()` instead of `RestrictingPredecessorIndex()`.
2. `links.py check` exited 2 with `SP001` on `VisitTable`, the member of the `sqlqglife::CteInput` binding.
3. That change is what the `LegacyListSlot` mutation models, and its configuration violates `NeverWiderThanAsked`. The tests in `SqlQueryGeneratorTests.PredecessorAfterUnion.cs` failed as well.
4. After the change was reverted, both checks and the tests passed again.

## How to run

Prerequisites:

- Java 11 or later and `tla2tools.jar`, from the TLA+ releases on GitHub (`tlaplus/tlaplus`) or from TlaLink's pinned toolchain. The recorded runs used TLC2 2026.10.24 (rev 2ef2af8) on JDK 25.
- For the link check: python3, the .NET SDK of this repo, and a build of `microsoft/tlalink`. These runs used commit `edf5cc0` with `TLALINK_ASSEMBLY_NAME` support (passing `Microsoft.Health.Fhir.SqlServer` as the Roslyn compilation assembly name so `internal` types such as `SqlQueryGenerator` resolve without `CS0122`). Build `Microsoft.Health.Fhir.SqlServer` once, because the runner reads its compiler context from MSBuild.

Environment variables:

| Variable | Used by | Value |
| --- | --- | --- |
| `TLA2TOOLS` | both scripts | the path to `tla2tools.jar` |
| `JAVA` | `check.sh` | a java executable, if `java` on `PATH` is older than 11 |
| `TLALINK_DLL` | `links.py` | the path to the built `TlaLink.dll` |
| `TLALINK_JAVA_HOME` or `JAVA_HOME` | `links.py` | a JDK 11+ for TlaLink's TLA+ parser |

Run both from the repository root:

```bash
# Model-check all 18 configurations against formal/expectations.txt (about 90 s). Every line must print "ok".
.github/skills/sql-query-generator-lifecycle/scripts/check.sh
# Only the configurations whose name contains a filter, for example one mutation:
.github/skills/sql-query-generator-lifecycle/scripts/check.sh LegacyListSlot

# Check all 54 bindings against the current C# (about 15 minutes). Must exit 0 with "status": "ready" and no diagnostics.
.github/skills/sql-query-generator-lifecycle/scripts/links.py check
# Show a binding's C# and model text side by side.
.github/skills/sql-query-generator-lifecycle/scripts/links.py inspect --format text --binding sqlqglife::CteInput
```

How to read the results:

- `check.sh` exits 0 only if every passing configuration passes and every mutation configuration violates its named invariant. It leaves one TLC log per configuration in `artifacts/sql-query-generator-lifecycle-tlc/<configuration>.out`, which git ignores.
- `links.py check` exits 0 with a summary like `{"status": "ready", "links": [...54 entries...], "diagnostics": []}`. A drifted binding gives a non-zero exit, `"status": "incomplete"` and an error diagnostic (TlaLink stops on the first `SP001` mismatch rather than enumerating all drifted bindings at once).
  - `SP001: Expected 1 ExpressionStatement matches in M:...SqlQueryGenerator.VisitTable(...), found 0` means that no statement of that kind in that member has the binding's `tokens` any more.
  - The diagnostic names the member and the statement kind, not the binding. To find the binding, search the model for `@link` comments on that member and compare their `tokens` with the code.

Read every TLC result with the pstack `/statechart` skill, passing it the model and the configuration's log.

- For a violation, it tells the shortest path to the violation in plain words.
- For a pass, it draws how the model moves between states.

A behavior here is only two states: the chosen input `inp`, then the compiled generator state `g`. For a trace that shows just the violated invariants, the requested and delivered restrictions, and the CTEs (id, statement, role, columns, CTEs read, restrictions), add the line `ALIAS AliasFull` to the configuration while you investigate. Remove it afterwards.

Bounds of the three passing configurations:

| Configuration | Input shapes | Distinct states | Time |
| --- | --- | --- | --- |
| `SqlQueryGeneratorLifecycle.cfg` | Search and count without sort or includes. Optionally one regular union with 1 or 2 legs, at any position in the list. Optionally a SMART union of one leg with 1 or 2 predicates, or of two legs, with or without a numeric comparison that gets split. 0 to 2 units: filter, split filter, `:not`, `:missing=true`, chain, or chain with a split target. With or without the `_id` All and the pushed-down remaining predicate. | 82,836 | ~30 s |
| `SqlQueryGeneratorLifecycle_Sort.cfg` | Sorted search. 0 or 1 unit before Sort (filter, split filter, `:missing=true`) and 0 to 2 after it (filter, `:not`, chain, chain with a split target). Optionally one regular union with 1 leg and a SMART union of one leg with 1 or 2 predicates. | 14,952 | ~8 s |
| `SqlQueryGeneratorLifecycle_Includes.cfg` | One or two `_include`, `_include:iterate`, `$includes` and `$includes` count, sorted or not. 0 or 1 filter or split filter, plus 0 or 1 filter after Sort. Optionally one regular union with 1 leg; SMART union shapes as in the main configuration. | 8,672 | ~11 s |

## Real bug or modelling error

When a passing configuration fails, decide which it is before changing anything:

1. Read the counterexample with `/statechart`. Note the input shape `inp` and the CTE that breaks the property.
2. Rebuild that table-expression list in an xUnit test, call `VisitSqlRoot`, and read the SQL.
   - `src/Microsoft.Health.Fhir.SqlServer.UnitTests/Features/Search/SqlQueryGeneratorTests.PredecessorAfterUnion.cs` shows how to build lists with SMART unions, split filters, Sort, Top and includes.
   - The rewriter tests in `src/Microsoft.Health.Fhir.SqlServer.UnitTests/Features/Search/Expressions/` cover `ChainsBeforeSort`, `SeedAllDropped` and `SplitCarrier`.
3. If the SQL has the defect the trace shows, the bug is real.
   - Keep the property.
   - Commit the failing test first.
   - Fix the code, then update the bound operator to match.
4. If the SQL differs from the trace, the model is wrong.
   - Find the operator whose `@link` points at the C# that disagrees and fix the operator.
   - Rerun both checks.
5. If the SQL matches the trace, check whether any request can build that list. The rewriter order is in `SqlServerSearchService.CreateDefaultSearchExpression`.
   - If no rewriter combination can build it, the finding is generator-only. Exclude the shape with a commented conjunct in `Valid(r)` that names the rewriter.
   - Do not weaken the invariant.

`Valid(r)` already records facts of the rewriter pipeline:

- Count searches have no sort and no includes.
- Every union carrier holds the same pushed-down predicate.
- A numeric comparison sits in a multiary (`And`) SMART leg, next to its resource type.
- Paged `$includes` rejects `:iterate`.

## Changing the covered code

1. Make the change, then run `scripts/links.py check`. Each `SP001` diagnostic names the C# member and syntax kind whose bound tokens moved or changed (rerun after fixing each mismatch if several bindings drifted).
2. Reread the bound operators on that member and update their logic and `@link` `tokens` together.
   - If a bound member is deleted, delete the operator's binding and remove its id from `required_bindings` in `formal/scope.json`.
3. If behavior changes on purpose, change the operators that model it. Change an invariant only when the promise itself changes, and say why in the comment above it.
4. For a new guard, add a mutation:
   - Add `Mut("Name")` to the operator.
   - Add a `SqlQueryGeneratorLifecycle_Name.cfg` that sets `Mutations = {"Name"}` and checks `TypeOK` plus the invariant it should break.
   - Add a line to `formal/expectations.txt`.
5. Run `scripts/check.sh` until every line prints `ok`, then move the sync point.

## Not covered

- No query runs against SQL Server. The model judges CTE structure, columns and restriction tokens, not row values or predicate SQL text.
- A type-less search with `_id` and another parameter (including a leading `:not` seed) used to throw `ArgumentException` or `NullReferenceException` before SQL generation. Only `ResourceColumnPredicatePushdownRewriterTests` covers those paths.
- Target-set anti-join semantics for chained `:not` (`HandleTableKindNotExists` at `ChainLevel > 0`) and in-place linear `O(k)` range splitting inside SMART `And` legs (`ConcatenationRewriter` + `AppendSmartNewSetOfUnionAllTableExpressions`) are covered by `NotExpressionRewriterTests`, `NumericRangeRewriterTests`, and `SqlQueryGeneratorTests.PredecessorAfterUnion.cs`.
- Query hints (`OPTION (...)`), parameterization, partition elimination, string overflow handling and `DateTimeBoundedRangeRewriter` are not modelled. Rewriters outside the coverage table appear only through the list shapes they produce.
- CTEs that join a predecessor are not required to filter deleted rows, because their predecessor holds only current rows.
- `RestrictingPredecessorIndex` keeps the legacy list-slot lookup in one case, which keeps valid SQL byte-identical: the CTE just before is restriction-free (a remaining CTE or a single-leg aggregate). The model checks that this case is safe within the bounds. It does not prove it beyond them.
- Results hold only within the bounds above. Larger unions, deeper chains and longer lists are not checked.

Use `/maintain-formal-verification-skill` when covered code changed without this check being rerun, or when the model needs to catch up with the code.
