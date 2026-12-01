// One spike database on an existing logical server: Hyperscale or General Purpose, Gen5 hardware,
// no HA replicas, no zone redundancy, locally redundant backups. The spike is short-lived.

param serverName string
param databaseName string
param location string
param tags object

@allowed([
  'Hyperscale'
  'GeneralPurpose'
])
param edition string

param vCores int

resource server 'Microsoft.Sql/servers@2023-08-01' existing = {
  name: serverName
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: server
  name: databaseName
  location: location
  tags: tags
  sku: {
    name: edition == 'Hyperscale' ? 'HS_Gen5' : 'GP_Gen5'
    tier: edition
    family: 'Gen5'
    capacity: vCores
  }
  properties: edition == 'Hyperscale'
    ? {
        collation: 'SQL_Latin1_General_CP1_CI_AS'
        highAvailabilityReplicaCount: 0
        zoneRedundant: false
        readScale: 'Disabled'
        requestedBackupStorageRedundancy: 'Local'
      }
    : {
        collation: 'SQL_Latin1_General_CP1_CI_AS'
        zoneRedundant: false
        requestedBackupStorageRedundancy: 'Local'
        maxSizeBytes: 34359738368
      }
}

output name string = database.name
