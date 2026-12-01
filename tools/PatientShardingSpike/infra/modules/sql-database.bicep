// Hyperscale database with metrics and logs sent to Log Analytics.

param location string
param tags object
param serverName string
param databaseName string

@description('SKU name, e.g. HS_Gen5 or HS_PRMS.')
param skuName string

@description('Hardware family, e.g. Gen5 or PRMS.')
param family string

param vCores int
param logAnalyticsWorkspaceId string

@description('Principal (the load-client identity) granted Monitoring Reader on the database, for Azure Monitor metrics.')
param monitoringReaderPrincipalId string

var roleMonitoringReader = '43d0d8ad-25c7-4714-9337-8ba259a9fe05'

resource server 'Microsoft.Sql/servers@2023-08-01' existing = {
  name: serverName
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: server
  name: databaseName
  location: location
  tags: tags
  sku: {
    name: skuName
    tier: 'Hyperscale'
    family: family
    capacity: vCores
  }
  properties: {
    collation: 'SQL_Latin1_General_CP1_CI_AS'
    // Short-lived perf environment: no HA replicas, no zone redundancy, locally redundant backups.
    highAvailabilityReplicaCount: 0
    zoneRedundant: false
    readScale: 'Disabled'
    requestedBackupStorageRedundancy: 'Local'
  }
}

// Per-database CPU, data IO, log write rate, workers, waits, and Query Store statistics, so each shard
// can be compared with the baseline (see ../queries/sql-shard-comparison.kql).
resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-log-analytics'
  scope: database
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    metrics: [
      {
        category: 'Basic'
        enabled: true
      }
      {
        category: 'InstanceAndAppAdvanced'
        enabled: true
      }
      {
        category: 'WorkloadManagement'
        enabled: true
      }
    ]
    logs: [
      {
        category: 'SQLInsights'
        enabled: true
      }
      {
        category: 'QueryStoreRuntimeStatistics'
        enabled: true
      }
      {
        category: 'QueryStoreWaitStatistics'
        enabled: true
      }
      {
        category: 'DatabaseWaitStatistics'
        enabled: true
      }
      {
        category: 'Errors'
        enabled: true
      }
      {
        category: 'Timeouts'
        enabled: true
      }
      {
        category: 'Blocks'
        enabled: true
      }
      {
        category: 'Deadlocks'
        enabled: true
      }
    ]
  }
}

resource monitoringReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(database.id, monitoringReaderPrincipalId, roleMonitoringReader)
  scope: database
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleMonitoringReader)
    principalId: monitoringReaderPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output id string = database.id
output name string = database.name
