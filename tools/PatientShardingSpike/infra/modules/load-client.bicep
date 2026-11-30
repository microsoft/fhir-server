// Linux load-generation VM in the spike VNet. cloud-init installs the Azure CLI, azcopy, sqlcmd,
// and the .NET SDK, then clones this repository and builds tools/PerfTester.
// Deployed without availability zones: some D-series v5 sizes are restricted to non-zonal placement.

param name string
param location string
param tags object
param vmSize string
param adminUsername string

@description('SSH public key for adminUsername. Password authentication is disabled.')
param sshPublicKey string

param subnetId string

@description('Attach a static public IP so the operator can SSH in (inbound limited by NSG).')
param publicIp bool

@description('User-assigned identity attached to the VM (storage and SQL access).')
param identityId string
param identityClientId string

param repoUrl string
param repoBranch string
param shardedFhirUrl string
param baselineFhirUrl string
param storageBlobUri string
param catalogServerFqdn string
param baselineServerFqdn string

var cloudInit = reduce(
  items({
    __REPO_URL__: repoUrl
    __REPO_BRANCH__: repoBranch
    __ADMIN_USER__: adminUsername
    __FHIR_SHARDED_URL__: shardedFhirUrl
    __FHIR_BASELINE_URL__: baselineFhirUrl
    __STORAGE_URI__: storageBlobUri
    __IDENTITY_CLIENT_ID__: identityClientId
    __CATALOG_SERVER__: catalogServerFqdn
    __BASELINE_SERVER__: baselineServerFqdn
  }),
  loadTextContent('cloud-init.yaml'),
  (text, token) => replace(string(text), token.key, token.value)
)

resource pip 'Microsoft.Network/publicIPAddresses@2024-01-01' = if (publicIp) {
  name: '${name}-pip'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
  }
}

resource nic 'Microsoft.Network/networkInterfaces@2024-01-01' = {
  name: '${name}-nic'
  location: location
  tags: tags
  properties: {
    enableAcceleratedNetworking: true
    ipConfigurations: [
      {
        name: 'ipconfig1'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: {
            id: subnetId
          }
          publicIPAddress: publicIp
            ? {
                id: pip.id
              }
            : null
        }
      }
    ]
  }
}

resource vm 'Microsoft.Compute/virtualMachines@2024-07-01' = {
  name: name
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    hardwareProfile: {
      vmSize: vmSize
    }
    storageProfile: {
      imageReference: {
        publisher: 'Canonical'
        offer: 'ubuntu-24_04-lts'
        sku: 'server'
        version: 'latest'
      }
      osDisk: {
        name: '${name}-osdisk'
        createOption: 'FromImage'
        diskSizeGB: 256
        deleteOption: 'Delete'
        managedDisk: {
          storageAccountType: 'Premium_LRS'
        }
      }
    }
    osProfile: {
      computerName: take(replace(name, '_', '-'), 63)
      adminUsername: adminUsername
      customData: base64(cloudInit)
      linuxConfiguration: {
        disablePasswordAuthentication: true
        ssh: {
          publicKeys: [
            {
              path: '/home/${adminUsername}/.ssh/authorized_keys'
              keyData: sshPublicKey
            }
          ]
        }
      }
    }
    networkProfile: {
      networkInterfaces: [
        {
          id: nic.id
          properties: {
            deleteOption: 'Delete'
          }
        }
      ]
    }
    securityProfile: {
      securityType: 'TrustedLaunch'
      uefiSettings: {
        secureBootEnabled: true
        vTpmEnabled: true
      }
    }
    diagnosticsProfile: {
      bootDiagnostics: {
        enabled: true
      }
    }
  }
}

output publicIp string = publicIp ? pip!.properties.ipAddress : ''
output privateIp string = nic.properties.ipConfigurations[0].properties.privateIPAddress
