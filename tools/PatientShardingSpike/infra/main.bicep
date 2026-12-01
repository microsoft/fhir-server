// Patient-centric sharding spike (ADR 2611) — performance environment.
//
// Deploys, into one new resource group:
//   * N Hyperscale shard databases + a catalog database (Entra-only, managed identity auth)
//   * a baseline single Hyperscale database sized to hold the same data
//   * ACR, an internal Container Apps environment with a "sharded" and a "baseline" FHIR app
//   * a storage account for $import ndjson data
//   * a Linux load-client VM in the same VNet
//   * Log Analytics / Application Insights with SQL metrics and logs
//
// A 2-4 shard dev environment is a parameter change: see dev.bicepparam.

targetScope = 'subscription'

// ──────────────────────────────────────────────
// General
// ──────────────────────────────────────────────

@description('Azure region for every resource.')
param location string = 'westus2'

@description('Name of the resource group to create. The teardown script deletes this resource group.')
param resourceGroupName string = 'rg-patient-sharding-spike'

@description('Short lowercase prefix used in resource names.')
@minLength(3)
@maxLength(10)
param namePrefix string = 'shardspike'

@description('Tags applied to the resource group and every resource.')
param tags object = {}

// ──────────────────────────────────────────────
// SQL
// ──────────────────────────────────────────────

@description('Number of shard databases.')
@minValue(1)
@maxValue(64)
param shardCount int = 10

@description('Number of logical SQL servers the shards are spread across (round-robin). More than one server creates a communication link for every server pair, which elastic transactions require.')
@minValue(1)
@maxValue(8)
param shardServerCount int = 1

@description('Create the server communication links. Set false on redeploys (for example app rollouts) once the links exist; incremental deployments leave existing links in place.')
param deployCommunicationLinks bool = true

@description('vCores per shard database.')
param shardVCores int = 8

@description('vCores of the catalog database (bucket-to-shard map). Hosted on shard server 0.')
param catalogVCores int = 2

@description('Deploy the baseline single Hyperscale database and its app.')
param deployBaseline bool = true

@description('vCores of the baseline single database. Standard-series (Gen5) Hyperscale tops out at 80.')
param baselineVCores int = 80

@description('Hyperscale hardware: Gen5 (standard-series) or PRMS (premium-series).')
@allowed([
  'Gen5'
  'PRMS'
])
param hyperscaleHardware string = 'Gen5'

@description('Virtual buckets mapped to shards (SqlServer:Sharding:BucketCount).')
param bucketCount int = 16384

// ──────────────────────────────────────────────
// App tier
// ──────────────────────────────────────────────

@description('Deploy the Container Apps. Set to false for the first pass, before the image exists in ACR.')
param deployApps bool = true

@description('FHIR version of the image.')
@allowed([
  'Stu3'
  'R4'
  'R4B'
  'R5'
])
param fhirVersion string = 'R4'

@description('Image tag in the deployment ACR.')
param imageTag string = 'latest'

@description('Fixed replica count of each FHIR app (min = max, so autoscale does not add noise).')
@minValue(1)
@maxValue(100)
param appReplicas int = 8

@description('vCPU per replica (Consumption profile allows up to 4).')
param appCpu string = '4.0'

@description('Memory per replica (Consumption profile: 2 GiB per vCPU).')
param appMemory string = '8Gi'

@description('TaskHosting:MaxRunningTaskCount per replica (background jobs such as $import).')
param taskHostingMaxRunningTaskCount int = 2

@description('FhirServer:Operations:Import:InitialImportMode. When true the server rejects non-import writes.')
param importInitialMode bool = false

@description('Application Insights SDK adaptive sampling. Off by default so every request, dependency and exception is kept for diagnosis (higher ingestion volume under load).')
param appInsightsAdaptiveSampling bool = false

// ──────────────────────────────────────────────
// Load client
// ──────────────────────────────────────────────

@description('Deploy the load-client VM.')
param deployLoadClient bool = true

@description('Load-client VM size. D16s_v5 drives ~512 concurrent HTTP clients.')
param loadClientVmSize string = 'Standard_D16s_v5'

