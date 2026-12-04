---
name: search-parameter-definition-publish
description: Formally verify SearchParameter definition staging, Publish() ordering, LoadSearchParamsFromDataStore() two-phase composite loading and duplicate-URL guarding, DeleteSearchParameter() bucket-before-URL retirement, and lock-free readers using the TLA+/TLC model. Use whenever editing SearchParameterDefinitionBuildSession, SearchParameterDefinitionBuilder, or SearchParameterDefinitionManager.
---

# SearchParameter Definition Publish Verification

Formally checks the concurrent staging, publication, deletion, and lock-free read protocol for `SearchParameter` definitions using a TLA+/PlusCal model checked by TLC (`tla2tools.jar` v1.7.4).

## Why this exists

`SearchParameterDefinitionManager` serves lock-free concurrent readers (`GetSearchParameters`, `GetSearchParameter`, `TryGetSearchParameter`) directly from `TypeLookup` and `UrlLookup` while serialized writers (`LoadSearchParamsFromDataStore`, `AddNewSearchParameters`, `DeleteSearchParameter`) mutate `SearchParameterInfo` fields, `UrlLookup`, and `TypeLookup` across multiple steps under `_writeLock`.

Unit tests check single-threaded outcomes, not every interleaving between multi-step `Publish()` / `DeleteSearchParameter()` writes and lock-free readers. Reordering any step leaks unresolved composite components (`ResolvedSearchParameter == null`), dangling bucket URLs in `TypeLookup`, or unpublished `Apply()` mutations.

## Coverage record

Last confirmed in sync at commit: `182e773ec`

| Code file | Covered symbols | Modeled contract |
|---|---|---|
| `src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionBuildSession.cs` | `Apply`, `Publish`, `BuildBuckets`, `GetOrCreate` | Private staging in `_pending`/`_urls`/`_buckets`/`_systemDefinitions`; `_pending` cleared on failure; `Publish()` order: `IsSystemDefined` -> `PublishResolutions()` -> `_urlLookup` -> `_typeLookup` |
| `src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionBuilder.cs` | `ValidateAndGetFlattenedList`, `ValidationResult.PublishResolutions` | Deferred `_profile` `Reference -> Uri`, deferred `IsSystemDefined`, deferred composite `ResolvedSearchParameter`; validation failure leaves live objects untouched |
| `src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionManager.cs` | `_writeLock`, `GetSearchParameters`, `TryGetFromTypeLookup`, `AddNewSearchParameters`, `DeleteSearchParameter`, `LoadSearchParamsFromDataStore` | Lock-free pagination abort before `_writeLock`; non-composites staged before composites; duplicate stored URL guard (`loadedUrls`); `DeleteSearchParameter` clears `TypeLookup` buckets before `UrlLookup.TryRemove`; lock-free two-step `TypeLookup -> UrlLookup` reads |

## Check if your change touches covered code

Run from the repository root:

```bash
git diff 182e773ec -- \
  src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionBuildSession.cs \
  src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionBuilder.cs \
  src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionManager.cs
```

If that diff is non-empty, inspect whether any step order, lock boundary, deferral, staging phase, duplicate guard, or read sequence changed before running the check.

## Properties checked (plain language)

1. **`NoDanglingBucketReference`** — Every URL in any `TypeLookup` bucket exists in `UrlLookup`. *Harm if broken:* readers encounter dangling URLs or missing search parameters mid-publish or mid-delete.
2. **`NoUnresolvedCompositePublished`** — Any composite `SearchParameterInfo` visible in `UrlLookup` already has its component `ResolvedSearchParameter` populated. *Harm if broken:* concurrent searches hit `NullReferenceException` on composite parameters.
3. **`NoUnpublishedProfileMutation`** — A failed or unpublished `Apply()` never mutates an existing published `_profile` parameter's `Type` from `Reference` to `Uri`. *Harm if broken:* failed validation corrupts live in-memory definitions.
4. **`NoUnpublishedSessionLeak`** — While `LoadSearchParamsFromDataStore` is staging `Apply()` calls before `Publish()`, no staged URL or bucket appears in `UrlLookup` or `TypeLookup`. *Harm if broken:* partially loaded or aborted sessions leak into live queries.
5. **`ReaderNeverSeesUnresolved`** — A lock-free reader interleaved at any step of `Publish()` or `DeleteSearchParameter()` never observes an unresolved composite definition. *Harm if broken:* live startup or reload races crash search requests.
6. **`NoDuplicateStoredUrlAccepted`** — `LoadSearchParamsFromDataStore` accepts at most one stored entry per URL. *Harm if broken:* duplicate stored `SearchParameter` resources silently register conflicting/extra base definitions.
7. **`CompositeResolvedAfterLoad`** — When `LoadSearchParamsFromDataStore` completes without a pagination error, a composite parameter stored before its custom component in page order is still resolved and published. *Harm if broken:* custom composite search parameters fail to load depending on SQL/Cosmos page order.

