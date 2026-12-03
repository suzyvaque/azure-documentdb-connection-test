// One MongoDB Community 8.0 node for the capability benchmark (deployed by bench.bicep).
// Ubuntu 24.04 LTS Gen2, zonal, TrustedLaunch, accelerated networking, NVMe disk controller (Das_v6), no public IP,
// managed identity with Key Vault secret read, one Premium SSD v2 data disk (LUN 0, /data), CustomScript (scripts/mongo-setup.sh),
// Azure Monitor Linux agent + association to the Linux perf DCR.
param location string = resourceGroup().location
param tags object
param vmName string
@description('Availability zone of the VM and its Premium SSD v2 disk.')
param zone string = '2'
@description('AMD Das_v6 (NVMe-only sizes): M40 D4as_v6, M50 D8as_v6, M60 D16as_v6, M80 D32as_v6.')
param vmSize string = 'Standard_D8as_v6'
@description('Das_v6 sizes only support the NVMe disk controller.')
@allowed([ 'NVMe', 'SCSI' ])
param diskControllerType string = 'NVMe'
param subnetId string
param adminUser string
@secure()
param adminPassword string
param keyVaultName string
param dcrId string
param setupScriptUrl string
@description('1-based replica-set member index (mongo-01 = 1) and the node count; passed to mongo-setup.sh.')
param nodeIndex int
param nodeCount int
param mongoAdminUser string
param dataDiskSizeGb int = 512
param dataDiskIops int = 15200
param dataDiskMBps int = 360

// Key Vault Secrets User (built-in)
var kvSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'

resource nic 'Microsoft.Network/networkInterfaces@2024-05-01' = {
  name: 'nic-${vmName}'
  location: location
  tags: tags
  properties: {
    enableAcceleratedNetworking: true
    ipConfigurations: [
      {
        name: 'ipconfig1'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: { id: subnetId }
        }
      }
    ]
  }
}

// Premium SSD v2: zonal, no host caching. IOPS / MB/s are changed later with scripts/bench-ops.ps1 -Action MongoDiskPerf
// (max 4 changes per 24 h; creation counts as one). Redeployments must pass the current values.
resource dataDisk 'Microsoft.Compute/disks@2024-03-02' = {
  name: 'datadisk-${vmName}'
  location: location
  tags: tags
  zones: [ zone ]
  sku: { name: 'PremiumV2_LRS' }
  properties: {
    creationData: { createOption: 'Empty' }
    diskSizeGB: dataDiskSizeGb
    diskIOPSReadWrite: dataDiskIops
    diskMBpsReadWrite: dataDiskMBps
  }
}

resource vm 'Microsoft.Compute/virtualMachines@2024-07-01' = {
  name: vmName
  location: location
  tags: union(tags, { reproRole: 'mongo' })
  zones: [ zone ]
  identity: { type: 'SystemAssigned' }
  properties: {
    hardwareProfile: { vmSize: vmSize }
    securityProfile: {
      securityType: 'TrustedLaunch'
      uefiSettings: { secureBootEnabled: true, vTpmEnabled: true }
    }
    osProfile: {
      computerName: vmName
      adminUsername: adminUser
      adminPassword: adminPassword
      linuxConfiguration: {
        disablePasswordAuthentication: false
        patchSettings: { patchMode: 'ImageDefault' }
      }
    }
    storageProfile: {
      diskControllerType: diskControllerType
      imageReference: {
        publisher: 'Canonical'
        offer: 'ubuntu-24_04-lts'
        sku: 'server'
        version: 'latest'
      }
      osDisk: {
        name: 'osdisk-${vmName}'
        createOption: 'FromImage'
        managedDisk: { storageAccountType: 'Premium_LRS' }
        deleteOption: 'Delete'
      }
      dataDisks: [
        {
          lun: 0
          createOption: 'Attach'
          caching: 'None'
          deleteOption: 'Delete'
          managedDisk: { id: dataDisk.id }
        }
      ]
    }
    networkProfile: {
      networkInterfaces: [ { id: nic.id, properties: { deleteOption: 'Delete' } } ]
    }
    diagnosticsProfile: { bootDiagnostics: { enabled: true } }
  }
}

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: keyVaultName
}

resource kvRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(kv.id, vm.id, kvSecretsUserRoleId)
  scope: kv
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsUserRoleId)
    principalId: vm.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// mongo-setup.sh reads the TLS / keyfile / admin secrets from Key Vault with the VM identity: it needs kvRead.
resource setup 'Microsoft.Compute/virtualMachines/extensions@2024-07-01' = {
  parent: vm
  name: 'mongo-setup'
  location: location
  tags: tags
  properties: {
    publisher: 'Microsoft.Azure.Extensions'
    type: 'CustomScript'
    typeHandlerVersion: '2.1'
    autoUpgradeMinorVersion: true
    settings: {
      fileUris: [ setupScriptUrl ]
    }
    protectedSettings: {
      commandToExecute: 'bash mongo-setup.sh ${nodeIndex} ${nodeCount} ${keyVaultName} ${mongoAdminUser}'
    }
  }
  dependsOn: [ kvRead ]
}

resource ama 'Microsoft.Compute/virtualMachines/extensions@2024-07-01' = {
  parent: vm
  name: 'AzureMonitorLinuxAgent'
  location: location
  tags: tags
  properties: {
    publisher: 'Microsoft.Azure.Monitor'
    type: 'AzureMonitorLinuxAgent'
    typeHandlerVersion: '1.0'
    autoUpgradeMinorVersion: true
    enableAutomaticUpgrade: true
  }
  dependsOn: [ setup ]
}

resource dcrAssoc 'Microsoft.Insights/dataCollectionRuleAssociations@2023-03-11' = {
  name: 'dcra-${last(split(dcrId, '/'))}'
  scope: vm
  properties: { dataCollectionRuleId: dcrId }
  dependsOn: [ ama ]
}

output vmId string = vm.id
output principalId string = vm.identity.principalId
