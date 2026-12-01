// Resource-group-scoped body of the patient-centric sharding spike environment.
// See ../main.bicep for parameter descriptions.

param location string
param namePrefix string
param tags object

param shardCount int
param shardServerCount int
param deployCommunicationLinks bool
param shardVCores int
param catalogVCores int
param deployBaseline bool
param baselineVCores int
param hyperscaleHardware string
param bucketCount int

param deployApps bool
param fhirVersion string
param imageTag string
param appReplicas int
param appCpu string
param appMemory string
param taskHostingMaxRunningTaskCount int
param importInitialMode bool
param appInsightsAdaptiveSampling bool

param deployLoadClient bool
param loadClientVmSize string
param loadClientAdminUsername string
param sshPublicKey string
param loadClientPublicIp bool
param repoUrl string
param repoBranch string

param allowedSourceIp string
param sshAllowedSourcePrefixes array
param operatorPrincipalId string
param operatorPrincipalType string

// ──────────────────────────────────────────────
// Names
// ──────────────────────────────────────────────

var prefix = toLower(namePrefix)
var suffix = take(uniqueString(resourceGroup().id), 6)
var alnumPrefix = replace(prefix, '-', '')

var fhirIdentityName = 'id-${prefix}-fhir'
var sqlServerIdentityName = 'id-${prefix}-sqlserver'
var shardServerNames = [for i in range(0, shardServerCount): 'sql-${prefix}-shard${i}-${suffix}']
var baselineServerName = 'sql-${prefix}-base-${suffix}'
var catalogDatabaseName = 'fhir-catalog'
var shardDatabaseNames = [for i in range(0, shardCount): 'fhir-shard-${padLeft(string(i), 2, '0')}']
var baselineDatabaseName = 'fhir-baseline'
var acrName = 'acr${alnumPrefix}${suffix}'
var storageAccountName = take('st${alnumPrefix}${suffix}', 24)
var nspName = 'nsp-${prefix}-${suffix}'
var vnetName = 'vnet-${prefix}'
var logAnalyticsName = 'log-${prefix}-${suffix}'
var appInsightsName = 'appi-${prefix}-${suffix}'
var containerAppsEnvironmentName = 'cae-${prefix}'
var shardedAppName = 'fhir-sharded'
var baselineAppName = 'fhir-baseline'
var loadClientName = 'vm-${prefix}-load'
var imageRepository = '${toLower(fhirVersion)}_fhir-server'

var hyperscaleSkuName = 'HS_${hyperscaleHardware}'
var totalSqlVCores = (shardCount * shardVCores) + catalogVCores + (deployBaseline ? baselineVCores : 0)

// Every unordered pair of shard servers needs one communication link for elastic transactions.
var serverPairs = flatten(map(range(0, shardServerCount), i => map(range(i + 1, shardServerCount - i - 1), j => {
  a: i
  b: j
})))

// ──────────────────────────────────────────────
// Identities
// ──────────────────────────────────────────────

// Shared identity of the FHIR apps and the load client. It is the Entra admin of every SQL server,
// so the FHIR server can initialize schemas without any T-SQL grant step, and the load client can
// inspect databases with sqlcmd.
resource fhirIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: fhirIdentityName
  location: location
  tags: tags
}

// Primary identity of the logical SQL servers.
resource sqlServerIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: sqlServerIdentityName
  location: location
  tags: tags
}

// ──────────────────────────────────────────────
// Network and monitoring
// ──────────────────────────────────────────────

module network 'network.bicep' = {
  name: 'network'
  params: {
    location: location
    tags: tags
    vnetName: vnetName
    allowedSourceIp: allowedSourceIp
    sshAllowedSourcePrefixes: sshAllowedSourcePrefixes
  }
}

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logAnalyticsName
  location: location
  tags: tags
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
    features: {
      enableLogAccessUsingOnlyResourcePermissions: true
    }
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: appInsightsName
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logAnalytics.id
  }
}

var roleReader = 'acdd72a7-3385-48ef-bd42-f606fba81ae7'

// The load client (same identity) reads App Insights telemetry for the harness. The workspace uses
// resource-context access, so Reader on the component is enough to query its tables.
resource appInsightsReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(appInsights.id, fhirIdentity.id, roleReader)
  scope: appInsights
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleReader)
    principalId: fhirIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ──────────────────────────────────────────────
// SQL
// ──────────────────────────────────────────────

var allServerNames = concat(shardServerNames, deployBaseline ? [baselineServerName] : [])