## How to run

Requires either `java` on `PATH` or Docker with `eclipse-temurin:21-jre`. Both scripts auto-download and SHA-256 verify `tla2tools.jar` v1.7.4 into `spec/` (gitignored).

1. **Run the baseline check (~2 seconds):**
   ```bash
   .github/skills/search-parameter-definition-publish/spec/run.sh
   ```
2. **Run all 8 mutation controls (~10 seconds) to confirm every invariant still fails on broken variants:**
   ```bash
   .github/skills/search-parameter-definition-publish/spec/check-mutations.sh
   ```
3. **Read every TLC result with `/statechart`**:
   - When TLC reports an invariant violation, invoke `/statechart` on the model and TLC output to get the shortest counterexample path in plain words.
   - When TLC passes, invoke `/statechart` to visualize how the system moves between states.

## Interpreting results: real bug vs modeling error

1. **First compare the C# diff against `spec/SearchParameterPublish.tla`.**
   - Every PlusCal label in `SearchParameterPublish.tla` corresponds to an indivisible step in the C# code (cited by line number in the spec header).
   - If the C# code changed step order (for example, writing `_typeLookup` before `_urlLookup`, removing from `UrlLookup` before `TypeLookup`, mutating `SearchParameterInfo` before `Publish()`, or removing `loadedUrls`/composite staging), **update `SearchParameterPublish.tla` to match the new C# code first**, then run `run.sh`.
2. **If TLC fails after the model matches the C# code:**
   - Read the shortest trace with `/statechart`.
   - Trace each step back to the cited C# lines. If every transition in the trace can execute in C#, **it is a real bug** — report the counterexample in C# method/field terms and fix the C# code. Do not weaken invariants to make TLC pass.
   - Only treat it as a modeling error if the trace relies on a transition impossible in C# (for example, ignoring `_writeLock` or a newly added guard). Fix the model to reflect the real guard and re-run `check-mutations.sh`.
3. **When an intentional behavior change updates the protocol:**
   - Update `spec/SearchParameterPublish.tla` and the coverage table above so they faithfully describe the new C# code.
   - Confirm `run.sh` passes and `check-mutations.sh` still catches every broken variant.
   - Advance the sync commit (`Last confirmed in sync at commit:`) ONLY after confirming the model describes the code at that commit.

## Scope, bounds, and exclusions

- **Verified within bounds:** 2 resource types (`Resource`, `Patient`), 3 codes (`c_prof`, `c_custom`, `c_comp`), 4 URLs (`u_prof`, `u_comp_target`, `u_comp`, `u_bad`), 1 `DataStoreLoader` (with non-deterministic pagination abort vs full load of composite-before-component + duplicate URL + invalid entry), 1 `RuntimeWriter` (`DeleteSearchParameter` or failing `AddNewSearchParameters`), and 1 concurrent lock-free `LockFreeReader` interleaving at every step (606 states / 252 distinct states).
- **Not covered by this model:**
  - Exact FHIRPath expression comparison, `List.Sort` collision tie-break ordering, and full R4/STU3/R4B/R5 hierarchy traversal (covered by the cross-version legacy-oracle tests in `SearchParameterDefinitionBuildSessionTests`).
  - Cross-type snapshot atomicity during `Publish()` (a reader scanning `Patient` and `Observation` in sequence mid-`Publish()` can observe one type's updated bucket before the other's; only per-bucket/URL referential integrity is promised).
  - Multi-pod SQL/Cosmos cache propagation lag (separate concern outside `SearchParameterDefinitionManager`).
