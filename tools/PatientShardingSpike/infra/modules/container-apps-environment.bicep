// Internal (VNet-only) Container Apps environment on the Consumption workload profile, plus the
// private DNS zone that lets the load client resolve the apps.

param location string
param tags object
param name string
param subnetId string
param vnetId string
param logAnalyticsWorkspaceName string

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
    vnetConfiguration: {
      infrastructureSubnetId: subnetId
      internal: true
    }
    zoneRedundant: false
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
  }
}

// The zone name is only known after the environment exists, so it is created in a nested module.
module dns 'private-dns-zone.bicep' = {
  name: '${name}-dns'
  params: {
    tags: tags
    zoneName: environment.properties.defaultDomain
    ipAddress: environment.properties.staticIp
    vnetId: vnetId
  }
}

output id string = environment.id
output defaultDomain string = environment.properties.defaultDomain
output staticIp string = environment.properties.staticIp