module sqlServers 'sql-server.bicep' = [for (name, i) in allServerNames: {
  name: 'sql-server-${i}'
  params: {
    name: name
    location: location
    tags: tags
    adminIdentityName: fhirIdentity.name
    adminIdentityClientId: fhirIdentity.properties.clientId
    serverIdentityId: sqlServerIdentity.id
    subnetIds: [
      network.outputs.containerAppsSubnetId
      network.outputs.loadClientSubnetId
    ]
    allowedSourceIp: allowedSourceIp
  }
}]

module catalogDatabase 'sql-database.bicep' = {
  name: 'sql-db-catalog'
  dependsOn: [sqlServers]
  params: {
    location: location
    tags: tags
    serverName: shardServerNames[0]
    databaseName: catalogDatabaseName
    skuName: hyperscaleSkuName
    family: hyperscaleHardware
    vCores: catalogVCores
    logAnalyticsWorkspaceId: logAnalytics.id
    monitoringReaderPrincipalId: fhirIdentity.properties.principalId
  }
}

module shardDatabases 'sql-database.bicep' = [for (name, i) in shardDatabaseNames: {
  name: 'sql-db-${name}'
  dependsOn: [sqlServers]
  params: {
    location: location
    tags: tags
    serverName: shardServerNames[i % shardServerCount]
    databaseName: name
    skuName: hyperscaleSkuName
    family: hyperscaleHardware
    vCores: shardVCores
    logAnalyticsWorkspaceId: logAnalytics.id
    monitoringReaderPrincipalId: fhirIdentity.properties.principalId
  }
}]

module baselineDatabase 'sql-database.bicep' = if (deployBaseline) {
  name: 'sql-db-baseline'
  dependsOn: [sqlServers]
  params: {
    location: location
    tags: tags
    serverName: baselineServerName
    databaseName: baselineDatabaseName
    skuName: hyperscaleSkuName
    family: hyperscaleHardware
    vCores: baselineVCores
    logAnalyticsWorkspaceId: logAnalytics.id
    monitoringReaderPrincipalId: fhirIdentity.properties.principalId
  }
}

// Elastic transactions across logical servers need a communication link per server pair
// (ARM equivalent of New-AzSqlServerCommunicationLink).
module communicationLinks 'sql-communication-link.bicep' = [for pair in (deployCommunicationLinks ? serverPairs : []): {
  name: 'sql-link-${pair.a}-${pair.b}'
  dependsOn: [sqlServers]
  params: {
    serverName: shardServerNames[pair.a]
    partnerServerName: shardServerNames[pair.b]
  }
}]

// ──────────────────────────────────────────────
// Registry and import storage
// ──────────────────────────────────────────────

var roleAcrPull = '7f951dda-4ed3-4680-a7ca-43fe172d538d'

resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: acrName
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    adminUserEnabled: false
  }
}

resource acrPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(acr.id, fhirIdentity.id, roleAcrPull)
  scope: acr
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleAcrPull)
    principalId: fhirIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

module storage 'storage.bicep' = {
  name: 'import-storage'
  params: {
    location: location
    tags: tags
    storageAccountName: storageAccountName
    nspName: nspName
    subnetIds: [
      network.outputs.containerAppsSubnetId
      network.outputs.loadClientSubnetId
    ]
    allowedSourceIp: allowedSourceIp
    contributorPrincipals: concat(
      [
        {
          principalId: fhirIdentity.properties.principalId
          principalType: 'ServicePrincipal'
        }
      ],
      empty(operatorPrincipalId)
        ? []
        : [
            {
              principalId: operatorPrincipalId
              principalType: operatorPrincipalType
            }
          ]
    )
  }
}

// ──────────────────────────────────────────────
// Container Apps
// ──────────────────────────────────────────────

module containerAppsEnvironment 'container-apps-environment.bicep' = {
  name: 'container-apps-environment'
  params: {
    location: location
    tags: tags
    name: containerAppsEnvironmentName
    subnetId: network.outputs.containerAppsSubnetId
    vnetId: network.outputs.vnetId
    logAnalyticsWorkspaceName: logAnalytics.name
  }
}

func sqlConnectionString(serverName string, databaseName string, identityClientId string) string =>
  'Server=tcp:${serverName}${environment().suffixes.sqlServerHostname},1433;Initial Catalog=${databaseName};Authentication=Active Directory Managed Identity;User Id=${identityClientId};Encrypt=True;TrustServerCertificate=False;MultipleActiveResultSets=False;Connection Timeout=30;'

var catalogConnectionString = sqlConnectionString(shardServerNames[0], catalogDatabaseName, fhirIdentity.properties.clientId)

