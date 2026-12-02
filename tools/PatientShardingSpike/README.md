# PatientShardingSpike

Data generation, partitioning and loading for the patient-centric sharding spike
([ADR 2611](../../docs/arch/Proposals/adr-2611-sql-shard-coordinator.md), sections 1, 2 and 6).

The tool takes a Synthea seed population and adds cross-patient structure and messy, customer-shaped references. It
scales the data to the target size with unique ids and shuffles it into **ungrouped** NDJSON, with every type
interleaved and Patients arriving last. That NDJSON is then loaded through the sharded server's `$import`, which must
place every resource itself. The tool also predicts every resource's placement (16,384 virtual buckets mapped to N shards)
and the `ResourceLocator` and `CompartmentPointer` rows the server should write, so `verify` can check the result.

The default flow deliberately does **not** pre-group resources by patient or shard. It is meant to show that
patient-centric placement works on data as customers export it, including:

- resources with no direct patient reference, or only a chained one;
- reference types shared by every patient;
- resources that refer to more than one patient;
- absolute, contained and missing references.

Pre-partitioning into per-shard NDJSON is kept as an optional optimization that is measured separately.

> Developer tooling for a performance spike. It is not part of the product and is not shipped.

## Pipeline

Default (ungrouped):

```text
New-SeedData.ps1          Synthea -> normalize-synthea -> seed/ (one NDJSON file per type)
New-UngroupedDataset.ps1  enrich (stress|messy|moderate|moderate-messy) -> report -> shuffle --copies a-b --patients-last (resumable batches)
                          [-> partition --routing-only, the expected routing rows for verify]
Import-Ungrouped.ps1      $import mixed-, then late-patients-, into the sharded server and the baseline in parallel
                          -> verify -> postload (updates, deletes, transaction bundles over REST) on both servers
                          -> report --after-postload (harness samples that match the servers after postload)
measure                   per-type rows and bytes, and the scale factor needed for a target size
```

The baseline is a plain, unsharded server that loads exactly the same files and postload, so the load harness can compare
query results between the two.

Optional (pre-partitioned, measured separately):

```text
Invoke-ScaledPartition.ps1  partition --copies a-b -> shard-NN/, shared/, shard-NN/_routing/, _manifests/
Import-Shards.ps1           $import each shard-NN/ (+ shared/) through the sharded server; locally, through one
                            single-database server per shard, followed by backfill
```

Do not load shards through separate single-database servers on Azure. Dictionary ids (System, QuantityCode,
SearchParam and the rest) must come from the catalog, and separate servers assign their own. `backfill` exists only for
local experiments.

Locations are a local folder, `azurite://container/prefix` (the storage emulator), or
`https://account.blob.core.windows.net/container/prefix`. Blob access uses `DefaultAzureCredential`, so on a VM the
managed identity needs **Storage Blob Data Contributor** on the account. The FHIR servers' identities need
**Storage Blob Data Reader** to import from it.

Build and run the tool with the repository SDK. The machine-wide `dotnet` may not have the .NET version this repository targets.

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dotnet build tools\PatientShardingSpike -c Release
& $dotnet tools\PatientShardingSpike\bin\Release\net11.0\Fhir.PatientShardingSpike.dll --help
```

### Azure run (10 shards, about 5 TB)

```powershell
# Once, on the generator VM.
.\tools\PatientShardingSpike\scripts\New-SeedData.ps1 -WorkDir D:\spike -Patients 1000
.\tools\PatientShardingSpike\scripts\New-UngroupedDataset.ps1 -Seed D:\spike\seed -Enriched D:\spike\enriched `
    -Profile messy -Shards 10 -Copies 1154 -BatchSize 50 `
    -Output https://acct.blob.core.windows.net/sharding/ungrouped -Routing https://acct.blob.core.windows.net/sharding/routing

# Load, verify and apply postload on both servers.
.\tools\PatientShardingSpike\scripts\Import-Ungrouped.ps1 -Data https://acct.blob.core.windows.net/sharding/ungrouped `
    -Enriched D:\spike\enriched -ShardedServer https://fhir-sharded.example.net -BaselineServer https://fhir-baseline.example.net `
    -ShardedAudience https://fhir-sharded.example.net -BaselineAudience https://fhir-baseline.example.net `
    -Shards 10 `
    -Routing https://acct.blob.core.windows.net/sharding/routing `
    -ShardConnectionTemplate 'Server=tcp:sql-shard{0:D2}.database.windows.net;Database=fhir;Authentication=Active Directory Default' `
    -BaselineConnection 'Server=tcp:sql-baseline.database.windows.net;Database=fhir;Authentication=Active Directory Default'
```

