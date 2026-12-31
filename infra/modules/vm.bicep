// One Windows Server 2022 VM: no public IP, L: log disk, managed identity with Key Vault secret read,
// Custom Script Extension (.NET 8 SDK, Git, repo checkout), Azure Monitor Agent + DCR associations.
// Used by main.bicep and, on its own, by scripts/add-load-vm.ps1.
param location string = resourceGroup().location
param tags object
param vmName string
@allowed([ 'probe', 'load' ])
param role string
param vmSize string
param subnetId string
param adminUser string
@secure()
param adminPassword string
param keyVaultName string
param dcrIds array
param repoUrl string
param repoBranch string
param setupScriptUrl string
param logDiskSizeGb int = 128
@description('SCSI for Intel Dsv5; NVMe for AMD v6 sizes such as F16as_v6 (NVMe-only).')
@allowed([ 'SCSI', 'NVMe' ])
param diskControllerType string = 'SCSI'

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

resource vm 'Microsoft.Compute/virtualMachines@2024-07-01' = {
  name: vmName
  location: location
  tags: union(tags, { reproRole: role })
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
      windowsConfiguration: {
        timeZone: 'Korea Standard Time'
        // No automatic patch reboots during multi-day runs.
        enableAutomaticUpdates: false
        patchSettings: { patchMode: 'Manual' }
      }
    }
    storageProfile: {
      diskControllerType: diskControllerType
      imageReference: {
        publisher: 'MicrosoftWindowsServer'
        offer: 'WindowsServer'
        sku: '2022-datacenter-g2'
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
          name: 'logdisk-${vmName}'
          lun: 0
          createOption: 'Empty'
          diskSizeGB: logDiskSizeGb
          managedDisk: { storageAccountType: 'Premium_LRS' }
          deleteOption: 'Delete'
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

resource setup 'Microsoft.Compute/virtualMachines/extensions@2024-07-01' = {
  parent: vm
  name: 'repro-setup'
  location: location
  tags: tags
  properties: {
    publisher: 'Microsoft.Compute'
    type: 'CustomScriptExtension'
    typeHandlerVersion: '1.10'
    autoUpgradeMinorVersion: true
    settings: {
      fileUris: [ setupScriptUrl ]
    }
    protectedSettings: {
      commandToExecute: 'powershell -NoProfile -ExecutionPolicy Bypass -File vm-setup.ps1 -RepoUrl "${repoUrl}" -Branch "${repoBranch}" -Role ${role} -KeyVaultName ${keyVaultName}'
    }
  }
}

resource ama 'Microsoft.Compute/virtualMachines/extensions@2024-07-01' = {
  parent: vm
  name: 'AzureMonitorWindowsAgent'
  location: location
  tags: tags
  properties: {
    publisher: 'Microsoft.Azure.Monitor'
    type: 'AzureMonitorWindowsAgent'
    typeHandlerVersion: '1.0'
    autoUpgradeMinorVersion: true
    enableAutomaticUpgrade: true
  }
  dependsOn: [ setup ]
}

resource dcrAssoc 'Microsoft.Insights/dataCollectionRuleAssociations@2023-03-11' = [for (dcrId, i) in dcrIds: {
  name: 'dcra-${last(split(dcrId, '/'))}'
  scope: vm
  properties: { dataCollectionRuleId: dcrId }
  dependsOn: [ ama ]
}]

output vmId string = vm.id
output principalId string = vm.identity.principalId
