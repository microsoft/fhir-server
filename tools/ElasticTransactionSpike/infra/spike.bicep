// Elastic database transaction spike (ADR 2611, next step 2). Resource-group scope.
//
// Two modes:
//   Add-on (existingServerNames set): adds spike-only databases to the logical servers of the
//     patient-sharding dev environment (tools/PatientShardingSpike/infra, dev.bicepparam). That
//     environment already provides the Entra admin identity, the VNet rules for the load-client VM,
//     and the communication link between its shard servers. The shard databases stay untouched.
//   Standalone (existingServerNames empty): creates a user-assigned identity, one or two Entra-only
//     servers, the communication link, and a container registry for the Azure Container Instances
//     runner.
//
// Databases (both modes):
//   primary server:   spike-hs-a, spike-hs-b (Hyperscale)  -> same-server pair
//                     spike-gp-a, spike-gp-b (General Purpose, optional) -> comparison pair
//   secondary server: spike-hs-c (Hyperscale)               -> cross-server pair with spike-hs-a

@description('Region. Defaults to the resource group region.')
param location string = resourceGroup().location

@description('Add-on mode: names of existing logical servers in this resource group, primary first. Empty = standalone mode.')
param existingServerNames array = []

@description('Standalone mode: name prefix for new resources.')
@minLength(3)
@maxLength(12)
param namePrefix string = 'etxspike'

@description('Standalone mode: create a second server and a communication link for the cross-server scenario.')
param createSecondServer bool = true

@description('Create the communication link between the primary and secondary servers. Add-on mode: leave false, because the dev environment already links its shard servers.')
param createCommunicationLink bool = empty(existingServerNames)

@description('Deploy the General Purpose comparison pair on the primary server.')
param deployGeneralPurpose bool = true

@minValue(2)
param hyperscaleVCores int = 2

@minValue(2)
param generalPurposeVCores int = 2

@description('Standalone mode: operator public IPv4 address admitted by the SQL firewall. Empty = none.')
param allowedSourceIp string = ''

param tags object = {}

var standalone = empty(existingServerNames)
var prefix = toLower(namePrefix)
var suffix = take(uniqueString(resourceGroup().id), 6)
var allTags = union(tags, {
  purpose: 'elastic-transaction-spike'
})
var identityName = 'id-${prefix}'
var newServerNames = createSecondServer
  ? ['sql-${prefix}-a-${suffix}', 'sql-${prefix}-b-${suffix}']
  : ['sql-${prefix}-a-${suffix}']
var serverNames = standalone ? newServerNames : existingServerNames
var primaryServerName = serverNames[0]
var secondaryServerName = length(serverNames) > 1 ? serverNames[1] : ''
var roleAcrPull = '7f951dff-4ed1-466c-89e0-e6b0f2b0c6a4'

var hyperscaleDatabases = concat(
  [
    { server: primaryServerName, name: 'spike-hs-a' }
    { server: primaryServerName, name: 'spike-hs-b' }
  ],
  empty(secondaryServerName) ? [] : [{ server: secondaryServerName, name: 'spike-hs-c' }]
)
var generalPurposeDatabases = deployGeneralPurpose
  ? [
      { server: primaryServerName, name: 'spike-gp-a' }
      { server: primaryServerName, name: 'spike-gp-b' }
    ]
  : []

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = if (standalone) {
  name: identityName
  location: location
  tags: allTags
}

module servers 'modules/sql-server.bicep' = [for name in (standalone ? newServerNames : []): {
  name: 'spike-${name}'
  params: {
    name: name
    location: location
    tags: allTags
    adminIdentityName: identityName
    adminIdentityClientId: identity!.properties.clientId
    allowedSourceIp: allowedSourceIp
  }
}]

module communicationLink 'modules/sql-communication-link.bicep' = if (createCommunicationLink && !empty(secondaryServerName)) {
  name: 'spike-communication-link'
  dependsOn: [servers]
  params: {
    serverName: primaryServerName
    partnerServerName: secondaryServerName
  }
}

module hyperscale 'modules/spike-database.bicep' = [for db in hyperscaleDatabases: {
  name: 'spike-db-${db.name}'
  dependsOn: [servers]
  params: {
    serverName: db.server
    databaseName: db.name
    location: location
    tags: allTags
    edition: 'Hyperscale'
    vCores: hyperscaleVCores
  }
}]

module generalPurpose 'modules/spike-database.bicep' = [for db in generalPurposeDatabases: {
  name: 'spike-db-${db.name}'
  dependsOn: [servers]
  params: {
    serverName: db.server
    databaseName: db.name
    location: location
    tags: allTags
    edition: 'GeneralPurpose'
    vCores: generalPurposeVCores
  }
}]

// Standalone runner image registry. Basic SKU, no admin user; Azure Container Instances pull with the
// user-assigned identity.
resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' = if (standalone) {
  name: 'acr${replace(prefix, '-', '')}${suffix}'
  location: location
  tags: allTags
  sku: {
    name: 'Basic'
  }
  properties: {
    adminUserEnabled: false
  }
}

resource acrPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (standalone) {
  name: guid(resourceGroup().id, identityName, roleAcrPull)
  scope: acr
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleAcrPull)
    principalId: identity!.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

var sqlSuffix = environment().suffixes.sqlServerHostname

output mode string = standalone ? 'standalone' : 'add-on'
output primaryServerFqdn string = '${primaryServerName}${sqlSuffix}'
output secondaryServerFqdn string = empty(secondaryServerName) ? '' : '${secondaryServerName}${sqlSuffix}'
output hyperscaleDatabases array = [for db in hyperscaleDatabases: '${db.server}${sqlSuffix}/${db.name}']
output generalPurposeDatabases array = [for db in generalPurposeDatabases: '${db.server}${sqlSuffix}/${db.name}']
output identityId string = standalone ? identity.id : ''
output identityClientId string = standalone ? identity!.properties.clientId : ''
output acrName string = standalone ? acr.name : ''
output acrLoginServer string = standalone ? acr!.properties.loginServer : ''
