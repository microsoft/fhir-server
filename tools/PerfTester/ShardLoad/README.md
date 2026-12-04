# Shard load harness

`ShardLoad` is a sub-tool of PerfTester. It load-tests patient-centric sharding ([ADR 2611](../../../docs/arch/Proposals/adr-2611-sql-shard-coordinator.md)) by running the same weighted workload against two FHIR endpoints:

- **sharded**: the shard coordinator in front of N shard databases.
- **baseline**: a single database holding the same data.

The harness sweeps concurrency against each endpoint and reports the two side by side. `shard-diff` also runs a query corpus against both endpoints and checks that they return the same results, the correctness evidence that sits next to the performance numbers.

Running PerfTester with arguments starts the harness. Running it without arguments keeps the original SQL perf-test behavior, configured through `App.config`.

## Commands

```
PerfTester shard-sample  --endpoint URL [--out samples.json|blob-url] [--patients 2000] [--observations-per-patient 20]
                         [--slices 100] [--parallel 16] [--shard-count 10] [--cross-patient-scan 500]
                         [--auth none|bearer|azure] [--scope S]
PerfTester shard-sweep   [--config ShardLoad/workload.json] [--profile pointer-stress] [--sharded URL] [--baseline URL]
                         [--only label,...] [--samples path|url] [--cross-patient-samples file[,file]] [--out dir]
                         [--steps 32,64,128,256,512] [--warmup s] [--duration s] [--cooldown s]
                         [--cross-shard-fractions 0,0.05,0.2] [--shard-count 10] [--seed n] [--auth ...]
PerfTester shard-compare --baseline baseline.json --sharded sharded.json [--out dir]
PerfTester shard-diff    --baseline URL --sharded URL [--samples path|url] [--cross-patient-samples file[,file]]
                         [--corpus corpus.json] [--write-corpus corpus.json] [--out shard-diff-results]
                         [--max-pages 100] [--complete-max-pages 2000] [--per-template 5] [--writes true|false]
                         [--parallel 8] [--seed 1] [--shard-count 10] [--auth ...]
```