var shardEnvVars = flatten(map(range(0, shardCount), i => [
  {
    name: 'SqlServer__Sharding__Shards__${i}__Id'
    value: string(i)
  }
  {
    name: 'SqlServer__Sharding__Shards__${i}__ConnectionString'
    value: sqlConnectionString(shardServerNames[i % shardServerCount], shardDatabaseNames[i], fhirIdentity.properties.clientId)
  }
]))

// The sharded app also gets SqlServer:ConnectionString = catalog, so code paths that still read the
// single-database setting (schema bootstrap, health checks) reach the catalog rather than failing.
var shardedDatastoreEnvVars = concat(
  [
    { name: 'SqlServer__ConnectionString', value: catalogConnectionString }
    { name: 'SqlServer__Sharding__Enabled', value: 'true' }
    { name: 'SqlServer__Sharding__BucketCount', value: string(bucketCount) }
    { name: 'SqlServer__Sharding__CatalogConnectionString', value: catalogConnectionString }
  ],
  shardEnvVars
)

var baselineDatastoreEnvVars = [
  {
    name: 'SqlServer__ConnectionString'
    value: sqlConnectionString(baselineServerName, baselineDatabaseName, fhirIdentity.properties.clientId)
  }
  { name: 'SqlServer__Sharding__Enabled', value: 'false' }
]

var appNames = concat([shardedAppName], deployBaseline ? [baselineAppName] : [])

module apps 'fhir-app.bicep' = [for (appName, i) in appNames: if (deployApps) {
  name: 'app-${appName}'
  dependsOn: [acrPull, catalogDatabase, shardDatabases, baselineDatabase, communicationLinks]
  params: {
    name: appName
    datastoreEnvVars: i == 0 ? shardedDatastoreEnvVars : baselineDatastoreEnvVars
    location: location
    tags: tags
    environmentId: containerAppsEnvironment.outputs.id
    image: '${acr.properties.loginServer}/${imageRepository}:${imageTag}'
    registryServer: acr.properties.loginServer
    identityId: fhirIdentity.id
    replicas: appReplicas
    cpu: appCpu
    memory: appMemory
    appInsightsConnectionString: appInsights.properties.ConnectionString
    appInsightsAdaptiveSampling: appInsightsAdaptiveSampling
    storageAccountName: storageAccountName
    storageBlobUri: storage.outputs.blobUri
    taskHostingMaxRunningTaskCount: taskHostingMaxRunningTaskCount
    importInitialMode: importInitialMode
    monitoringReaderPrincipalId: fhirIdentity.properties.principalId
  }
}]

// ──────────────────────────────────────────────
// Load client
// ──────────────────────────────────────────────

var shardedFhirUrl = 'https://${shardedAppName}.${containerAppsEnvironment.outputs.defaultDomain}'
var baselineFhirUrl = deployBaseline ? 'https://${baselineAppName}.${containerAppsEnvironment.outputs.defaultDomain}' : ''

module loadClient 'load-client.bicep' = if (deployLoadClient) {
  name: 'load-client'
  params: {
    location: location
    tags: tags
    name: loadClientName
    vmSize: loadClientVmSize
    adminUsername: loadClientAdminUsername
    sshPublicKey: sshPublicKey
    subnetId: network.outputs.loadClientSubnetId
    publicIp: loadClientPublicIp
    identityId: fhirIdentity.id
    identityClientId: fhirIdentity.properties.clientId
    repoUrl: repoUrl
    repoBranch: repoBranch
    shardedFhirUrl: shardedFhirUrl
    baselineFhirUrl: baselineFhirUrl
    storageBlobUri: storage.outputs.blobUri
    catalogServerFqdn: '${shardServerNames[0]}${environment().suffixes.sqlServerHostname}'
    baselineServerFqdn: deployBaseline ? '${baselineServerName}${environment().suffixes.sqlServerHostname}' : ''
  }
}

// ──────────────────────────────────────────────
// Outputs
// ──────────────────────────────────────────────

output acrName string = acr.name
output acrLoginServer string = acr.properties.loginServer
output imageRepository string = imageRepository
output fhirIdentityClientId string = fhirIdentity.properties.clientId
output shardServerNames array = shardServerNames
output baselineServerName string = deployBaseline ? baselineServerName : ''
output shardedFhirUrl string = shardedFhirUrl
output baselineFhirUrl string = baselineFhirUrl
output importStorageAccountName string = storageAccountName
output importStorageUri string = storage.outputs.blobUri
output loadClientPublicIp string = loadClient.?outputs.publicIp ?? ''
output loadClientPrivateIp string = loadClient.?outputs.privateIp ?? ''
output logAnalyticsWorkspaceName string = logAnalytics.name
output totalSqlVCores int = totalSqlVCores
