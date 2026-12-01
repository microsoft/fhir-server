// One FHIR server Container App (used for both the sharded and the baseline app).
// Replica count is fixed (min = max) so autoscaling does not perturb measurements.

param name string
param location string
param tags object
param environmentId string
param image string
param registryServer string

@description('User-assigned identity: ACR pull and SQL (Entra admin) access.')
param identityId string

param replicas int
param cpu string
param memory string
param appInsightsConnectionString string

@description('Application Insights SDK (2.x) adaptive sampling, read from ApplicationInsights:EnableAdaptiveSampling.')
param appInsightsAdaptiveSampling bool

@description('Import/export storage account. The app system-assigned identity gets Storage Blob Data Contributor, because the server uses its system-assigned identity for blob access.')
param storageAccountName string
param storageBlobUri string

param taskHostingMaxRunningTaskCount int
param importInitialMode bool

@description('SqlServer / SqlServer:Sharding settings.')
param datastoreEnvVars array

@description('Principal (the load-client identity) granted Monitoring Reader on the app, for Azure Monitor metrics.')
param monitoringReaderPrincipalId string

var roleStorageBlobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
var roleMonitoringReader = '43d0d8ad-25c7-4714-9337-8ba259a9fe05'

// Trim the trailing slash of the blob endpoint.
var storageAccountUri = take(storageBlobUri, length(storageBlobUri) - 1)

var commonEnvVars = [
  { name: 'ASPNETCORE_FORWARDEDHEADERS_ENABLED', value: 'true' }
  { name: 'DataStore', value: 'SqlServer' }
  { name: 'SqlServer__Initialize', value: 'true' }
  { name: 'SqlServer__SchemaOptions__AutomaticUpdatesEnabled', value: 'true' }
  { name: 'SqlServer__AllowDatabaseCreation', value: 'false' }
  { name: 'SqlServer__DeleteAllDataOnStartup', value: 'false' }

  // The apps are reachable only inside the VNet. Authority is still required when security is disabled.
  { name: 'FhirServer__Security__Enabled', value: 'false' }
  { name: 'FhirServer__Security__Authentication__Authority', value: '${environment().authentication.loginEndpoint}${tenant().tenantId}' }
  { name: 'FhirServer__Security__Authentication__Audience', value: 'https://${name}' }

  { name: 'Telemetry__Provider', value: 'ApplicationInsights' }
  { name: 'Telemetry__ConnectionString', value: appInsightsConnectionString }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsightsConnectionString }
  { name: 'ApplicationInsights__EnableAdaptiveSampling', value: appInsightsAdaptiveSampling ? 'true' : 'false' }

  { name: 'TaskHosting__Enabled', value: 'true' }
  { name: 'TaskHosting__MaxRunningTaskCount', value: string(taskHostingMaxRunningTaskCount) }

  { name: 'FhirServer__Operations__Import__Enabled', value: 'true' }
  { name: 'FhirServer__Operations__Import__InitialImportMode', value: importInitialMode ? 'true' : 'false' }
  { name: 'FhirServer__Operations__IntegrationDataStore__StorageAccountUri', value: storageAccountUri }
  { name: 'FhirServer__Operations__Export__Enabled', value: 'true' }
  { name: 'FhirServer__Operations__Export__StorageAccountUri', value: storageAccountUri }
  { name: 'FhirServer__Operations__Reindex__Enabled', value: 'true' }
  { name: 'FhirServer__Operations__ConvertData__Enabled', value: 'false' }
]

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: name
  location: location
  tags: tags
  identity: {
    type: 'SystemAssigned,UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        // "external" in an internal environment means reachable from the VNet, not the internet.
        external: true
        targetPort: 8080
        allowInsecure: true
        transport: 'auto'
      }
      registries: [
        {
          server: registryServer
          identity: identityId
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'fhir'
          image: image
          resources: {
            cpu: json(cpu)
            memory: memory
          }
          env: concat(commonEnvVars, datastoreEnvVars)
          probes: [
            {
              // Schema initialization across many databases can take minutes on first start.
              type: 'Startup'
              httpGet: {
                path: '/health/check'
                port: 8080
              }
              initialDelaySeconds: 10
              periodSeconds: 10
              timeoutSeconds: 10
              failureThreshold: 60
            }
            {
              // TCP, not /health/check: a slow database under load must not restart replicas mid-run.
              type: 'Liveness'
              tcpSocket: {
                port: 8080
              }
              periodSeconds: 10
              timeoutSeconds: 5
              failureThreshold: 6
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health/check'
                port: 8080
              }
              periodSeconds: 15
              timeoutSeconds: 10
              failureThreshold: 6
            }
          ]
        }
      ]
      scale: {
        minReplicas: replicas
        maxReplicas: replicas
      }
    }
  }
}

resource storageAccount 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageAccountName
}

resource storageContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storageAccount.id, app.id, roleStorageBlobDataContributor)
  scope: storageAccount
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleStorageBlobDataContributor)
    principalId: app.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource monitoringReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(app.id, monitoringReaderPrincipalId, roleMonitoringReader)
  scope: app
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleMonitoringReader)
    principalId: monitoringReaderPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output fqdn string = app.properties.configuration.ingress.fqdn
output principalId string = app.identity.principalId