- **`shard-sample`** reads a loaded server and writes the inputs the workload draws from: patient ids, identifiers, and Observation ids, codes, and dates.
  - It spreads its `Patient` queries over `_lastUpdated` time slices, so the samples cover the whole dataset rather than its first page.
  - It prints how the sampled patients fall across shards under the placement contract.
  - It also derives cross-patient samples (see [Pointer stress](#pointer-stress)) by scanning up to `--cross-patient-scan` resources per query: `Coverage`, `Group`, `Appointment`, `CareTeam`, `Communication`, `Observation?performer`, `Patient?link`, resources with no patient (`subject:missing=true`), resources reached only through a Specimen or Encounter, and Practitioner/Organization/Location. Set it to 0 to skip.
  - Sample from either endpoint: both hold the same data.
- **`shard-sweep`** runs every concurrency step against every target, once per cross-shard fraction. With no transactions in the mix, it runs only the first fraction.
- **`shard-compare`** rebuilds the comparison from two saved sweep JSON files.
- **`shard-diff`** checks correctness; see [Correctness diff](#correctness-diff). It exits with 0 on PASS and 3 when there is a mismatch or error.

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
5. Runs `shard-diff` when both URLs are set (`DIFF=0` skips it). It runs before the sweeps, which write data; a failed diff is logged but does not stop the sweeps.
6. Runs the sweep, teeing a log to `~/shard-load/logs`.

Set `PROFILE=pointer-stress` for the pointer-path workload, and `CROSS_PATIENT_SAMPLES=cross-patient-samples.json,placement-report.json` to use the data generator's samples.

Override settings through environment variables, e.g. `STEPS=32,64 DURATION=120 FRACTIONS=0,0.2`; the script header lists them all. For a quick smoke test, use `STEPS=32 WARMUP=10 DURATION=30 FRACTIONS=0.2`.

A full default run takes about 3 fractions × 2 targets × 5 steps × (60 s warm-up + 300 s + 15 s cooldown), roughly 3.1 hours.

## Workload

[`workload.json`](workload.json) defines the targets, the sweep, and the mix. It allows comments.

Each mix entry has:
- a `name`, which is the report row;
- a `category`;
- a `kind`: `Get`, `Create`, `Update`, `Transaction`, `MultiPatientCreate`, `MembershipUpdate`, or `HouseholdTransaction`;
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
| `{secondaryPatientId}`, `{inboundType}`, `{inboundParam}`, `{inboundId}` | A secondary patient and one resource that references it from another shard (see below) |
| `{groupId}`, `{largeGroupId}`, `{groupMemberId}` | A sampled Group, one of the largest Groups, and a Group member |
| `{linkedPatientId}`, `{linkOtherId}` | The two sides of a `Patient.link` |

| Category | Default calls | Expected routing |
|----------|---------------|------------------|
| SinglePatient | Read, compartment search, subject+code+date, `$everything` | One shard |
| CrossPatientSelective | `identifier`, code with a 1-hour date window | Fan-out, few hits |
| Broad | `_count`, `_sort`, `_include`, `_revinclude` | Fan-out and merge |
| Write | Observation create, and update of a sampled Observation | One shard |
| Bundle | Transaction bundle of Observation creates and updates | One or 2–3 shards |

A `profiles` section reweights the mix by name (`weights`, plus an optional `defaultWeight` for unnamed entries). Select one with `"profile"` in the config or `--profile`.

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

### Pointer stress

Resources that reference several patients are stored on the shard of their *home* patient. Every other patient they reference gets a compartment pointer on its own shard. The pointer-path entries (categories `PointerSearch`, `PointerWrite`, and `PointerBundle`) have weight 0 in the default mix; the `pointer-stress` profile turns them on and the rest off, and the `realistic` profile keeps the default mix and adds them at about 15% of traffic. They report as their own rows in the comparison.

The home patient follows the placement contract: the compartment params in the order `subject`, `patient`, `beneficiary`, then the R4 Patient compartment definition order, taking the first local `Patient/{id}` in document order. Absolute and contained references are never home; absolute `.../Patient/{id}` references are recorded as `external` inbound references, keyed by id.

| Entry | What it stresses |
|-------|------------------|
| `SecondaryEverything`, `SecondaryCompartment` | `$everything` and compartment search for a patient whose inbound resources live on other shards |
| `SecondaryInboundSearch`, `CoverageBySubscriber`, `ObservationByPerformerPatient`, `AppointmentByActor` | `?{param}=Patient/X` where the match is homed elsewhere |
| `ExternalReferenceSearch` | The same, for absolute (`external`) Patient references |
| `PatientRevincludeCoverage` | `Patient?_id=X&_revinclude=Coverage:subscriber` with cross-shard inbound resources |
| `PatientByLink`, `GroupByMember`, `LargeGroupRead` | `Patient.link`, `Group?member=`, and reads of the largest Groups |
| `CoverageSubscriberChange`, `GroupMembershipChange`, `AppointmentParticipantChange` | `MembershipUpdate`: a PUT to a fixed per-slot id (`poolSize` slots) that keeps the home patient and changes the other 1–N patients, on other shards, so pointers are added and removed |
| `MultiPatientCareTeamCreate`, `MultiPatientCommunicationCreate` | `MultiPatientCreate`: a new resource referencing `minPatients`–`maxPatients` patients on distinct shards |
| `HouseholdTransaction` | A transaction that PUTs 2–5 new Patients and a Coverage per member whose subscriber is member 0; it naturally spans shards and records its intended span |

Inbound entries are filtered with `inboundType` (`Type` or `Type.param`, comma-separated) and `external` (true, false, or unset for either). Only references that need a pointer are used: an external reference, or a home patient on a different shard from the secondary patient.

The cross-patient samples come from `shard-sample` and from any `--cross-patient-samples` files, which are merged. The data generator's `cross-patient-samples.json` has this shape:

```json
{ "shardCount": 10,
  "secondaryPatients": [{ "id": "p2", "inbound": [{ "type": "Coverage", "id": "c1", "param": "subscriber", "homePatientId": "p1", "external": false }] }],
  "households": [{ "subscriberId": "p2", "memberIds": ["p1"], "coverageIds": ["c1"] }],
  "groups": [{ "id": "g1", "size": 5000, "memberIds": ["p1", "p2"] }],
  "appointments": [{ "id": "a1", "participantIds": ["p1", "p2"] }],
  "links": [{ "patientId": "p1", "otherId": "p2" },
            { "patientId": "p1", "otherId": "p3", "external": true, "reference": "https://other.example/fhir/Patient/p3" }] }
```

`external` and `reference` on a link are optional; `shard-sample` sets them for absolute or foreign-URL `Patient.link` targets.

and `placement-report.json` adds the resources without a clear patient:

```json
{ "unanchored": [{ "type": "Specimen", "id": "s1" }],
  "indirect": [{ "type": "Observation", "id": "o1", "via": "Specimen/s1", "patientId": "p1" }],
  "referenceTypes": [{ "type": "Practitioner", "id": "pr1", "name": "Smith" }] }
```

`cross-patient-samples.json` may also list resources placed by a type rule with a locator (Device by `patient`, Linkage by `source`). They are not Patient compartment members; every non-placing Patient the rule parameter references gets a pointer, including foreign references:

```json
{ "rulePlaced": [{ "type": "Linkage", "id": "lk1", "case": "foreignPlusLocal", "ruleParam": "source",
                   "searchParams": ["source", "item"], "homeBucket": 6897, "homeShard": 0, "primaryPatientId": "p1",
                   "locator": true, "compartmentMember": false,
                   "patients": [{ "patientId": "x1", "reference": "https://other.example.org/fhir/Patient/x1", "external": true,
                                  "collidingWithLocalPatient": true, "primary": false, "pointer": true }] }] }
```

The data generator's post-postload reports (`_report-postload/`, from `report --after-postload`) have the same shapes, without deleted Patients, plus a `postload` block in both files:

```json
{ "postload": { "deletedPatientIds": ["p7"],
                "updatedResources": [{ "type": "Observation", "id": "o1", "subject": "p2" }] } }
```

Use these for runs after postload: deleted patients are dropped from the sampled patients, so sweeps don't hit them, and `shard-diff` adds the Postload category.

## Correctness diff

`shard-diff` runs the same query corpus against the baseline and the sharded server, both loaded with the same dataset, and compares the results. It writes `diff-report.md` and `diff-report.json`.

The corpus is generated from the samples (deterministically for a `--seed`, `--per-template` instances per template), or read with `--corpus`; `--write-corpus` saves it for reuse.

| Category | Queries |
|----------|---------|
| PrimaryCompartment | `Patient/X/*` and `$everything` for sampled patients |
| SecondaryCompartment | The same for secondary patients, `{Type}?{param}=Patient/X` per inbound type, and `Patient?link=Patient/B` and `Patient/B/Patient` for link targets on a different shard from the linking Patient (`--shard-count`; same-shard links only if there are no cross-shard ones) |
| ExternalReference | Searches, compartment, and reads for absolute Patient references, and the same link queries (plus `Patient?link={url}`) for foreign-URL link targets |
| Unanchored | Reads, `_id`, and `subject:missing=true` for resources with no patient |
| Chained | `{type}?{via}.subject=`, `Observation?subject:Patient.identifier=` |
| ReverseChain | `Patient?_has:Observation:subject:code=`, `_has:Coverage:subscriber`, `_has:Group:member` |
| Include, Revinclude | `_include` and `_revinclude` across shards, including from the Specimen/Encounter a resource is reached through |
| GroupMember | `Group?member=` and Group reads |
| ReferenceType | Practitioner and other non-patient resources, and `Observation?performer=Practitioner/` |
| SortPaging | `_sort=birthdate`, `_sort=family`, `_sort=-date` across pages, and an unsorted equivalent |
| Totals | `_summary=count` and `_total=accurate` |
| History | Instance history for Patient, Observation, and Coverage |
| RulePlaced | Per (type, case) of `rulePlaced` entries: read by id and `{Type}?_id=` (via the locator); for every patient on the entry and every listed search parameter (`Linkage?source=`/`item=`, `Device?patient=`), `&_id=` searches by `Patient/X` (must find the entry on both servers) and by the foreign URL (must find it when the reference is external; an agreement check for local patients). `Patient/X/Device` must agree (Device is not a compartment member). |
| Postload | With a `postload` block: deleted Patients must read as 410 on both servers, and their `_id`, `subject`, `beneficiary`, and `Group?member` searches must agree (no stale pointers); a resource whose subject moved must be found by `?subject=` and in the new subject's compartment on both, and its read, history, and `_include` must agree |
| Writes | Conditional create, update (moving the subject across shards), and delete; transactions with `urn:uuid` and conditional references; transaction atomicity. Each records facts (statuses, counts, versions, resolved references) that are read back and compared. |

Comparison rules:
- Every page is collected, up to `--max-pages`, by following `next` links. When a page's `_include`/`_revinclude` results were truncated (the server caps them and adds a `related` link to `$includes`), that link and its `next` pages are followed too, so the full included set is compared rather than whichever subset each server returned first. Results are compared by `Type/id`, `versionId`, and a hash of the resource with `meta.versionId` and `meta.lastUpdated` removed and the properties sorted.
- Sorted queries are compared in order; entries with equal sort values (for `_id`, `_lastUpdated`, `birthdate`, `family`, `date`) may appear in either order. Unsorted queries are compared as sets. `_include`/`_revinclude` results are compared as a separate set. Totals must match.
- When `--max-pages` cuts an unsorted search (without `_include`, `_revinclude`, `_elements`, or `_summary`) and the sets differ within the limit, the query is completed: it is rerun on both servers with `_elements=id&_count=1000` (a tenth of the pages; `$everything`, which supports neither, is rerun without `_count`) up to `--complete-max-pages` (default 2000; 0 disables), and that complete comparison decides Pass or Mismatch. An `_elements` completion compares ids and versions only: each server builds the subset per query path (the same resource may carry `subject` in one search and not another), so subsetted content is not comparable; full content was already compared on the first `--max-pages` pages.
- Resources the harness itself wrote (tagged `shard-load` or `shard-diff`) are excluded, so a sweep that already ran does not cause mismatches; differing totals then become *Inconclusive* rather than *Mismatch*.
- Resources POSTed by transactions outside the harness (for example data-gen's postload bundles) get a server-assigned id on each server, so the same resource appears under different ids. When a mismatch has ids only in the baseline and ids only in sharded (up to 500 each), each such id is checked for absence (404/410) on the other server, and its *logical key* is computed on its own server. The logical key is the content without `id`, `meta`, and `text`, with decimals normalized, and with each relative reference replaced by its target's `identifier` (or, for a target without one, by the target's own logical key, up to 3 levels), as with `subject:Patient.identifier`. Ids with equal, identifier-anchored logical keys are paired. The paired sharded entries take their partners' keys, and the query is compared again; the pairs are listed first in the details.

| Status | Meaning |
|--------|---------|
| Pass | Same results, and any expected status or match (Postload, RulePlaced) seen on both servers |
| Mismatch | Different results; the report shows a small diff. Fails the run. |
| ChainCap | A chained query the baseline answered and sharded rejected with 400, the coordinator's intermediate-id cap. Reported separately; does not fail the run. |
| Inconclusive | Only differences that cannot be judged: results truncated at `--max-pages` that completion could not settle (sorted, with includes, or past `--complete-max-pages`), or totals over harness-written data |
| Unsupported | Both servers returned the same error status |
| Error | A transport error or timeout, or a write scenario that could not run. Fails the run. |

As a self-check, run with the same server as both `--baseline` and `--sharded`: everything should pass.

## Outputs

Each sweep writes to `<out>/<yyyyMMdd-HHmmss>/`:

| File | Content |
|------|---------|
| `workload.json` | Effective config, with the token redacted |
| `<label>-xsNN.json` / `.csv` | One target at cross-shard fraction NN%. One row per step and call type, plus an `ALL` row. Rewritten after every step. The JSON records each step's measured window (`measureStartedUtc`, `measureEndedUtc`). |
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
  - **shard span:** for each successful bundle, the shards enlisted per `transactionShardsHeader` (default `x-ms-sharding-transaction-shards`) against the span the generator intended under the placement contract. Results are counted as `intended->enlisted` (e.g. `2->2:120;3->3:80`), with a mismatch count. The intended span is the set of home shards of the bundle's entries: a create goes to its patient's shard, and an update goes to the sampled Observation's `homeShard`, or to hash(`Observation/{id}`) when `placedById` is set. Placement is fixed at first write, so an Observation first written with an external subject stays on its id-hash shard. `shard-sample` therefore keeps only Observations whose subject is the local `Patient/{id}`. When samples come from older files, annotate them from the server's `dbo.ResourceLocator` (no row means `placedById: true`). The pools drop any Observation whose home differs from its patient's shard, so no PUT rewrites an external subject into a local one.

  A target that doesn't send a header, such as the baseline, shows `n/r` (not reported) rather than 0.

Latency includes client retries; a retried call is counted once.

## Server-side metrics

[`capture-metrics.py`](capture-metrics.py) is read-only. After a sweep, it pulls server metrics for each step's measured window, using only 1-minute points that lie wholly inside the window. It needs the Azure CLI, signed in with Monitoring Reader on the databases and apps, and Reader on App Insights.

```bash
python3 tools/PerfTester/ShardLoad/capture-metrics.py ~/shard-load/results/<run> --resources server-resources.json
```

`server-resources.json` maps each sweep label to its resource ids:

```json
{ "sharded": { "sql": ["<shard00 database id>", "..."], "containerApp": "<id>", "appInsights": "<component id>" },
  "baseline": { "sql": ["<database id>"], "containerApp": "<id>", "appInsights": "<component id>" } }
```

If both targets share one App Insights component, add `"appInsightsRole": "<cloud_RoleName>"` to each target. If they also share the role name, add `"appInsightsRoleInstancePrefix": "<app>--"` instead, because Container Apps replicas are named `<app>--<revision>-...`. To capture a database without counting it in the shard mean and skew, such as a shard catalog, list it under `"sqlAux"`. It still appears in `sql-metrics.csv`.

It writes to `<run>/server-metrics/`:
- `sql-metrics.csv`: per step and database, Azure Monitor `cpu_percent`, `log_write_percent`, `physical_data_read_percent`, `workers_percent`, `sessions_count`, `sql_instance_cpu_percent`, `deadlock` and `connection_failed` (average and max).
- `sql-summary.csv`: per step and metric across a target's databases, the mean, the hottest database, and the skew (hottest / mean).
- `app-metrics.csv`: the same for the Container App (CPU, memory, replicas, requests, restarts).
- `ai-*.csv`, from App Insights:
  - server-side request percentiles and failures by operation and result code;
  - SQL calls and SQL time per request by operation, which gives the fan-out factor;
  - SQL calls by target database;
  - top exceptions.

A metric that a database does not support is logged to `warnings.txt` and skipped. `run-on-vm.sh` also records load-VM `vmstat` every 15 s in `logs/`.

Azure Monitor and App Insights data disappear with the resources, so capture it before teardown. Set `METRICS_RESOURCES=server-resources.json` for `run-on-vm.sh`, and it runs `capture-metrics.py` as soon as the sweep ends, even when the sweep failed. It also copies the vmstat and run logs into the run directory, so one directory holds the whole run.

## Notes

- **Closed-loop workers:** each step runs `concurrency` workers, each issuing its next call as soon as the previous one completes. Calls made during warm-up are discarded.
- **Pick a different `--seed` for repeat runs:** with a fixed seed, each worker's sequence of calls is reproducible.
- **Fail-fast:** a harness error, such as a template the samples cannot fill, stops the sweep immediately rather than being counted as a server error.
- **Unit tests:** in `tools/PerfTester.UnitTests`.