@description('Load-client admin user name.')
param loadClientAdminUsername string = 'azureuser'

@description('SSH public key for the load-client admin user. Required when deployLoadClient is true.')
param sshPublicKey string = ''

@description('Give the load client a public IP for SSH. SSH is only allowed from allowedSourceIp.')
param loadClientPublicIp bool = true

@description('Git repository the load client clones to build tools/PerfTester.')
param repoUrl string = 'https://github.com/microsoft/fhir-server.git'

@description('Branch the load client clones.')
param repoBranch string = 'feature/patient-centric-sharding'

// ──────────────────────────────────────────────
// Operator access
// ──────────────────────────────────────────────

@description('Operator public IPv4 address or CIDR range (use a range, e.g. /29, when outbound NAT rotates the source IP). Allowed through the SQL, storage, and SSH firewalls. Empty = no operator access from outside the VNet.')
param allowedSourceIp string = ''

@description('Additional SSH sources for the load client (IPv4 addresses, CIDRs, or service tags). Use this when SSH leaves your network from different addresses than HTTPS.')
param sshAllowedSourcePrefixes array = []

@description('Object ID of the operator (user or group) granted Storage Blob Data Contributor for uploading ndjson. Empty = skip.')
param operatorPrincipalId string = ''

@description('Principal type of operatorPrincipalId.')
@allowed([
  'User'
  'Group'
  'ServicePrincipal'
])
param operatorPrincipalType string = 'User'

// ──────────────────────────────────────────────
// Resources
// ──────────────────────────────────────────────

var allTags = union(tags, {
  purpose: 'patient-sharding-spike'
  adr: '2611'
})

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: allTags
}

module environment 'modules/environment.bicep' = {
  name: 'patient-sharding-spike'
  scope: rg
  params: {
    location: location
    namePrefix: namePrefix
    tags: allTags
    shardCount: shardCount
    shardServerCount: shardServerCount
    deployCommunicationLinks: deployCommunicationLinks
    shardVCores: shardVCores
    catalogVCores: catalogVCores
    deployBaseline: deployBaseline
    baselineVCores: baselineVCores
    hyperscaleHardware: hyperscaleHardware
    bucketCount: bucketCount
    deployApps: deployApps
    fhirVersion: fhirVersion
    imageTag: imageTag
    appReplicas: appReplicas
    appCpu: appCpu
    appMemory: appMemory
    taskHostingMaxRunningTaskCount: taskHostingMaxRunningTaskCount
    importInitialMode: importInitialMode
    appInsightsAdaptiveSampling: appInsightsAdaptiveSampling
    deployLoadClient: deployLoadClient
    loadClientVmSize: loadClientVmSize
    loadClientAdminUsername: loadClientAdminUsername
    sshPublicKey: sshPublicKey
    loadClientPublicIp: loadClientPublicIp
    repoUrl: repoUrl
    repoBranch: repoBranch
    allowedSourceIp: allowedSourceIp
    sshAllowedSourcePrefixes: sshAllowedSourcePrefixes
    operatorPrincipalId: operatorPrincipalId
    operatorPrincipalType: operatorPrincipalType
  }
}

output resourceGroupName string = rg.name
output acrName string = environment.outputs.acrName
output acrLoginServer string = environment.outputs.acrLoginServer
output imageRepository string = environment.outputs.imageRepository
output fhirIdentityClientId string = environment.outputs.fhirIdentityClientId
output shardServerNames array = environment.outputs.shardServerNames
output baselineServerName string = environment.outputs.baselineServerName
output shardedFhirUrl string = environment.outputs.shardedFhirUrl
output baselineFhirUrl string = environment.outputs.baselineFhirUrl
output importStorageAccountName string = environment.outputs.importStorageAccountName
output importStorageUri string = environment.outputs.importStorageUri
output loadClientPublicIp string = environment.outputs.loadClientPublicIp
output loadClientPrivateIp string = environment.outputs.loadClientPrivateIp
output logAnalyticsWorkspaceName string = environment.outputs.logAnalyticsWorkspaceName
output totalSqlVCores int = environment.outputs.totalSqlVCores
