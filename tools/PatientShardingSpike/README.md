# PatientShardingSpike

Data generation, partitioning and loading for the patient-centric sharding spike
([ADR 2611](../../docs/arch/Proposals/adr-2611-sql-shard-coordinator.md), sections 1, 2 and 6).

The tool takes a Synthea seed population and scales it to the target size with unique ids. It places every resource
into one of 16,384 virtual buckets, maps each bucket to a shard, and writes per-shard NDJSON ready for `$import`. It
also writes the routing rows (`ResourceLocator`, `CompartmentPointer`) and loads them, together with the catalog
`ShardMap`, after the import.

> Developer tooling for a performance spike. It is not part of the product and is not shipped.

## Pipeline

```text
New-SeedData.ps1            Synthea -> normalize-synthea -> seed/ (one NDJSON file per type)
Invoke-ScaledPartition.ps1  partition --copies a-b (resumable batches) -> shard-NN/, shared/, shard-NN/_routing/, _manifests/
Import-Shards.ps1           import (every shard in parallel, plus the baseline) -> backfill (routing and catalog)
measure                     per-type rows and bytes, and the scale factor needed for a target size
```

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

## Placement contract

These rules are implemented in `Placement/` and covered by `PatientShardingSpike.UnitTests`. They must match the
canonical implementation in `Microsoft.Health.Fhir.SqlServer`.

| Rule | Value |
|------|-------|
| Bucket | `XxHash64.HashToUInt64(UTF8(key), seed 0) % 16384` |
| Key | the Patient id for Patient and for patient-placed resources; `"{ResourceType}/{id}"` for hashed types. Ids are hashed case-sensitively, exactly as stored. |
| Default map | `shard = bucket * N / 16384` (integer division) |
| Primary patient | Uses the R4 Patient CompartmentDefinition params, in the order `subject`, `patient`, `beneficiary`, then the remaining params in definition order. Within a param, the first local `Patient/{id}` reference in document order wins. Absolute URLs and contained references are ignored. |
| Linkage | Placed by its `source` item when that item is a Patient reference; otherwise hashed. |
| Replicated types | Practitioner, PractitionerRole, Organization, Location, HealthcareService, Medication, Substance and the conformance types. Each has a home bucket of `hash("{Type}/{id}")` and is written to `shared/`, which every shard imports. Replication takes precedence over compartment membership. Turn it off with `--replicate-reference-types false`. |
| Device | Placed with its patient (not replicated). |
| ResourceLocator | One row for every resource of a Patient-compartment member type, including resources hashed because they had no patient reference. Patient and replicated types are excluded. The row is written to the shard that owns `hash("{Type}/{id}")`. |
| CompartmentPointer | One row for each additional patient whose compartment contains the resource, when that patient's shard differs from the resource's shard. The row is written to that patient's shard. |

## Output layout

```text
shared/{Type}-c{a}-{b}-{seq}.ndjson                     replicated types (emitted only by copy 0)
shard-NN/{Type}-c{a}-{b}-{seq}.ndjson                   resources placed on shard NN
shard-NN/_routing/ResourceLocator-c{a}-{b}-{seq}.tsv    ResourceType, ResourceId, Bucket (type name; mapped to ResourceTypeId by backfill)
shard-NN/_routing/CompartmentPointer-c{a}-{b}-{seq}.tsv PatientId, ResourceType, ResourceId, HomeBucket
_manifests/partition-c{a}-{b}.json                      counts per shard, type and placement reason
```

Shard `NN` imports `shard-NN/` plus `shared/`. The baseline imports every `shard-NN/` plus `shared/`, which is the same
data with the shared types loaded once.

### Scaling and resume

The scaling works as follows:

- Copy `0` keeps the seed ids.
- Copy `k > 0` rewrites every non-shared id to `Guid(XxHash128("{k}/{id}"))`.
- References and string values equal to the resource's own id (for example `identifier.value`) are rewritten the same way, so every copy stays referentially intact.
- Shared types are emitted once, and references to them are kept.

`partition` skips a copy range whose `_manifests/partition-c{a}-{b}.json` already exists, so re-running
`Invoke-ScaledPartition.ps1` resumes after the last complete batch. If a batch failed part-way, delete its
`*-c{a}-{b}-*` files before re-running it.

The routing DDL (`Sql/RoutingTables.sql`, `Sql/CatalogTables.sql`) follows the ADR shape and is isolated so the core
implementation's DDL can replace it.

## Local end-to-end run

This run used a 16-core developer machine, SQL Server 2025 (`.\MSSQLSERVER01`) and Azurite.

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

### Results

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
Run `New-SeedData.ps1 -Patients 10000`, then `Invoke-ScaledPartition.ps1 -Copies <total patients / seed patients>`.

### Time estimates (not yet measured on Azure)

- **Partition.** Partitioning is CPU-bound at about 12K resources per second per core, measured to local NVMe. 1.766 B resources take about 2.5 h on a 16-core VM, or about 1.3 h on 32 cores. Writing 3.6 TB to Blob storage in the same region at more than 1 GB/s is not the bottleneck. Use a VM with local NVMe or premium disk for the seed, for example D32ds_v5. Run `Invoke-ScaledPartition.ps1 -BatchSize 50` so that each batch makes good progress and can be resumed.
- **Shard import.** On the local machine one server imported about 1.5K resources/s. At that rate, 176.6 M resources per shard would take about 33 h, with all shards running in parallel. A Hyperscale database caps the transaction log at about 100 to 150 MB/s, which puts the floor for about 500 GB per shard at roughly 1.5 to 2 h. The real limit is import concurrency in the FHIR server: `TaskHosting:MaxRunningTaskCount`, the number of instances and their vCores. Measure throughput on the first 1% of shard-00 and scale workers until log rate or CPU saturates. Plan for 8 to 24 h.
- **Baseline import (80 vCores, 5 TB).** The log cap is the same, so the floor is about 10 h. Expect 24 h or more unless import concurrency is raised substantially.
- **Backfill.** The backfill bulk-copies about 176 M narrow rows per shard. Expect under 1 h per shard, in parallel.

## Caveats

- **Input must be valid UTF-8.**
  - Synthea run on Windows with JDK 17 writes Latin-1 names, for example `Jiménez`. `New-SeedData.ps1` now passes `-Dfile.encoding=UTF-8`, and `normalize-synthea` re-encodes any Latin-1 lines it finds (12,579 in the seed).
  - `partition` rejects any line that is not valid UTF-8.
  - Why: `$import` splits a file into 10 MB ranges and counts each line's bytes after decoding it. An invalid byte decodes to U+FFFD, which re-encodes to 3 bytes, so the running byte count drifts ahead of the real file position. A line that straddles a range boundary is then silently skipped and still reported with 0 errors. Before the fix, 14 resources were lost this way.
- Synthea is not payer-shaped. ExplanationOfBenefit and Claim are 1:1 with encounters here, and payer data is typically more claim-heavy. Re-run `measure` on any sample that is closer to the target shape and recompute the copies.
- Synthea produces no cross-patient references, so `CompartmentPointer` is empty. The partitioner's pointer logic is covered by unit tests.
- `normalize-synthea` resolves Synthea's conditional references (`Patient?identifier=...`) to plain `Type/id`, de-duplicates Medication and drops Provenance, which references many resources and is not part of the patient compartment.
- Pointers are compared at shard granularity. A pointer row is emitted only when the additional patient's shard differs from the resource's shard.
- Local throughput (one machine running both the FHIR server and SQL Server) does not represent Hyperscale.
