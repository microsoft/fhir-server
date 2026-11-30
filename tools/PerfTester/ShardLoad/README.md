# Shard load harness

`ShardLoad` is a sub-tool of PerfTester. It load-tests patient-centric sharding ([ADR 2611](../../../docs/arch/Proposals/adr-2611-sql-shard-coordinator.md)) by running the same weighted workload against two FHIR endpoints:

- **sharded**: the shard coordinator in front of N shard databases.
- **baseline**: a single database holding the same data.

The harness sweeps concurrency against each endpoint and reports the two side by side.

Running PerfTester with arguments starts the harness. Running it without arguments keeps the original SQL perf-test behavior, configured through `App.config`.

## Commands

```
PerfTester shard-sample  --endpoint URL [--out samples.json|blob-url] [--patients 2000] [--observations-per-patient 20]
                         [--slices 100] [--parallel 16] [--shard-count 10] [--auth none|bearer|azure] [--scope S]
PerfTester shard-sweep   [--config ShardLoad/workload.json] [--sharded URL] [--baseline URL] [--only label,...]
                         [--samples path|url] [--out dir] [--steps 32,64,128,256,512] [--warmup s] [--duration s]
                         [--cooldown s] [--cross-shard-fractions 0,0.05,0.2] [--shard-count 10] [--seed n] [--auth ...]
PerfTester shard-compare --baseline baseline.json --sharded sharded.json [--out dir]
```

- **`shard-sample`** reads a loaded server and writes the inputs the workload draws from: patient ids, identifiers, and Observation ids, codes, and dates.
  - It spreads its `Patient` queries over `_lastUpdated` time slices, so the samples cover the whole dataset rather than its first page.
  - It prints how the sampled patients fall across shards under the placement contract.
  - Sample from either endpoint: both hold the same data.
- **`shard-sweep`** runs every concurrency step against every target, once per cross-shard fraction. With no transactions in the mix, it runs only the first fraction.
- **`shard-compare`** rebuilds the comparison from two saved sweep JSON files.

The `--auth` modes:

| Mode | Behavior |
|------|----------|
| `none` | Sends no credentials. |
| `bearer` | Uses `--token`, or the `FHIR_BEARER_TOKEN` environment variable. |
| `azure` | Uses `DefaultAzureCredential` (a managed identity on the VM). The scope defaults to `{endpoint}/.default`. |

## Running on the load VM

Run the harness from a Linux VM in the same region as both FHIR servers. Over a WAN, round-trip time dominates the latency and hides the fan-out overhead.

```bash
git clone https://github.com/microsoft/fhir-server.git && cd fhir-server && git checkout <branch>
SHARDED_URL=https://<sharded> BASELINE_URL=https://<baseline> AUTH_MODE=azure \
  tools/PerfTester/ShardLoad/run-on-vm.sh
```

[`run-on-vm.sh`](run-on-vm.sh) does the following:

1. Installs the SDK pinned in `global.json`, if it is missing.
2. Publishes PerfTester in Release.
3. Raises `ulimit -n`.
4. Samples once, if `samples.json` does not exist yet.
5. Runs the sweep, teeing a log to `~/shard-load/logs`.

Override settings through environment variables, e.g. `STEPS=32,64 DURATION=120 FRACTIONS=0,0.2`; the script header lists them all. For a quick smoke test, use `STEPS=32 WARMUP=10 DURATION=30 FRACTIONS=0.2`.

A full default run takes about 3 fractions × 2 targets × 5 steps × (60 s warm-up + 300 s + 15 s cooldown), roughly 3.1 hours.

## Workload

[`workload.json`](workload.json) defines the targets, the sweep, and the mix. It allows comments.

Each mix entry has:
- a `name`, which is the report row;
- a `category`;
- a `kind`: `Get`, `Create`, `Update`, or `Transaction`;
- a `weight`;
- for `Get`, a `query` template.

Template placeholders are filled from a randomly chosen sampled patient that can supply all of them:

| Placeholder | Value |
|-------------|-------|
| `{patientId}` | Patient id |
| `{identifier}` | `system\|value` token |
| `{code}`, `{codeSystem}`, `{codeValue}` | Observation code token and its parts |
| `{observationId}` | Observation id |
| `{date}`, `{dateFrom}`, `{dateTo}` | Sampled Observation date, and that date ∓ `dateWindowHours`/2 |

| Category | Default calls | Expected routing |
|----------|---------------|------------------|
| SinglePatient | Read, compartment search, subject+code+date, `$everything` | One shard |
| CrossPatientSelective | `identifier`, code with a 1-hour date window | Fan-out, few hits |
| Broad | `_count`, `_sort`, `_include`, `_revinclude` | Fan-out and merge |
| Write | Observation create, and update of a sampled Observation | One shard |
| Bundle | Transaction bundle of Observation creates and updates | One or 2–3 shards |

Every write carries the tag `https://github.com/microsoft/fhir-server/tools/PerfTester|shard-load`, so test data can be found and removed. Updates keep the sampled subject and code, so they never move a resource to another shard.

### Transaction bundles

Each transaction is reported as `Transaction.SameShard` or `Transaction.CrossShard`. The `transactions` section of the config controls the bundles:

- **`crossShardFractions`:** the share of transactions that are cross-shard. Each value is a separate sweep; the default is `[0, 0.05, 0.2]`.
- **Same-shard bundles** reference `patientsPerSameShardBundle` patients, all on one shard.
- **Cross-shard bundles** reference one patient on each of `minShardsPerCrossShardBundle`–`maxShardsPerCrossShardBundle` distinct shards (default 2–3).
- **`entriesPerBundle`:** entries per bundle; `updateFraction` of them update an existing Observation, and the rest create new ones.

Shards are computed client-side with the placement contract:

```
bucket = XxHash64(UTF8(patientId), seed 0) % 16384
shard  = bucket * shardCount / 16384
```

The same `shardCount` is used for both targets, so the baseline receives the same bundles. The baseline has no shards, so its cross-shard bundles are just multi-patient bundles; they are the reference point. If the server's placement differs from this contract (for example, an explicit bucket map that is not a uniform range split), labels can be wrong; update `ShardPlacement.cs` to match the server.

## Outputs

Each sweep writes to `<out>/<yyyyMMdd-HHmmss>/`:

| File | Content |
|------|---------|
| `workload.json` | Effective config, with the token redacted |
| `<label>-xsNN.json` / `.csv` | One target at cross-shard fraction NN%. One row per step and call type, plus an `ALL` row. Rewritten after every step. |
| `comparison-xsNN.md` / `.csv` | Sharded vs baseline per step and call type: throughput, p50/p95/p99 ratios, error rates, transaction aborts |
| `all-results.csv` | Every sweep in one file |

Per step and call type, the outputs record:
- completed calls, succeeded calls, throughput, and successful throughput;
- p50, p95, p99, max, and mean latency of successful calls;
- errors by status code, `timeout`, or `network`;
- transaction metrics:
  - **aborted:** the transaction's final status was not 2xx, so the server rolled back the whole bundle;
  - **retried calls / retry attempts:** client retries on `retryStatusCodes`, which default to 429 and 503;
  - **server retries:** summed from `transactionRetryHeader` (default `x-ms-sharding-transaction-retries`), the sharded core's internal elastic-transaction retries;
  - **shard span:** for each successful bundle, the shards enlisted per `transactionShardsHeader` (default `x-ms-sharding-transaction-shards`) against the span the generator intended under the placement contract. Results are counted as `intended->enlisted` (e.g. `2->2:120;3->3:80`), with a mismatch count.

  A target that doesn't send a header, such as the baseline, shows `n/r` (not reported) rather than 0.

Latency includes client retries; a retried call is counted once.

## Notes

- **Closed-loop workers:** each step runs `concurrency` workers, each issuing its next call as soon as the previous one completes. Calls made during warm-up are discarded.
- **Pick a different `--seed` for repeat runs:** with a fixed seed, each worker's sequence of calls is reproducible.
- **Fail-fast:** a harness error, such as a template the samples cannot fill, stops the sweep immediately rather than being counted as a server error.
- **Unit tests:** in `tools/PerfTester.UnitTests`.
