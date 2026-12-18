# CapabilityStatement warmup model

`CapabilityWarmup.tla` models the PR implementation of `SystemConformanceProvider`. There is no alternate branch implementation or historical read-order switch. TLC explores the interleavings within each configured bound.

## Reading the model

Read `CapabilityWarmup.tla` in order. It contains the shared state, properties, and six PlusCal processes. Trace labels describe the corresponding operation, such as `RequestChooseBuilder` or `RebuildReadWarm`. The runner writes the generated TLA+ translation to the ignored `generated/` directory, leaving the reviewed source unchanged.

| Process | C# operation |
|---|---|
| `request` | `GetMetadata` and foreground `GetCapabilityStatementOnStartup`. |
| `backgroundJob` | `GetCapabilityStatementOnStartup` with `IsBackgroundTask`. |
| `warmup` | Initialization notification and `WarmUpAsync`. |
| `rebuild` | A state change followed by `HandleAsync(RebuildCapabilityStatement)`. |
| `rebuilder` | `BackgroudLoop`, bounded by `LoopIterations`. |
| `dispose` | `DisposeAsync`. |

| Shared state | C# state or abstraction |
|---|---|
| `builder`, `warmBuilder` | `_builder`, `_warmBuilder`. Zero means no builder. |
| `startupOwner` | Holder of `_defaultCapabilitySemaphore`. Zero means free. |
| `startupSnapshot`, `backgroundSnapshot`, `metadata` | The three cached statements. `NoSnapshot` means null. |
| `worldVersion`, `builderVersion[b]` | Version announced before a rebuild notification, and the version builder `b` last read. |
| `independentRuns[b]`, `dependentRuns[b]` | Counts of provider-set executions on builder `b`. |
| `warmupStarted`, `rebuilderStarted`, `cancelled`, `ctsDisposed` | Task publication and cancellation-source lifetime. |

Variables below the history marker record completed work and observed responses for the properties. They do not add production synchronization. Each labeled PlusCal step is atomic. Other actors can interleave between labels, including between the warm and current builder reads, and between `Build` and snapshot publication.

`RebuildReadWarm` reads `_warmBuilder` first. `RebuildReadCurrent` then reads `_builder`. Rebuild synchronizes the captured warm builder and then the distinct captured current builder. Request adoption writes `_builder` before clearing `_warmBuilder`.

## Properties

| Property | Meaning |
|---|---|
| `AdoptOnlyComplete` | A request adopts the warm builder only after every request-independent provider has succeeded on it. |
| `ProvidersOnce` | Each published foreground statement ran each modeled provider set once. |
| `BgNeverConsumesWarm` | A background-job request never takes the warm builder. The model enforces this by construction; it does not check the code's guard. |
| `FreshSnapshot` | A foreground snapshot includes each rebuild completed before the modeled `Build` read. |
| `FreshMetadata` | A `/metadata` response includes each rebuild completed before that request started. |
| `MetadataAfterHeal` | A `/metadata` response includes each version the background loop synced and invalidated before the request started. |
| `NoPendingAdopted` | After the startup semaphore is released, the pending warm builder is not an adopted builder. |
| `Termination`, `DisposeTerminates` | All modeled actors and dispose finish under weak fairness. |
| `NoWarmupAfterDispose` | The modeled first warmup token access does not occur after token-source disposal. |
| `WarmTaskLifetime` | Dispose does not dispose the token source until a started warmup has finished. |

`FreshPublish` checks a stronger publication-time claim that the code does not guarantee. `PublicationWindow` finds a counterexample when a rebuild completes between the `Build` read and publication. The cached startup snapshot can remain stale after publication. This does not establish that later `/metadata` responses stay stale, since they are built separately.

`MetadataAfterHeal` is a safety property. It does not guarantee that the loop eventually heals or that a request arrives. The passing checks depend on the abstractions below. They are not a proof of production builder thread safety or shutdown safety.

## Expected results

Each run in `run.sh` declares whether TLC should pass or find a counterexample to a named invariant. The script exits non-zero if any result differs.

| Run | Expected result | Scope |
|---|---|---|
| `ConcurrentRequests` | Pass | Safety and freshness with 2 foreground requests, 1 background job, and 1 notification. |
| `ConcurrentRebuilds` | Pass | Safety and freshness with 1 foreground request, 1 background job, and 2 notifications. |
| `Liveness` | Pass | Actor and dispose termination under weak fairness. |
| `WarmupLifetime` | Pass | Warmup token access and completion before token-source disposal. |
| `PublicationWindow` | `FreshPublish` violation | A notification completes between the `Build` read and publication. |
| `NonAtomicSnapshot` | `FreshSnapshot` violation | A split provider read and write can overwrite a concurrent sync with stale data. |
| `NonAtomicMetadata` | `FreshMetadata` violation | The same split-provider abstraction can produce stale metadata. |

The split-provider runs expose an unproven assumption, not a reproduced C# failure. A deterministic C# reproduction is needed before treating them as a production defect.

## Running

Requires Docker. The script downloads `tla2tools.jar` (v1.7.4, checked against a pinned SHA-256), translates a copy of the model, generates the `.cfg` files, and writes the TLC output to a log. Each TLC run uses two workers to limit CPU use on shared hosts. The first argument is the log path; run names follow it. Relative log paths are resolved from this directory.

```bash
./run.sh
./run.sh my.log ConcurrentRequests Liveness
./check-mutations.sh "${TMPDIR:-$HOME/tla-results}"
```

No arguments runs all seven configurations into `tlc-output.log`. `ConcurrentRebuilds` requires more time and memory than `ConcurrentRequests`.

The mutation checks alter isolated model copies, never the tracked source. They remove the handoff clear, remove the warmup wait, and reverse the builder reads. The corresponding invariants must pass on the unchanged model and fail on those mutations. These are negative controls for the checks, not supported implementations. Run `run.sh` first to download the checked JAR if needed.

## Assumptions

- Memory is sequentially consistent. The code uses `Volatile` reads and writes so the handler's read order holds on weaker memory models.
- A single version represents one changing domain. It does not distinguish search parameters from profiles.
- The passing configurations assume atomic provider sets and rebuild synchronization. Production runs providers individually and can interleave them with rebuilds. `AtomicProviders = FALSE` models one split read and write, not every provider interleaving. The model does not verify mutable builder thread safety or partial provider effects.
- The model separates the startup `Build` read from publication. It assumes each `Build` observes a consistent builder state, which it does not verify.
- The background loop has a fixed iteration bound, and dispose is always scheduled. Liveness assumes fair scheduling and completing modeled operations. A warmup provider that does not complete can delay disposal even after cancellation.
- Rebuild handler exceptions and ordinary background-loop failures aren't modeled. A failed handler may skip metadata invalidation. The model assumes providers are correctly classified as request-dependent or request-independent.
- `_configurationUpdates`, request cancellation, repeated initialization or disposal, and re-entrant providers aren't modeled. A rebuilder can start after dispose has already checked for it. The model does not check the loop's later token-source access.
- The warm builder is synchronized first, matching the code. The model's atomic synchronization does not establish whether the two builders' update order matters when operations interleave.

Update the model when the locking, field handoff, or notification handling in `SystemConformanceProvider` changes.