Leave `-ServerBaseUrl` unset for the differential load. An absolute reference to the sharded server's own base is local
on the sharded server but external on the baseline, so the two servers would answer searches differently. Without it,
the messy profile skips that category, and those Observations keep a relative `Patient/{id}` subject. Foreign-URL
references stay, because they mean the same thing on both servers. To exercise own-base references on the sharded
server alone, set `-ServerBaseUrl` to its public base URL (on both scripts). The routing rows `verify` expects then
treat those references as local too.

After `postload`, verify again with what postload recorded. `postload --results <file>` saves each request's status,
entry locations, `x-ms-sharding-transaction-*` headers and full error bodies. Then:

```bash
verify --data <routing> --postload-data <enrich output> \
    --postload-results sharded.json --baseline-postload-results baseline.json \
    --shard-connection "<template>" --baseline-connection "<cs>"
```

The expected routing is adjusted:
- Updated resources keep their locator bucket and get pointers for the patients they now reference.
- Deleted Patients lose their `Patient.link` pointers.
- Transaction-created resources are read back and placed by the contract.

It also checks `urn:uuid` and conditional-reference resolution against the baseline, and that a failed transaction
committed nothing. It lists every orphan: a locator or pointer whose resource is on no shard.

### Later postload batches (`postload-plan`)

`postload-plan` builds a fresh batch on data that earlier batches have already changed. Its default mix is 200
updates, 20 Patient deletes and 50 transaction bundles. It reads every earlier `_postload` folder (`--previous`,
which defaults to `--data`) and avoids their resources, deleted Patients and marker identifiers:

```bash
postload-plan --data <enrich output> --output <batch folder> --shards 2 [--prefix p2] [--seed 2612] \
    [--updates 200] [--deletes 20] [--transactions 50] [--failing 5] [--subject-changes 5] [--cross-shard 10]
```

Updates move an Observation's subject to a patient on the other shard. Deletes take Patients that no batch touches.
The bundle kinds are:
- **standard:** a conditional-create Patient, urn:uuid chains, conditional `Patient?identifier=` references, and
  an Observation on a patient on another shard.
- **cross-shard-existing:** no new Patient; existing patients on both shards, one of them through a conditional
  reference.
- **subject-change:** a PUT that moves an existing Observation's subject to the other shard.
- **fail-412 / fail-404:** writes on shard A (some with a pointer on B), sometimes a valid subject change, then a
  final PUT on shard B. That PUT fails, either with a wrong `ifMatch` on an existing Observation (412) or with
  `ifMatch` on a missing id (404). Nothing from the bundle may persist.

Every written resource carries a unique marker identifier. `_postload/expected.json` records each bundle's kind,
expected status, shards, entries, conditional targets and subject changes. Verify batches cumulatively by listing
them in the order they were applied:

```bash
verify --data <routing> --postload-data <enrich output>,<batch folder> \
    --postload-results p1/sharded.json,p2/sharded.json --baseline-postload-results p1/baseline.json,p2/baseline.json \
    --shard-connection "<template>" --baseline-connection "<cs>" [--known-orphans Observation/<id>,...] [--pointer-grace 3600]
```

For a planned failure, verify checks:
- the status on both servers;
- that no marker can be found;
- that rolled-back subject changes keep their old subject;
- that the 412 target still exists and the 404 target is still missing.

`--known-orphans` excludes already-diagnosed locator and pointer rows from the diffs and the orphan count, and
reports whether they are still present.

