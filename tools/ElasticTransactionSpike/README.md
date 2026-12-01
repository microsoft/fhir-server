# Elastic transaction spike (ADR 2611, next step 2)

This throwaway spike decides how the shard coordinator in
[ADR 2611](../../docs/arch/Proposals/adr-2611-sql-shard-coordinator.md) commits cross-shard FHIR
transaction bundles:

- with **Azure SQL elastic database transactions** (section 5), or
- with the **custom staged two-phase commit** fallback.

The spike is not part of `Microsoft.Health.Fhir.sln` and is not shipped.

## Questions it answers

1. Does `System.Transactions.TransactionScope` over Microsoft.Data.SqlClient promote to an Azure
   global transaction without MSDTC on **.NET 11 on Linux**? The documentation still says
   ".NET Framework only".
2. Does that work on **Hyperscale**? Support there is undocumented. The spike also checks General
   Purpose for comparison.
3. Does it work across **two logical servers** joined by a server communication link?
4. Are outcomes **atomic** under fault injection?
5. What does it **cost** in commit latency, lock hold time, and throughput?
6. Does it work with the repo's real write path? The `merge` workload calls `MergeResources` on
   each shard. It calls `MergeResourcesBeginTransaction` and `MergeResourcesCommitTransaction`
   under `TransactionScopeOption.Suppress`, as ADR section 5 describes.

### Decision criteria

Elastic transactions are viable for the coordinator only if all of the following hold.
Otherwise the coordinator uses the staged two-phase commit fallback.

- `probe` reports `promoted: true`. That means a non-empty `DistributedIdentifier`, and
  `sys.dm_tran_active_transactions` shows the same global transaction on every participant.
- The probe passes for Hyperscale on the same server and across servers, and for the `merge`
  workload.
- Every `faults` scenario ends all-or-nothing, with no partial outcome, after the in-doubt
  window resolves.
- Commit latency p95 is acceptable against the single-database baseline that `bench` reports.

## App

The app is `net11.0`. It uses `Microsoft.Data.SqlClient` and `Azure.Identity`, and prints one
`RESULT {json}` line per command.

| Command | What it does |
|---|---|
| `init` | Creates and seeds the simple workload tables, or validates the FHIR schema for `--workload merge`. |
| `init-schema` | Applies the FHIR schema with the SchemaManager console (`--schema-manager <dll>`). This is needed for `--workload merge`. |
| `probe` | Runs one `TransactionScope` across all targets. Reports promotion from the client (`DistributedIdentifier`, `PromoterType`) and from server DMVs. |
| `bench` | Measures latency p50/p95/p99, commit time, lock hold time, and throughput at each `--concurrency`. Compares the single-database baseline with distributed transactions. |
| `faults` | Runs fault scenarios and verifies all-or-none. The scenarios kill a participant session, force timeouts, and crash the client (a child process) before, during, and after commit. |
| `soak` | Runs distributed transactions for `--duration-seconds`. It can run while a failover is forced. |
| `all` | Runs `init`, `probe`, `bench`, and `faults`. |

Common options:

- `--targets <server/db>,<server/db>`: two or more targets for N participants.
- `--auth entra|integrated|sql`. Entra uses `DefaultAzureCredential`, and `AZURE_CLIENT_ID`
  selects a user-assigned identity.
- `--workload simple|merge`
- `--scope-timeout-seconds`
- `--iterations`
- `--concurrency 1,8,32`
- `--fault-repeats`
- `--label`
- `--output <file>`
- `--trust-server-certificate`

Run with no arguments for the full usage.

