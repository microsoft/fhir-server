// VNet with a delegated Container Apps subnet and a load-client subnet.
// Both subnets have Microsoft.Sql and Microsoft.Storage service endpoints, so SQL and storage
// firewalls admit them through virtual network rules rather than "allow Azure services".

param location string
param tags object
param vnetName string

@description('Operator public IPv4 address or CIDR allowed to SSH to the load client. Empty = no operator rule.')
param allowedSourceIp string

@description('Additional SSH sources (IPv4 addresses, CIDRs, or service tags), one NSG rule each. Use this when SSH egress differs from HTTPS egress, for example behind a corporate proxy.')
param sshAllowedSourcePrefixes array = []

var serviceEndpoints = [
  { service: 'Microsoft.Sql' }
  { service: 'Microsoft.Storage' }
]

var sshRule = {
  direction: 'Inbound'
  access: 'Allow'
  protocol: 'Tcp'
  sourcePortRange: '*'
  destinationAddressPrefix: '*'
  destinationPortRange: '22'
}

var operatorSshRules = empty(allowedSourceIp)
  ? []
  : [
      {
        name: 'allow-ssh-from-operator'
        properties: union(sshRule, { priority: 100, sourceAddressPrefix: allowedSourceIp })
      }
    ]

var extraSshRules = [for (source, i) in sshAllowedSourcePrefixes: {
  name: 'allow-ssh-extra-${i}'
  properties: union(sshRule, { priority: 110 + i, sourceAddressPrefix: source })
}]

// Note: this PUT replaces the NSG's whole rule list, including rules added outside this template
// (for example by Azure Policy); policy-managed rules are re-added by the policy's remediation.
resource loadClientNsg 'Microsoft.Network/networkSecurityGroups@2024-01-01' = {
  name: '${vnetName}-load-nsg'
  location: location
  tags: tags
  properties: {
    securityRules: concat(operatorSshRules, extraSshRules)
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
