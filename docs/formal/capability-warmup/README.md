# CapabilityStatement warmup model

`CapabilityWarmup.tla` is a TLA+ (PlusCal) model of the concurrency in `SystemConformanceProvider`. It covers the background warmup, foreground and background-job requests, `RebuildCapabilityStatement` notifications, the background rebuild loop, and dispose. The model checker TLC explores every interleaving of these actors in small configurations.

## Properties

| Property | Meaning |
|---|---|
| `AdoptOnlyComplete` | A request adopts the warm builder only after every request-independent provider has succeeded on it. |
| `ProvidersOnce` | Each published statement ran the request-independent and request-dependent providers exactly once. |
| `BgNeverConsumesWarm` | A background-job request never takes the warm builder. |
| `FreshPublish`, `FreshMetadata` | A published statement, and the `/metadata` response, include every rebuild that completed before them. |
| `EventualMetadata` | `/metadata` includes every version the background loop synced. |
| `Termination`, `DisposeTerminates` | No deadlock; all actors and dispose finish under weak fairness. |
| `NoWarmupAfterDispose` | The warmup never starts after dispose has cancelled and disposed the token source. |

The constant `PR` selects the warmup design (`TRUE`) or the earlier design without warmup (`FALSE`). `ReadWarmFirst` selects the rebuild handler's read order. `FALSE` reproduces the stale-statement interleaving that the handler fixes by reading `_warmBuilder` before `_builder`.

## Expected results

Each run in `run.sh` declares whether TLC should pass or find a counterexample, and the script exits non-zero if any result differs. These runs are expected to find a counterexample:

| Run | Why it fails |
|---|---|
| `PR_oldorder_freshPublish`, `PR_oldorder_freshMetadata` | The earlier read order (`_builder`, then `_warmBuilder`) can miss a builder adopted between the two reads, leaving a stale statement. |
| `PR_nonatomic_A`, `MAIN_nonatomic_fresh` | With non-atomic providers, a concurrent sync can be overwritten with stale data. The builder isn't thread-safe on `main` either. |

All other runs are expected to pass.

## Running

Requires Docker. The script downloads `tla2tools.jar` (v1.7.4, checked against a pinned SHA-256), generates the `.cfg` files, and writes the TLC output to a log.

```bash
./run.sh                                 # every configuration, written to tlc-output.log
./run.sh my.log PR_A PR_B PR_liveness    # selected configurations
```

`PR_A` (2 foreground requests, 1 background-job request, 1 rebuild) explores about 6.3M distinct states in about 1 minute. `PR_B` (1 foreground request, 1 background-job request, 2 rebuilds) explores about 32M states in about 5 minutes.

## Assumptions

- Memory is sequentially consistent. The code uses `Volatile` reads and writes so the handler's read order holds on weaker memory models.
- Builder state is abstracted to the search-parameter version it reflects. Providers read and write it in one step, unless `AtomicProviders = FALSE`.
- `_configurationUpdates`, request cancellation, and re-entrant providers aren't modeled.

Update the model when the locking, field handoff, or notification handling in `SystemConformanceProvider` changes.