**Promotion works only against Azure SQL Database.** Against on-premises SQL Server, the second
enlistment requires MSDTC, so .NET throws `NotSupportedException` ("Implicit distributed
transactions have not been enabled"). The app reports this as `promoted: false`. That is expected
locally and is not a failure of the spike.

## Local verification

The checks below ran on Windows against SQL Server 2025 with `--auth integrated`:

- **Build:** 0 errors.
- **Publish bundle:** `infra/scripts/Build-SpikeImage.ps1` produces `.spike/bundle.tgz`, about
  53 MB. It contains the spike and the SchemaManager console.
- **Promotion, with two targets:** `probe` correctly reports `promoted: false` and the
  MSDTC-required error. This is expected locally.
- **`bench`, `faults`, and `soak`, with one target:** These exercise a local, non-promoted
  transaction. They validate the harness logic:
  - latency and lock measurement;
  - `KILL` and timeout handling;
  - client crash child processes;
  - outcome verification.

  Both workloads passed. For `merge`:
  - `init-schema` applied schema v122 to both databases.
  - `bench` with 50 iterations at c=1 and c=4 took about 7–8 ms per transaction.
  - All 13 `faults` scenarios passed: `KILL` gives `TransactionInDoubt` and outcome *none*;
    timeout gives `TransactionAborted(Timeout)` and outcome *none*; crash during commit gives
    outcome *all* or *none*.
- **Infrastructure:**
  - `az bicep build` of `infra/spike.bicep` is clean.
  - All PowerShell scripts parse.
  - Nothing has been deployed.

Not verified locally:

- promotion itself, and the distributed paths of `bench` and `faults` (Azure only);
- the Docker image (no local Docker; the image is built by `az acr build`);
- managed identity token acquisition on the VM and in ACI.

## Running in Azure

There are two modes. Both default to subscription `fhir-server-sandbox` in `westus2`. The scripts
refuse to touch `msh-fhir-ci`, and they only delete resources tagged
`purpose=elastic-transaction-spike`.

### Add-on mode (recommended)

This mode reuses the patient-sharding dev environment (`tools/PatientShardingSpike/infra`,
`dev.bicepparam`, RG `rg-patient-sharding-spike-dev`). That environment provides two shard servers
with a communication link, a user-assigned managed identity that is the Entra admin, and a
load-client VM.

The add-on puts **separate** spike databases on those servers, so the shard databases stay clean:

- `spike-hs-a` and `spike-hs-b` (Hyperscale Gen5, 2 vCores) on shard server 0;
- `spike-hs-c` on shard server 1;
- optionally `spike-gp-a` and `spike-gp-b` (General Purpose Gen5, 2 vCores) on shard server 0.

The spike runs on the VM over SSH, using the VM's managed identity.

```powershell
cd tools/ElasticTransactionSpike/infra/scripts
az login; az account set -s 11a09cd2-9add-4367-9951-bbe32d977d66

./Deploy-Spike.ps1 -Mode AddOn -ResourceGroupName rg-patient-sharding-spike-dev   # add -NoGeneralPurpose to skip GP
./Invoke-Spike.ps1 -Steps probe -SshKeyPath ~/.ssh/id_rsa                         # minutes: the go/no-go answer
./Invoke-Spike.ps1 -SshKeyPath ~/.ssh/id_rsa                                      # full matrix
./Remove-Spike.ps1                                                                # deletes only spike-* DBs + ~/etx-spike on the VM
```

### Standalone mode (fallback)

This mode needs no dependency on the dev environment. It creates its own RG
`rg-elastic-transaction-spike` containing:

- a UAMI as the Entra admin;
- two servers with a communication link;
- the Hyperscale and GP databases;
- an ACR Basic.

It builds the image with `az acr build` and runs each step in Azure Container Instances.

```powershell
./Deploy-Spike.ps1 -Mode Standalone -ResourceGroupName rg-elastic-transaction-spike
./Invoke-Spike.ps1 -Steps probe
./Invoke-Spike.ps1
./Remove-Spike.ps1   # deletes the RG only if it is tagged purpose=elastic-transaction-spike
```

### Scenario matrix

| Pair | Databases | `simple` | `merge` |
|---|---|---|---|
| `hs-same-server` | `spike-hs-a` + `spike-hs-b` | probe, bench, faults | init-schema, probe, bench, faults |
| `hs-cross-server` | `spike-hs-a` + `spike-hs-c` (communication link) | probe, bench, faults | init-schema, probe, bench, faults |
| `gp-same-server` | `spike-gp-a` + `spike-gp-b` | probe, bench, faults | — |

- `bench` and `faults` run only for pairs whose `probe` promoted.
- `soak` runs for 600 s at c=16 on `simple` / `hs-same-server`.
- `-Quick` shrinks iterations and repeats.
- `-Steps` selects any of `probe, bench, faults, merge, soak`.
- Results go to `.spike/results/<timestamp>/`, one JSON file per step plus `summary.json`.
- The script exits with 1 if any step fails.

### Cost and time (westus2, pay-as-you-go, approximate)

| | Hourly | Notes |
|---|---|---|
| Add-on, with GP | about $2.1 | 3 × HS 2 vCores at about $0.37, plus 2 × GP 2 vCores at about $0.50. This is on top of the dev environment's ~$75/day. |
| Add-on, `-NoGeneralPurpose` | about $1.1 | |
| Standalone | about $2.3 | Adds ACR Basic at about $0.17/day and ACI at about $0.1/h while steps run. |

Expected wall-clock time:

- Deploy the add-on databases: 5–15 min.
- Publish the bundle locally: about 10 min.
- Probe only: a few minutes.
- Full matrix: about 60–90 min.

A 3–4 h session in add-on mode costs about $6–9 beyond the dev environment. Run
`Remove-Spike.ps1` right after.

### Required roles (activate with PIM before deploying)

- **Add-on:**
  - Contributor on `rg-patient-sharding-spike-dev`. The add-on makes no role assignments.
  - An SSH key authorized for the VM's admin user.
  - Your IP must be allowed by the dev environment's NSG and SQL firewall.
- **Standalone:** Owner on the subscription or RG, or Contributor plus Role Based Access Control
  Administrator. This is needed for the `AcrPull` assignment to the UAMI.

The spike connects as the UAMI, which is the Entra admin of the servers. No SQL users or
`db_owner` grants are needed, and `KILL` (used by `faults`) is allowed for the server admin.

## Azure results (westus2, December 2026)

The spike ran on the dev environment's load VM: Ubuntu 24.04, .NET 11.0.0, Microsoft.Data.SqlClient 7.1.2.
It used 2-vCore Hyperscale and 2-vCore General Purpose databases.

**Verdict: elastic transactions are viable.** Every decision criterion held for Hyperscale on the same
server, Hyperscale across two servers joined by a communication link, and General Purpose.

- **Promotion.**
  - Every probe promoted with promoter type `1c742caf-6680-40ea-9c26-6b6846079764`.
  - The client's `DistributedIdentifier` equalled `transaction_uow` on every participant.
  - The non-delegating participant showed a `DTCXact` enlistment.
  - The first, cold distributed commit took about 330–420 ms. Steady-state promotion takes about 2.5–3 ms.
- **Overhead at c=1 (p50 total).**

  | Workload | Configuration | Single-database p50 | Distributed p50 |
  |---|---|---|---|
  | `simple` | Hyperscale | 5.4 ms | 13.5 ms |
  | `simple` | General Purpose | 8.7 ms | 18.9 ms |
  | `merge` | Hyperscale, same-server | 21.5 ms | 30.4 ms |
  | `merge` | Hyperscale, cross-server | 20.9 ms | 31.3 ms |

  - Lock hold time is about 2–3× the single-database value.
  - `simple` throughput is about 40–50% of single-database throughput.
  - With `merge` at c≥8, the distributed run is *faster* than the baseline. The single-database
    baseline writes both participants' rows to one database, so it carries twice the load.
- **Faults.** All 15 scenarios passed in every configuration: 3 repeats each, with no partial outcome.
  - Killing participant 0, which holds the promotable enlistment, surfaces
    `TransactionInDoubtException` to the client, even though the transaction resolves to rolled back.
    The caller must treat in-doubt as "outcome unknown" and re-read.
  - Killing participant 1 surfaces error 40197 (8522).
  - A participant timeout surfaces error 40197 (1206).
- **Soak.** `simple` Hyperscale same-server ran for 10 minutes at c=16 with no failures and no partial outcomes:
  - 415,036 distributed commits, about 690 tps;
  - p50 21.3 ms, p99 46.9 ms;
  - the longest gap between commits was 0.13 s.

The SchemaManager's `--authentication-type` option is obsolete and no longer acquires a token.
`init-schema` therefore passes `Authentication=Active Directory Managed Identity` in the connection string.
