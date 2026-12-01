// Logical SQL server: Entra-only authentication, a user-assigned primary identity,
// and VNet rules for the app and load-client subnets.

param name string
param location string
param tags object

@description('Name of the managed identity that becomes the server Entra admin.')
param adminIdentityName string

@description('Client (application) ID of the admin identity. ARM expects the application ID as the SID of an Application admin.')
param adminIdentityClientId string

@description('Resource ID of the user-assigned identity used as the server primary identity.')
param serverIdentityId string

@description('Subnets admitted through virtual network rules.')
param subnetIds array

@description('Operator public IPv4 address or CIDR range (e.g. 203.0.113.8/29) admitted through a firewall rule. Empty = none.')
param allowedSourceIp string

var operatorIsCidr = contains(allowedSourceIp, '/')

resource server 'Microsoft.Sql/servers@2023-08-01' = {
  name: name
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${serverIdentityId}': {}
    }
  }
  properties: {
    primaryUserAssignedIdentityId: serverIdentityId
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

resource vnetRules 'Microsoft.Sql/servers/virtualNetworkRules@2023-08-01' = [for (subnetId, i) in subnetIds: {
  parent: server
  name: 'subnet-${i}'
  properties: {
    virtualNetworkSubnetId: subnetId
    ignoreMissingVnetServiceEndpoint: false
  }
}]

resource operatorRule 'Microsoft.Sql/servers/firewallRules@2023-08-01' = if (!empty(allowedSourceIp)) {
  parent: server
  name: 'operator'
  properties: {
    startIpAddress: operatorIsCidr ? parseCidr(allowedSourceIp).network : allowedSourceIp
    endIpAddress: operatorIsCidr ? parseCidr(allowedSourceIp).broadcast : allowedSourceIp
  }
}

output name string = server.name
output fullyQualifiedDomainName string = server.properties.fullyQualifiedDomainName
