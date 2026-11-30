// VNet with a delegated Container Apps subnet and a load-client subnet.
// Both subnets have Microsoft.Sql and Microsoft.Storage service endpoints, so SQL and storage
// firewalls admit them through virtual network rules rather than "allow Azure services".

param location string
param tags object
param vnetName string

@description('Operator public IPv4 address allowed to SSH to the load client. Empty = no inbound SSH.')
param allowedSourceIp string

var serviceEndpoints = [
  { service: 'Microsoft.Sql' }
  { service: 'Microsoft.Storage' }
]

resource loadClientNsg 'Microsoft.Network/networkSecurityGroups@2024-01-01' = {
  name: '${vnetName}-load-nsg'
  location: location
  tags: tags
  properties: {
    securityRules: empty(allowedSourceIp)
      ? []
      : [
          {
            name: 'allow-ssh-from-operator'
            properties: {
              priority: 100
              direction: 'Inbound'
              access: 'Allow'
              protocol: 'Tcp'
              sourceAddressPrefix: allowedSourceIp
              sourcePortRange: '*'
              destinationAddressPrefix: '*'
              destinationPortRange: '22'
            }
          }
        ]
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-01-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [
        '10.60.0.0/16'
      ]
    }
    subnets: [
      {
        name: 'snet-aca'
        properties: {
          addressPrefix: '10.60.0.0/23'
          serviceEndpoints: serviceEndpoints
          delegations: [
            {
              name: 'aca'
              properties: {
                serviceName: 'Microsoft.App/environments'
              }
            }
          ]
        }
      }
      {
        name: 'snet-load'
        properties: {
          addressPrefix: '10.60.2.0/24'
          serviceEndpoints: serviceEndpoints
          networkSecurityGroup: {
            id: loadClientNsg.id
          }
        }
      }
    ]
  }
}

output vnetId string = vnet.id
output containerAppsSubnetId string = vnet.properties.subnets[0].id
output loadClientSubnetId string = vnet.properties.subnets[1].id