After postload, only missing pointers fail. Pointer adds are written before the resource and outside the
transaction (ADR 2611 §1), so a rolled-back write can leave a spare pointer, and search re-applies the patient
predicate. Verify lists spare pointers by `LastWriteDate`:
- younger than `--pointer-grace <seconds>` (default 3600, the watchdog's grace): allowed;
- older: listed, since the orphan cleanup watchdog should have removed them, but not counted as a failure.

Locators are still diffed exactly.

## Placement contract

These rules are implemented in `Placement/` and covered by `PatientShardingSpike.UnitTests`, including the golden
vectors. They must match the canonical implementation in `Microsoft.Health.Fhir.SqlServer`.

| Rule | Value |
|------|-------|
| Bucket | `XxHash64.HashToUInt64(UTF8(key), seed 0) % 16384` |
| Key | the Patient id for Patient and for patient-placed resources; `"{ResourceType}/{id}"` for hashed types. Ids are hashed case-sensitively, exactly as stored. |
| Default map | `shard = bucket * N / 16384` (integer division) |
| Primary patient | Uses the R4 Patient CompartmentDefinition params, in the order `subject`, `patient`, `beneficiary`, then the remaining params in definition order. Within a param, the first local `Patient/{id}` reference in document order wins. A reference to the server's own base URL counts as local. Foreign absolute URLs and contained references never place a resource. A compartment resource without a local Patient reference is hashed. |
| Rule-placed types (Device, Linkage) | Placed by a rule's search parameter: Device by `patient`, Linkage by `source`. R4 defines `source` as `Linkage.item.resource`, so every item counts, whatever its type. The first local Patient the parameter references places the resource. Without one, the resource is hashed by `"{Type}/{id}"`. Either way it gets a locator, and every other Patient the parameter references, local or foreign, gets a pointer. Rule-placed types are not members of the `Patient/{id}/*` compartment. Server images built before the `Device` → `patient` rule hash Device and write no locator. |
| Replicated types | Practitioner, PractitionerRole, Organization, Location, HealthcareService, Medication, Substance and the conformance types. Each has a home bucket of `hash("{Type}/{id}")` and is loaded on every shard. Replication takes precedence over compartment membership. |
| ResourceLocator | One row for every resource of a Patient-compartment member type or rule-placed type, including resources hashed because they had no local patient reference. None for Patient, replicated types or other hashed types. The row is written to the shard that owns `hash("{Type}/{id}")`. |
| CompartmentPointer | One row for each additional patient referenced in a compartment param (or a rule-placed type's rule parameter), including external (absolute-URL) references keyed by the Patient id, when `hash(PatientId)` differs from the resource's home bucket. The row is written to the shard that owns `hash(PatientId)`. A Patient's `link.other` targets (local or foreign) get a pointer to that Patient, which keeps its own placement. |

`verify` expects exactly this set, with bucket granularity. `report` also prints how many pointers cross shards, as a
statistic only.

## Enrichment profiles

Synthea produces no cross-patient references, so on its own it never exercises pointers. `enrich` adds them, and every
rate can be changed in a profile JSON file (`--profile <file.json>`; see `Enrichment/EnrichmentProfile.cs` for every
field).

**`stress`** adds cross-patient structure:

- **Family coverage.** Households of 2 to 6 patients, 70% of patients. The dependent is the `beneficiary`, and another
  member is the `subscriber` or `policyHolder`. Dependents' Claim and ExplanationOfBenefit are paid to the subscriber.
- **Patient.link** between related patients.
- **Group cohorts.** Skewed sizes: many of 2 to 50, some near 1K, and a few of 10K or more that span copies.
- **Multi-patient resources.** These are:
  - Appointment and AppointmentResponse, with 2 to 5 patient actors;
  - CareTeam;
  - Communication and CommunicationRequest between patients;
  - Consent;
  - QuestionnaireResponse authored by another patient;
  - RelatedPerson;
  - Observation with another patient as `performer`;
  - DocumentReference with another patient as `author`.
- **Ordering.** Half of the secondary patients come before the primary one in document order. The param priority, not
  document order, must decide placement.
- **Co-location mix.** About 10% of households are drawn from the same shard as a control. This holds for copy 0 only,
  because scaled copies get new ids.

**`messy`** adds the following on top of `stress`:

- **No direct patient reference.** Observation, DiagnosticReport, DocumentReference and Claim referencing only an
  Encounter; Specimen with no subject; and Media linked only through an encounter.
- **Chained links only.** Observation → Specimen → Patient, and Provenance → target.
- **Reference formats.**
  - Absolute URLs to the server's own base, only when `--server-base-url` is set (leave it unset for differential runs).
  - Foreign-base URLs, with ids that both collide and do not collide with local Patients. This includes `Patient.link`
    targets (`foreignLinkCollidingRate` and `foreignLinkNewIdRate`).
  - Contained Patients.
  - References to Patients that are never loaded.
- **Arrival order.** Patients are loaded last, so references point to Patients that arrive later.
- **`_postload`, applied over REST after import.**
  - Updates that move an Observation to another patient.
  - Patient deletes.
  - Transaction bundles with `urn:uuid` and conditional (`Patient?identifier=`) references.
  - InitialLoad `$import` cannot carry these changes.
- **Rule-placed Linkage and Device** (`rulePlaced`; set it to `null` to omit), written last to `Linkage-messy.ndjson` and
  `Device-messy.ndjson` with their own random stream, so every other output file is unchanged and the two files can be
  loaded as an incremental `$import`:
  - `linkagesSingleLocal`: one local Patient source, half with an extra Practitioner `alternate` item;
  - `linkagesTwoLocal`: two local Patient sources on different shards, with the `alternate` item first in
    `linkageAlternateFirstRate` (25%) of them;
  - `linkagesForeignOnly` and `linkagesForeignPlusLocal`: foreign-URL Patient sources, alone or after a local one;
  - `devicesForeignPatient` and `devicesWithoutPatient`.
  - Foreign ids alternate between ids that collide with a local Patient and new ids.

**`moderate`** (and **`moderate-messy`**, which adds the messy cases) is a mix for performance runs. It has the same kinds
of cross-patient resource, at lower rates, and draws secondary patients and Group members only from a pool
(`secondaryPoolFraction`, 25%) plus household members. On the 1,151-patient seed at 10 shards:

- 40.0% of patients have an inbound pointer;
- pointers per patient are p50 0, p99 40 and max 100 (6,201 pointers, 656 from Groups; 5,573 cross shards);
- 0.3% of compartment resources reference 2 or more patients.

The 15% multi-patient share and pointers in the tens cannot both hold. The seed has about 1,330 compartment resources per
patient, and about 90% of multi-patient resources cross shards at 10 shards. So 15% multi-patient means about 180
pointers per patient on average, or about 500 per patient when they land on 35% of patients. `moderate` keeps the pointer
targets. Use `stress` for the multi-patient share.

`report` writes these outputs:

- `_report/placement-report.json`:
  - the share of resources that are patient-placed, hashed (no clear patient) or replicated;
  - pointer statistics (contract rows, rows from Groups, and the cross-shard share);
  - a per-type breakdown;
  - external and dangling references;
  - `unanchored`, `indirect` (with the `via` resource and the patient it leads to) and `referenceTypes` samples for the
    load harness.
- `_report/cross-patient-samples.json`, listing the following for targeted pointer-path searches and updates:
  - secondary patients and their inbound resources, with param, home patient, the `external` flag and `compartmentMember`
    (false for rule-placed types such as Device, which `Patient/{id}/*` doesn't return);
  - households;
  - groups;
  - appointments;
  - links, with `external` and the original `reference` for foreign-URL targets;
  - `rulePlaced`: up to 200 Linkage and Device resources per case (`singleLocal`, `multiLocal`, `foreignOnly`,
    `foreignPlusLocal`, `noPatient` for Linkage; `localPatient`, `foreignPatientCollidingId`, `foreignPatientNewId`,
    `noPatient` for Device). Each has `searchParams` (`source` and `item`, or `patient`), `homeBucket`, `homeShard`,
    `primaryPatientId` (null when hashed), `locator` and `patients[]` with `patientId`, `reference`, `external`,
    `collidingWithLocalPatient`, `primary` and `pointer` (true when the contract writes a CompartmentPointer for it).
- `report --after-postload` writes the same two files to `_report-postload/`, for sweeps that run after `postload`:
  - It applies `_postload/updates.ndjson`, so Observations appear under their new subject.
  - It applies `deletes.ndjson`. Deleted Patients are excluded from every sample: secondary patients, inbound entries
    whose home patient was deleted, household, group, appointment and link members, and `indirect`.
  - Both files gain a `postload` section with `deletedPatientIds` and `updatedResources` (type, id, new subject).
  - Transaction-bundle resources get server-assigned ids, so they aren't included.
  - `--postload <loc,...>` applies several batches in the order they ran (default: the input's own `_postload`). For
    batches with `expected.json`, the PUTs of bundles planned to succeed (subject changes) count as updates.

### Measured placement (1,151-patient seed, 10 shards)

| | messy | stress |
|---|---:|---:|
| Resources | 1,557,264 | 1,547,605 |
| Patient-placed | 96.8% | 99.8% |
| Hashed, no clear patient | 2.95% | 0.0% |
| Replicated | 0.22% | 0.22% |
| Compartment resources referencing 2 or more patients (target 15% or more) | 16.3% | 16.6% |
| CompartmentPointer rows (from Groups) | 282,637 (11,041) | 272,209 (11,041) |
| CompartmentPointer rows that cross shards (statistic only) | 257,581 | 248,174 |
| Patients with an inbound pointer (target 30% or more) | 100% | 100% |
| Pointers per patient, p50 / p99 / max | 115 / 2,666 / 5,266 | 109 / 2,684 / 5,335 |
| Unanchored compartment resources (reachable through a chain) | 45,939 (45,709) | none |
| External Patient references (colliding with a local id) | 18,570 (12,370) | none |
| References to Patients never loaded | 3,103 | none |

The table covers copy 0. Pointer rows don't depend on the shard count, because the skip rule is bucket-level. At 2 shards,
messy gives 282,647 pointers, 193,575 of them cross shards. 148 come from Patient.link, and 55 link targets are
foreign URLs.

How to read it:

- Even with deliberately messy data, about 97% of resources are placed with their patient.
- The 3% with no clear patient are hashed. They stay reachable through the ResourceLocator and, for searches, through
  their chain.
- The 230 unanchored resources with no path at all are Specimens created without a subject on purpose.
- Pointers per patient are high because the stress rates (for example, `observationPerformerRate` 0.15) are set to
  stress the pointer path. Use `moderate` for a realistic mix.
- The 15%, 30% and 100% figures are all well above the targets.

## Output layout

Ungrouped (default):

```text
mixed-c{a}-{b}-NNNN.ndjson          every non-Patient resource of copies a..b, all types interleaved at random
late-patients-c{a}-{b}-NNNN.ndjson  the Patients of copies a..b, imported after the resources that reference them
```

The enriched seed folder also holds:

- `_enrichment/summary.json`, with every enrichment count;
- `_report/`;
- `_postload/`, containing `updates.ndjson`, `deletes.ndjson` and `transactions/txn-NNNN.json` (`postload-plan` also writes `expected.json`).

Pre-partitioned (`partition`; with `--routing-only`, only `_routing/` and `_manifests/` are written):

```text
shared/{Type}-c{a}-{b}-{seq}.ndjson                     replicated types (emitted only by copy 0)
shard-NN/{Type}-c{a}-{b}-{seq}.ndjson                   resources placed on shard NN
shard-NN/_routing/ResourceLocator-c{a}-{b}-{seq}.tsv    ResourceType, ResourceId, Bucket (type name; mapped to ResourceTypeId on load)
shard-NN/_routing/CompartmentPointer-c{a}-{b}-{seq}.tsv PatientId, ResourceType, ResourceId, HomeBucket
_manifests/partition-c{a}-{b}.json                      counts per shard, type and placement reason
```

In the pre-partitioned layout:

- Shard `NN` imports `shard-NN/` plus `shared/`.
- The baseline imports every `shard-NN/` plus `shared/`, which is the same data with the shared types loaded once.
- The routing tables are created by the core schema (version 123).

### Scaling and resume

The scaling works as follows:

- Copy `0` keeps the seed ids.
- Copy `k > 0` rewrites every non-shared id to `Guid(XxHash128("{k}/{id}"))`.
- References and string values equal to the resource's own id (for example `identifier.value`) are rewritten the same way, so every copy stays referentially intact. Absolute-URL references keep their base, and their id is rewritten.
- Shared types are emitted once, and references to them are kept.
- `shuffle` and `partition` scale identically.

`partition` skips a copy range whose `_manifests/partition-c{a}-{b}.json` already exists. `shuffle` does not resume. If a
batch failed part-way, delete its `*-c{a}-{b}-*` files, then re-run `New-UngroupedDataset.ps1 -SkipEnrich`.
## Local pre-partitioned run (placement experiment)

This run predates enrichment and loads each shard through its own single-database server, so it checks placement and counts,
not the sharded runtime (dictionary ids diverge per shard). It used a 16-core developer machine, SQL Server 2025
(`.\MSSQLSERVER01`) and Azurite.

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$tool = 'tools\PatientShardingSpike\bin\Release\net11.0\Fhir.PatientShardingSpike.dll'

# 1. Seed: about 1,150 Synthea patients.
.\tools\PatientShardingSpike\scripts\New-SeedData.ps1 -WorkDir D:\spike -Patients 1000

# 2. Partition into 2 shards in Azurite (npx azurite --silent --location D:\spike\azurite).
& $dotnet $tool partition --input D:\spike\seed --output azurite://sharding/c0 --shards 2 --copies 0-0 --max-file-mb 256

# 3. One server per database. Building R4.Web needs the repository SDK first on PATH.
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;$env:PATH"
.\tools\PatientShardingSpike\scripts\Start-LocalFhirServer.ps1 -Database sharding_baseline -Port 5100   # each in its own shell
.\tools\PatientShardingSpike\scripts\Start-LocalFhirServer.ps1 -Database sharding_shard00 -Port 5110
.\tools\PatientShardingSpike\scripts\Start-LocalFhirServer.ps1 -Database sharding_shard01 -Port 5111

# 4. Baseline, then the shards and routing backfill.
& $dotnet $tool import --server http://localhost:5100 --data azurite://sharding/c0 --target baseline
.\tools\PatientShardingSpike\scripts\Import-Shards.ps1 -Data azurite://sharding/c0 -Shards 2 -ServerTemplate 'http://localhost:511{0}' `
    -ShardConnectionTemplate 'server=.\MSSQLSERVER01;Initial Catalog=sharding_shard{0:D2};Integrated Security=true;TrustServerCertificate=true' `
    -CatalogConnection 'server=.\MSSQLSERVER01;Initial Catalog=sharding_catalog;Integrated Security=true;TrustServerCertificate=true'

# 5. Sizes.
& $dotnet $tool measure --connection 'server=.\MSSQLSERVER01;Initial Catalog=sharding_baseline;Integrated Security=true;TrustServerCertificate=true' --patients 1151 --target-gb 500
```

### Pre-partitioned results

| Step | Result |
|------|--------|
| Seed | 1,151 patients; 1,531,040 resources; 3.10 GB of NDJSON (1,330 resources and 2.7 MB per patient) |
| Partition, local disk, 2 shards | 8.1 s, about 190K resources/s (380 MB/s) on 16 cores |
| Partition, Azurite | 62 s (bound by the emulator, about 42 MB/s) |
| Shard balance | shard-00: 744,775; shard-01: 782,889; shared: 3,376 |
| Routing rows | ResourceLocator: 761,957 and 764,556; CompartmentPointer: 0 (each Synthea resource references only one patient) |
| Baseline `$import` (InitialLoad, 8 tasks) | 17m20s; 1,531,026 resources; 0 errors; about 1.47K resources/s. The server and SQL Server shared one machine. This run predates the UTF-8 fix and lost 14 lines (see Caveats). |
| Shard `$import`, both in parallel | shard-00: 748,151 resources in 14.9 min; shard-01: 786,265 in 14.9 min; 0 errors; about 1.72K resources/s combined. The counts equal the partition output, including `shared/` on each shard. |
| Backfill | Catalog: 16,384 buckets, map version 1. Locator rows: 761,957 in 5.6 s and 764,556 in 4.5 s, about 150K rows/s per shard. |
| Validation | All 1,526,513 locator rows resolve to a stored resource. |

### Ungrouped load, Azure dev environment (2 shards)

The messy dataset was shuffled with Patients last (1,557,369 resources), imported with IncrementalLoad `$import` into the
sharded server (catalog plus 2 shards) and into an unsharded baseline, then checked with `verify`.

| Step | Sharded | Baseline |
|------|---------|----------|
| `mixed-` files, 1,556,218 resources | 31m32s, about 823 resources/s, 0 errors | 31m07s, about 834 resources/s, 0 errors |
| `late-patients-` files, 1,151 Patients | 30 s, 0 errors | 30 s, 0 errors |
| Rows per type compared with the source | All 35 types match, replicated types are identical on both shards | All 35 types match |
| `verify` | Every resource is on the shard its `BucketId` maps to. All expected locators and pointers are present, except where this server image predates the Patient.link pointer change, plus Device, which that image hashed because it predates the Device placement rule. | OK |
| `postload` | Updates and deletes succeed; transactions with conditional references need search (M4) | All succeed |

### Measured SQL size (baseline database, schema 122)

The database holds 4.33 GB for 1,531,026 resources. That is **2,830 bytes per resource**, or **3.77 MB per patient**.
`Resource` accounts for 44% of it and the search-parameter tables for 56%.

| Type | Resources | Bytes per resource (data and indexes) |
|------|----------:|--------------------------:|
| Observation | 618,129 | 3,265 |
| Procedure | 191,690 | 1,775 |
| DiagnosticReport | 135,319 | 3,326 |
| ExplanationOfBenefit | 126,882 | 3,051 |
| Claim | 126,879 | 2,089 |
| DocumentReference | 66,419 | 4,330 |
| Encounter | 66,413 | 2,654 |
| MedicationRequest | 60,460 | 2,037 |
| Condition | 42,929 | 2,251 |
| All others | 96,906 | 1,000 to 8,000 |

## Target sizing (10 shards at about 500 GB each, 5 TB in total)

| | Per shard | Total (10 shards) |
|---|---:|---:|
| Patients | 132,800 | 1,328,000 |
| Resources | 176.6 M | 1.766 B |
| Seed copies (1,151-patient seed) | 115 | 1,154 |
| NDJSON | 358 GB | 3.58 TB |
| Buckets | 1,638 or 1,639 | 16,384 (about 81 patients each) |
| ResourceLocator rows | about 176 M, about 9 GB at 52 bytes per row (measured) | about 1.76 B |

A larger seed adds variety without changing the totals. For example, 11,510 patients would need 116 copies.
Run `New-SeedData.ps1 -Patients 10000`, then `New-UngroupedDataset.ps1 -Copies <total patients / seed patients>`.

### Time estimates (not yet measured on Azure)

- **Enrich and report.** Run once on the seed: 24 s and about 1 min for 1,151 patients.
- **Shuffle.** Measured 3.1 M resources (2 copies, 6.3 GB) in 35 s to local disk, about 89K resources/s on 16 cores. 1.766 B resources take about 5.5 h on one 16-core VM; split the copy ranges across VMs to go faster. Blob storage in the same region is not the bottleneck.
- **Routing rows for verify.** `partition --routing-only` placed 3.1 M resources in 14 s, about 220K resources/s, so about 2.2 h in total.
- **Partition (optional pre-partitioned path).** Partitioning is CPU-bound at about 12K resources per second per core, measured to local NVMe. 1.766 B resources take about 2.5 h on a 16-core VM, or about 1.3 h on 32 cores. Writing 3.6 TB to Blob storage in the same region at more than 1 GB/s is not the bottleneck. Use a VM with local NVMe or premium disk for the seed, for example D32ds_v5. Run `Invoke-ScaledPartition.ps1 -BatchSize 50` so that each batch makes good progress and can be resumed.
- **Sharded import.** The sharded server places each resource and fans every batch out to the shards. Until it is measured on Azure, use the per-shard figures below as the floor.
- **Per-shard import (pre-partitioned).** On the local machine one server imported about 1.5K resources/s. At that rate, 176.6 M resources per shard would take about 33 h, with all shards running in parallel. A Hyperscale database caps the transaction log at about 100 to 150 MB/s, which puts the floor for about 500 GB per shard at roughly 1.5 to 2 h. The real limit is import concurrency in the FHIR server: `TaskHosting:MaxRunningTaskCount`, the number of instances and their vCores. Measure throughput on the first 1% of shard-00 and scale workers until log rate or CPU saturates. Plan for 8 to 24 h.
- **Baseline import (80 vCores, 5 TB).** The log cap is the same, so the floor is about 10 h. Expect 24 h or more unless import concurrency is raised substantially.
- **Backfill (local experiments only).** Bulk-copies about 176 M narrow rows per shard. Expect under 1 h per shard, in parallel.

### Full-size run (10 Hyperscale shards, about 1 TB, moderate-messy)

The full-size spike loaded about 1 TB per server instead of 5 TB.
- **Environment.**
  - Sharded: 10 Hyperscale 8-vCore shards on one logical server, plus a catalog database.
  - Baseline: one Hyperscale 80-vCore database.
  - Both apps ran 8 replicas at 4 vCPU each.
  - Generation and loading ran on a D16s_v5 VM.
- **Dataset.**
  - The 1,151-patient seed, enriched with `--profile moderate-messy`: 1,543,657 resources per copy.
  - 223 copies: about 344 M resources and 257 K patients.
  - 28 batches of 8 copies. Each batch is 16 `mixed-cA-B-NNNN.ndjson` files (about 1.5 GB each) plus 16 `late-patients-cA-B-NNNN.ndjson` files. The output is ASCII-only.
- **Generation.**
  - One `shuffle` writes to Blob storage at about 1 copy per minute, single-threaded.
  - Running 5 batches at once (6 to 7 min per batch) produced all 223 copies in 46 min.
  - `partition --routing-only --shards 10` ran per batch alongside, at 25 to 70 s per batch.
- **Import.** Each batch runs `import --target mixed-cA-B- --mode IncrementalLoad`, then `late-patients-cA-B-`, into both servers in parallel.
  - First batch (12,325,617 resources) with `TaskHosting:MaxRunningTaskCount=2` per replica:
    - Sharded: 40 min, about 5,100 resources/s. Shard CPU was 8 to 18 %, log write 3 to 6 %.
    - Baseline: 72 min, about 2,850 resources/s. CPU 4 to 6 %, log write 22 to 33 %.
    - Both reconciled exactly, with 0 errors.
  - SQL was not saturated, so the FHIR server's import task concurrency was the limit.
  - The task count was then raised to 8, rolling the apps between batches. Rolling mid-import could re-run ranges, and that also rewrites locators and pointers.
  - At task count 8, with both servers loading at once:
    - Sharded: about 6,500 to 6,700 resources/s, or 31 to 32 min per batch. Copies 8 to 222 took about 15.4 h, including two failed ranges.
    - Baseline: about 3,500 to 4,500 resources/s, or 41 to 55 min per batch. CPU was about 11 %, log write 40 % on average and 65 % at most. The top wait was `LCK_M_S_XACT_MODIFY`.
- **Failed ranges.** The sharded import failed twice on one range, at the 8-15 and 24-31 batches.
  - In each failure, 23 to 30 processing jobs failed within 10 s, with `Execution Timeout Expired` in `SqlShardStore.PutResourceLocatorsAsync`.
  - These timeouts are not retried, so they fail the whole `$import`.
  - Both apps logged transport errors or "Operation cancelled" around the same time. The shards were nearly idle, and the baseline's single-database path survived the same events.
  - Re-running the batch completed it. Records that had already been imported were skipped, so nothing was duplicated.
- **Re-running a failed `$import`.** The server deduplicates `$import` requests by a hash of the request definition, and that includes requests whose job group failed. Submitting the same request again only re-polls the failed group. Pass a unique `--input-source <uri>` on each retry to start a new job group.
- **Verify.** `verify --orphans --pointer-grace 3600` over all 28 batches took 22 min. All 10 shards matched exactly:
  - 343,516,201 resource rows, including the replicated types on every shard;
  - 343,225,768 locators and 5,516,681 pointers;
  - 0 orphans, 0 rows on the wrong shard.

## Caveats

- **Input must be valid UTF-8.**
  - Synthea run on Windows with JDK 17 writes Latin-1 names, for example `Jiménez`. `New-SeedData.ps1` now passes `-Dfile.encoding=UTF-8`, and `normalize-synthea` re-encodes any Latin-1 lines it finds (12,579 in the seed).
  - `partition` rejects any line that is not valid UTF-8.
  - Why: `$import` splits a file into 10 MB ranges and counts each line's bytes after decoding it. An invalid byte decodes to U+FFFD, which re-encodes to 3 bytes, so the running byte count drifts ahead of the real file position. A line that straddles a range boundary is then silently skipped and still reported with 0 errors. Before the fix, 14 resources were lost this way.
  - Valid UTF-8 is not enough. A range that starts inside a multi-byte character decodes its continuation bytes to U+FFFD as well, so the same drift can drop a line. `shuffle` therefore writes ASCII-only output by escaping every non-ASCII character as `\uXXXX`. The JSON values are unchanged, and the shuffle log reports how many lines were escaped. Pass `--keep-non-ascii` to turn this off.
- **The seed is not payer-shaped.** In Synthea, ExplanationOfBenefit and Claim are 1:1 with encounters, and payer data is typically more claim-heavy. Re-run `measure` on any sample that is closer to the target shape and recompute the copies.
- **Synthea itself has no cross-patient references.** Every pointer comes from `enrich`.
- **`normalize-synthea` reshapes the seed.** It resolves Synthea's conditional references (`Patient?identifier=...`) to plain `Type/id`, de-duplicates Medication and drops Synthea's Provenance. The messy profile then adds its own Provenance.
- **Consent's only Patient-compartment param is `patient`.** An `actor` that is another patient therefore creates no pointer.
- **Groups are placed with their first member.** Large Groups fan out to thousands of pointers, up to about 5.3K per patient in the stress profile. Groups that span copies keep a `-copy0` id suffix.
- **`--server-base-url` is for sharded-only runs.** When set, it must match the sharded server's public URL, otherwise those references are treated as external. Leave it unset when the same data also goes to the baseline.
- **`verify` has not yet been run against a real sharded database.** The local SQL instance is at schema 122, without the core routing tables. Run `verify` before `postload`, because postload changes the expected placement.
- **Local throughput is not representative.** One machine ran both the FHIR server and SQL Server, so the numbers do not represent Hyperscale.