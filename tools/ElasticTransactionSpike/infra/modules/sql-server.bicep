// Standalone mode only: a logical server with Entra-only authentication. The spike's user-assigned
// identity is the Entra admin, so it can create tables, run SchemaManager, read DMVs, and KILL
// sessions without any T-SQL grant step.

param name string
param location string
param tags object
param adminIdentityName string

@description('Client (application) ID of the admin identity. ARM expects it as the SID of an Application admin.')
param adminIdentityClientId string

@description('Operator public IPv4 address admitted through a firewall rule. Empty = none.')
param allowedSourceIp string

resource server 'Microsoft.Sql/servers@2023-08-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      azureADOnlyAuthentication: true
      principalType: 'Application'
      login: adminIdentityName
      sid: adminIdentityClientId
      tenantId: tenant().tenantId
    }
  }
}

// Azure Container Instances have no stable outbound IP, so admit Azure-internal traffic. Access still
// requires an Entra token for the admin identity, because SQL authentication is disabled.
resource allowAzure 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: server
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

resource operatorRule 'Microsoft.Sql/servers/firewallRules@2023-08-01' = if (!empty(allowedSourceIp)) {
  parent: server
  name: 'operator'
  properties: {
    startIpAddress: allowedSourceIp
    endIpAddress: allowedSourceIp
  }
}

output name string = server.name
output fullyQualifiedDomainName string = server.properties.fullyQualifiedDomainName
