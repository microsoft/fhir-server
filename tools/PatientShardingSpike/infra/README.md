# Patient-centric sharding spike: performance environment

Infrastructure as code for comparing the patient-centric sharded SQL design
([ADR 2611](../../../docs/arch/Proposals/adr-2611-sql-shard-coordinator.md)) against a single large
Hyperscale database. A single resource group holds both stacks, so they share the network, the
registry, the image, the load client, and the monitoring.

| Stack | SQL | App |
|-------|-----|-----|
| Sharded | `fhir-catalog` (2 vCores) and `fhir-shard-00` … `fhir-shard-09` (Hyperscale, 8 vCores each) | Container App `fhir-sharded` with `SqlServer:Sharding` enabled |
| Baseline | `fhir-baseline` (Hyperscale, 80 vCores) | Container App `fhir-baseline` with single-database settings |

Total SQL compute is 80 shard vCores, 2 catalog vCores, and 80 baseline vCores, for 162 vCores.
`dev.bicepparam` deploys the same topology at a small size: 2 shards × 2 vCores on 2 servers.

> **Cost:** the default environment costs roughly **USD 950–1,000 per day**. Tear it down when a
> test run is finished. See [Estimated cost](#estimated-cost).

## Contents

| Path | Purpose |
|------|---------|
| `main.bicep` | Subscription-scope entry point. Creates the resource group and calls `modules/environment.bicep`. |
| `main.bicepparam` | The 10-shard performance environment. |
| `dev.bicepparam` | Small 2-shard development environment. |
| `modules/` | Network, SQL servers and databases, communication links, storage, ACR, Container Apps, load client VM, and cloud-init. |
| `scripts/Test-Prerequisites.ps1` | Read-only pre-flight checks: quota, SKUs, providers, roles, policy, and the Bicep build. |
| `scripts/Deploy-ShardingSpike.ps1` | Pre-flight, infrastructure, image build, and apps, in one command. |
| `scripts/Build-FhirImage.ps1` | Builds `build/docker/Dockerfile` with ACR Tasks. Docker is not needed locally. |
| `scripts/Remove-ShardingSpike.ps1` | Deletes the spike resource group and nothing else. |
| `queries/sql-shard-comparison.kql` | Log Analytics queries that compare per-shard and baseline CPU, IO, log rate, and waits. |

## Architecture

```mermaid
flowchart LR
    subgraph VNet["VNet 10.60.0.0/16"]
        VM["Load client VM<br/>D16s_v5, PerfTester"]
        subgraph CAE["Container Apps environment (internal)"]
            S["fhir-sharded<br/>8 × 4 vCPU"]
            B["fhir-baseline<br/>8 × 4 vCPU"]
        end
    end
    S -->|catalog: bucket → shard| CAT[("fhir-catalog")]
    S --> SH[("fhir-shard-00 … 09<br/>10 × 8 vCores")]
    B --> BL[("fhir-baseline<br/>80 vCores")]
    VM -->|HTTP| S
    VM -->|HTTP| B
    S & B -->|managed identity| ST[("Storage: import container")]
    ACR["ACR"] -.->|image| CAE
    SH & BL & CAT -.->|diagnostics| LA["Log Analytics + App Insights"]
```

- **Identity:** a user-assigned managed identity, `id-<prefix>-fhir`, is the Microsoft Entra admin of
  every SQL server. The servers use Entra-only authentication, so no SQL passwords exist. The
  Container Apps and the load client use this identity for SQL and ACR. The FHIR server reads and
  writes blob storage (`$import` and `$export`) with each app's system-assigned identity, which has
  Storage Blob Data Contributor on the account. So that the load harness can read Azure Monitor
  metrics and telemetry, the identity also has Monitoring Reader on every database and both apps,
  and Reader on Application Insights.
- **Network:** Container Apps run in an internal environment on `snet-aca`, reached only from inside
  the VNet through a private DNS zone. The load client is on `snet-load`. Its NSG allows SSH only from
  the deploying operator's public IP. SQL and storage accept the two subnets through service
  endpoints, plus the operator IP through a firewall rule.
- **FHIR security is disabled** on both apps (`FhirServer__Security__Enabled=false`), which is
  acceptable only because ingress is internal to the VNet. Do not expose these apps publicly.
- **Storage policy:** the sandbox subscription denies storage accounts that have no network security
  perimeter (NSP) association. The template creates an NSP with a Learning-mode association, and tags
  the account `nsp-managed=true`.
- **Shard servers:** `shardServerCount` (default 1) spreads the shards across logical servers, with
  shard *i* on server *i* mod *n*. With more than one server, the template creates a server
  communication link for each pair of servers. Elastic transactions across servers require these
  links. Shards on a single server need no links.
- **Monitoring:** each database sends its metrics (`Basic`, `InstanceAndAppAdvanced`,
  `WorkloadManagement`) and its Query Store, wait, error, timeout, block, and deadlock logs to Log
  Analytics. Both apps send telemetry to one Application Insights resource. Both report the same
  `cloud_RoleName` ("Microsoft FHIR Server"), so tell them apart by `cloud_RoleInstance`
  (`AppRoleInstance`), which starts with the revision name, e.g. `fhir-sharded--0000003-...`.

### App settings for the sharded app

The template generates this configuration as environment variables:

```text
SqlServer__ConnectionString                     = <catalog connection string>
SqlServer__Sharding__Enabled                    = true
SqlServer__Sharding__BucketCount                = 16384
SqlServer__Sharding__CatalogConnectionString    = <catalog connection string>
SqlServer__Sharding__Shards__<i>__Id            = <i>
SqlServer__Sharding__Shards__<i>__ConnectionString = <shard i connection string>
```

Every connection string uses
`Authentication=Active Directory Managed Identity;User Id=<fhir identity client id>`.
The baseline app sets `SqlServer__ConnectionString` to `fhir-baseline` and
`SqlServer__Sharding__Enabled=false`.

## Prerequisites

1. **Tools:** Azure CLI 2.60 or later (with Bicep, which `az bicep install` provides), PowerShell 7,
   and an SSH key pair (`ssh-keygen -t ed25519`).
2. **Roles (activate in PIM first),** at the scope of subscription `fhir-server-sandbox`
   (`11a09cd2-9add-4367-9951-bbe32d977d66`):
   - **Owner**, or
   - **Contributor** plus **Role Based Access Control Administrator** (or User Access Administrator).

   The deployment creates the resource group at subscription scope and creates role assignments
   (AcrPull, and Storage Blob Data Contributor for the identities). Contributor alone fails at the
   first role assignment. `Test-Prerequisites.ps1` reports a **FAIL** for roles until PIM is active.
3. **Pushed branch:** the default image build compiles the branch from GitHub, so push your commits to
   `feature/patient-centric-sharding` (or pass `-RepoBranch`) before deploying.

## Commands

All commands run from this directory: `tools/PatientShardingSpike/infra`.

```powershell
az login
az account set --subscription 11a09cd2-9add-4367-9951-bbe32d977d66
```

### 1. Pre-flight (read-only)

```powershell
./scripts/Test-Prerequisites.ps1                                  # 10-shard environment
./scripts/Test-Prerequisites.ps1 -ParameterFile ./dev.bicepparam  # dev environment
./scripts/Test-Prerequisites.ps1 -WhatIf                          # also runs 'az deployment sub what-if'
```

The script exits non-zero if any check reports **FAIL**.

### 2. Deploy

```powershell
# 10-shard performance environment (prompts for DEPLOY confirmation)
./scripts/Deploy-ShardingSpike.ps1 -ParameterFile ./main.bicepparam -ConfirmFullSize

# The same, with the shards spread over 2 servers, which exercises cross-server elastic transactions
./scripts/Deploy-ShardingSpike.ps1 -ParameterFile ./main.bicepparam -ConfirmFullSize -ShardServerCount 2

# Small dev environment: 2 shards on 2 servers, in rg-patient-sharding-spike-dev
./scripts/Deploy-ShardingSpike.ps1 -ParameterFile ./dev.bicepparam
```

`-ParameterFile` is required. A parameter file with more than 40 SQL vCores also needs
`-ConfirmFullSize`, so a dev command can't create the full-size environment by accident.

The script runs these steps:

1. Pre-flight.
2. Infrastructure, without the apps (about 20–40 minutes, mostly creating the Hyperscale databases).
3. `az acr build` of the FHIR image (about 15–25 minutes).
4. The apps on the new image.

Useful switches:

| Switch | Effect |
|--------|--------|
| `-InfrastructureOnly` | Stop after step 2. |
| `-SkipCommunicationLinks` | Don't redeploy the server communication links. Use this on app rollouts once the links exist; the links API can return transient 500s that leave a deployment hanging. |
| `-SkipInfrastructure` | Skip step 2 when the infrastructure already exists. The script refuses to run if the target resource group doesn't exist. |
| `-ConfirmFullSize` | Required when the parameter file deploys more than 40 SQL vCores. |
| `-SkipImageBuild -ImageTag <tag>` | Deploy the apps on an existing image tag. |
| `-ImageSource Local` | Build from the local working tree instead of GitHub. This needs a normal clone, not a git worktree. |
| `-RepoBranch <branch>` | The branch to build and to clone on the load client. |
| `-ResourceGroupName <name>` | Override the resource group, for example to run two environments side by side. |
| `-AllowedSourceIp <ip or cidr>` | The operator address for the SSH, SQL, and storage firewalls. The default is your current public IP. If your outbound NAT rotates the source IP, pass a range such as `203.0.113.40/29`. |
| `-SshAllowedSources <list>` | Extra SSH sources (IPs, CIDRs, or service tags), one NSG rule each. Use this when SSH leaves your network from different addresses than HTTPS, for example through a corporate SSH proxy. Every deployment rewrites the NSG's rule list, so pass the same value on every run. |
| `-Force` | Skip the confirmation prompt. |

To deploy without the script, set the parameters that the `.bicepparam` files read from the
environment, then call the Azure CLI:

```powershell
$env:SPIKE_SSH_PUBLIC_KEY        = Get-Content ~/.ssh/id_ed25519.pub -Raw
$env:SPIKE_ALLOWED_SOURCE_IP     = (Invoke-RestMethod https://api.ipify.org)
$env:SPIKE_OPERATOR_PRINCIPAL_ID = az ad signed-in-user show --query id -o tsv
$env:SPIKE_DEPLOY_APPS           = 'false'     # 'true' after the image exists in the ACR
az deployment sub create -l westus2 -n shardspike-infra -f main.bicep -p main.bicepparam
```

Other environment variables: `SPIKE_RESOURCE_GROUP`, `SPIKE_SHARD_SERVER_COUNT`, `SPIKE_IMAGE_TAG`,
and `SPIKE_REPO_BRANCH`.

### 3. Roll the apps to a new build

```powershell
$acr = az deployment sub show -n <infra deployment name> --query properties.outputs.acrName.value -o tsv
$tag = ./scripts/Build-FhirImage.ps1 -RegistryName $acr
./scripts/Deploy-ShardingSpike.ps1 -ParameterFile <the environment's .bicepparam> -SkipPreflight -SkipInfrastructure -SkipImageBuild -SkipCommunicationLinks -ImageTag $tag -Force
```

Pass the same `-ParameterFile`, `-ResourceGroupName`, `-ShardServerCount`, `-AllowedSourceIp`, and
`-SshAllowedSources` that created the environment, because the roll redeploys the whole template.

`Build-FhirImage.ps1` tags each image with the first 12 characters of the commit SHA, plus `latest`.

### 4. Use the load client

```powershell
$rg = 'rg-patient-sharding-spike'
$ip = az vm show -d -g $rg -n vm-shardspike-load --query publicIps -o tsv
ssh azureuser@$ip
```

If SSH connects and then closes immediately, the NSG is probably not admitting your SSH source
address. Behind a corporate proxy, SSH can leave from different addresses than the HTTPS calls that
detect `-AllowedSourceIp`. Redeploy with `-SshAllowedSources` covering those addresses. Until then,
`az vm run-command invoke -g $rg -n vm-shardspike-load --command-id RunShellScript --scripts '<cmd>'`
runs commands on the VM without SSH.

On the VM, cloud-init runs these steps:

- installs the .NET SDK pinned by `global.json`, plus the Azure CLI, azcopy, and go-sqlcmd;
- clones the branch to `~/fhir-server`;
- builds `tools/PerfTester`.

It writes `/var/lib/sharding-spike/ready` when finished. The log is
`/var/log/sharding-spike-setup.log`. `/etc/profile.d/sharding-spike.sh` exports the endpoints:

```bash
echo $FHIR_SHARDED_URL $FHIR_BASELINE_URL   # internal app URLs
curl -s $FHIR_SHARDED_URL/metadata | head -c 300
az login --identity --client-id $SPIKE_IDENTITY_CLIENT_ID   # uses the fhir identity (SQL admin, blob contributor)
sqlcmd -S $SPIKE_CATALOG_SQL_SERVER -d fhir-catalog --authentication-method ActiveDirectoryManagedIdentity \
  -U $SPIKE_IDENTITY_CLIENT_ID -Q "SELECT TOP 5 * FROM sys.tables"
```

PerfTester reads its settings from `App.config`, which the build copies to
`PerfTester.dll.config`. Point it at one app at a time. For example, to run 512 concurrent HTTP
creates from ndjson in the import container:

```bash
cd ~/fhir-server/tools/PerfTester
cfg=$(find bin/Release -name PerfTester.dll.config | head -1)
sed -i \
  -e "s|key=\"FhirEndpoint\" value=\"[^\"]*\"|key=\"FhirEndpoint\" value=\"$FHIR_SHARDED_URL\"|" \
  -e "s|key=\"NDJsonStorageUri\" value=\"[^\"]*\"|key=\"NDJsonStorageUri\" value=\"$SPIKE_STORAGE_URI\"|" \
  -e "s|key=\"NDJsonStorageUAMI\" value=\"[^\"]*\"|key=\"NDJsonStorageUAMI\" value=\"$SPIKE_IDENTITY_CLIENT_ID\"|" \
  -e "s|key=\"NDJsonStorageContainerName\" value=\"[^\"]*\"|key=\"NDJsonStorageContainerName\" value=\"import\"|" \
  -e "s|key=\"CallType\" value=\"[^\"]*\"|key=\"CallType\" value=\"HttpCreate\"|" \
  -e "s|key=\"Threads\" value=\"[^\"]*\"|key=\"Threads\" value=\"512\"|" \
  -e "s|key=\"WritesEnabled\" value=\"[^\"]*\"|key=\"WritesEnabled\" value=\"true\"|" \
  "$cfg"
dotnet run -c Release --no-build
```

Repeat the run with `FhirEndpoint` set to `$FHIR_BASELINE_URL` to get the baseline numbers.

### 5. Load the data (~500 GB per shard, ~5 TB per stack)

1. Upload the ndjson files to the `import` container. The storage account is the `importStorageUri`
   deployment output, and the same value is in `$SPIKE_STORAGE_URI` on the load client. Upload from the
   load client: the account denies public network access except from the operator IP, and the VM's
   VNet path is much faster.

   ```bash
   azcopy login --identity --identity-client-id $SPIKE_IDENTITY_CLIENT_ID
   azcopy copy '<source>/*.ndjson' "$SPIKE_STORAGE_URI/import/" --recursive
   ```

2. Load each stack with `$import`. Both apps are configured with
   `FhirServer__Operations__Import__Enabled=true` and the storage account as the integration store.
   - For the initial bulk load, redeploy with `importInitialMode=true` in the parameter file.
   - Return it to `false` before running the read and write tests.
   - Alternatively, load through HTTP with PerfTester (`HttpCreate` or `BundleCreate`).

## Monitoring

- **Log Analytics** (`log-<prefix>-<suffix>`): open `queries/sql-shard-comparison.kql`, select one
  query block, and set `runStart`/`runEnd` to the test window. The queries cover:
  1. a time series per database;
  2. a run summary: baseline vs. each shard vs. the shard fleet;
  3. shard skew: max vs. average shard CPU;
  4. log write rate by role;
  5. top waits.
- **Application Insights** (`appi-<prefix>-<suffix>`): request rate and latency per app
  (`cloud_RoleInstance` prefix), dependency calls to SQL, and failures. SDK adaptive sampling is off by default
  (`appInsightsAdaptiveSampling=false`, which sets `ApplicationInsights__EnableAdaptiveSampling`), so
  every failed request and exception is kept with `itemCount` = 1. Set it to `true` if ingestion
  volume during a long load run is too high.
- **Azure portal:** the SQL database **Metrics** blade (CPU, Data IO, Log IO, Workers), and Query
  Performance Insight for each database.

## Tear down

```powershell
./scripts/Remove-ShardingSpike.ps1                                                 # 10-shard environment
./scripts/Remove-ShardingSpike.ps1 -ResourceGroupName rg-patient-sharding-spike-dev # dev environment
./scripts/Remove-ShardingSpike.ps1 -Wait                                           # block until deleted
```

The script deletes only the named resource group. Before deleting, it makes these checks:

- It refuses `msh-fhir-ci`.
- It requires the tag `purpose=patient-sharding-spike` on the resource group.
- It lists the contents, then asks you to type the resource group name, unless you pass `-Force`.

## Estimated cost

These figures are pay-as-you-go list prices for westus2, in USD, and are approximate. They are
calculated from the Azure Retail Prices API: Hyperscale Gen5 compute at $0.18266 per vCore-hour,
Hyperscale data storage at about $0.10 per GB-month, and Container Apps at $0.0864 per vCPU-hour plus
$0.0108 per GiB-hour.

### Default 10-shard environment

| Component | Size | USD / day |
|-----------|------|----------:|
| Shard compute | 10 × HS_Gen5_8 (80 vCores) | ~351 |
| Baseline compute | 1 × HS_Gen5_80 | ~351 |
| Catalog compute | 1 × HS_Gen5_2 | ~9 |
| Shard data storage | ~5 TB | ~16 |
| Baseline data storage | ~5 TB | ~16 |
| Container Apps | 2 apps × 8 replicas × (4 vCPU, 8 GiB) | ~166 |
| Load client VM | D16s_v5 plus a 256 GB Premium SSD | ~19 |
| Log Analytics and Application Insights | ~5–20 GB/day ingested; more under load with sampling off | ~11–46+ |
| ACR (Standard), storage, public IP, NSP | — | ~2 |
| **Total** | | **~940–975** |

These costs are not included:

- Hyperscale backup storage beyond the free allowance ($0.08 per GB-month, which grows during a
  bulk load);
- ACR build minutes;
- network egress.

**Options to cut cost:**

- Deploy only the infrastructure (`-InfrastructureOnly`) until the image is ready.
- Set `deployBaseline=false` while you iterate on the sharded stack. This saves about $370/day.
- Lower `appReplicas`.
- Tear down between test sessions. Re-importing the data costs time, but no more money.

### Dev environment (`dev.bicepparam`)

| Component | Size | USD / day |
|-----------|------|----------:|
| SQL compute | 2 shards × 2, catalog 2, baseline 4 (10 vCores) | ~44 |
| Container Apps | 2 apps × 2 replicas × (2 vCPU, 4 GiB) | ~21 |
| Load client VM | D4s_v5 | ~5 |
| Log Analytics, ACR, storage | — | ~5 |
| **Total** | | **~75** |

## Quota

These quota checks were run read-only against `fhir-server-sandbox` in westus2. Rerun
`Test-Prerequisites.ps1` before deploying, because the usage may have changed.

| Resource | Needed (default) | Available when checked | Result |
|----------|-----------------:|----------------------:|--------|
| SQL vCores (regional) | 162 | 453 of 500 free | Pass |
| SQL logical servers | 2 (1 shard server + baseline) | 246 of 250 free | Pass |
| Hyperscale SLOs HS_Gen5_2, 8, 80 | — | Available | Pass |
| VM cores, total regional and DSv5 family | 16 | 100 free in each | Pass |
| Container Apps environments | 1 | 48 of 50 free | Pass |
| Container Apps consumption cores per environment | 64 vCPU steady state | Usually 100 (not queryable) | **Warn** |

- **Container Apps cores:** a revision rollout can briefly run old and new replicas side by side. If
  you raise `appReplicas` or `appCpu`, or a rollout stalls, request more Container Apps cores, or
  switch to a dedicated workload profile.
- **VM zones:** D16s_v5 is restricted in some westus2 availability zones for this subscription, so the
  template deploys the VM without a zone.

## Assumptions and known gaps

- **Catalog as the default connection:** the sharded app sets `SqlServer:ConnectionString` to the
  catalog database, so the schema initializer, the background job queue, and the other non-sharded
  SQL features run against the catalog. If the core implementation expects something else, adjust
  the env var list in `modules/environment.bicep`.
- **Schema initialization:** both apps run with `SqlServer__AllowDatabaseCreation=false` and
  `SqlServer__Initialize=true`, so they apply the schema to the existing, pre-created databases. The
  sharded app is expected to initialize each shard.
- **Dockerfile:** `build/docker/Dockerfile` copies an explicit list of `.csproj` files for the restore
  layer. Any new project referenced by the web project must be added to that list, or the image
  build fails.
- **Image source:** the image build defaults to the pushed GitHub branch. Unpushed changes are not in
  the image unless you use `-ImageSource Local` from a normal clone.
- **Not production-shaped:**
  - no zone redundancy or high-availability replicas;
  - locally redundant backups;
  - FHIR authentication disabled.

  These choices are deliberate, for a short-lived performance spike.
