// Storage account for $import ndjson data (and $export output).
// Shared-key access is disabled; readers use Entra RBAC. The account is associated with a network
// security perimeter in Learning mode and tagged nsp-managed=true, which subscription policy may
// require; the account's own network rules still apply in Learning mode.

param location string
param tags object
param storageAccountName string
param nspName string

@description('Subnets admitted through virtual network rules.')
param subnetIds array

@description('Operator public IPv4 address admitted through the firewall. Empty = none.')
param allowedSourceIp string

@description('Principals granted Storage Blob Data Contributor: [{ principalId, principalType }].')
param contributorPrincipals array

var roleStorageBlobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'

resource storageAccount 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageAccountName
  location: location
  tags: union(tags, {
    'nsp-managed': 'true'
  })
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    accessTier: 'Hot'
    supportsHttpsTrafficOnly: true
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      defaultAction: 'Deny'
      bypass: 'AzureServices'
      virtualNetworkRules: [for subnetId in subnetIds: {
        id: subnetId
        action: 'Allow'
      }]
      ipRules: empty(allowedSourceIp)
        ? []
        : [
            {
              value: allowedSourceIp
              action: 'Allow'
            }
          ]
    }
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storageAccount
  name: 'default'
}

resource importContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'import'
}

resource contributors 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for p in contributorPrincipals: {
  name: guid(storageAccount.id, p.principalId, roleStorageBlobDataContributor)
  scope: storageAccount
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleStorageBlobDataContributor)
    principalId: p.principalId
    principalType: p.principalType
  }
}]

resource nsp 'Microsoft.Network/networkSecurityPerimeters@2024-07-01' = {
  name: nspName
  location: location
  tags: tags
  properties: {}
}

resource nspProfile 'Microsoft.Network/networkSecurityPerimeters/profiles@2024-07-01' = {
  parent: nsp
  name: 'default'
  properties: {}
}

resource nspAssociation 'Microsoft.Network/networkSecurityPerimeters/resourceAssociations@2024-07-01' = {
  parent: nsp
  name: 'storage'
  properties: {
    privateLinkResource: {
      id: storageAccount.id
    }
    profile: {
      id: nspProfile.id
    }
    accessMode: 'Learning'
  }
}

output name string = storageAccount.name
output blobUri string = storageAccount.properties.primaryEndpoints.blob
