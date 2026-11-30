// Connection-timeout repro lab for Azure DocumentDB. Subscription-scope entry point.
// Deploy with scripts/deploy.ps1 (quota checks + what-if + confirmation).
// Do NOT re-run this template to add VMs or while the cluster is paused: use scripts/add-load-vm.ps1.
targetScope = 'subscription'

@description('Azure region for every resource.')
param location string = 'koreacentral'

@description('Resource group to create.')
param resourceGroupName string = 'rg-docdb-repro-krc'

@description('Short suffix for globally unique names (cluster, Key Vault, Grafana).')
@maxLength(8)
param suffix string = take(uniqueString(subscription().id, resourceGroupName), 6)

@description('Tags applied to every resource.')
param tags object = { purpose: 'conn-timeout-repro' }

// ---------- network ----------
param vnetAddressSpace string = '10.50.0.0/16'
param peSubnetPrefix string = '10.50.1.0/24'
param clientSubnetPrefix string = '10.50.2.0/24'
param bastionSubnetPrefix string = '10.50.3.0/26'

@allowed([ 'Developer', 'Basic' ])
param bastionSku string = 'Developer'

// ---------- DocumentDB ----------
param docdbAdminUser string = 'reproadmin'
@secure()
param docdbAdminPassword string
param docdbTier string = 'M80'
param docdbShardCount int = 2
param docdbStorageSizeGb int = 512
@allowed([ 'Disabled', 'SameZone', 'ZoneRedundantPreferred' ])
param docdbHaMode string = 'ZoneRedundantPreferred'
@description('Empty = latest server version.')
param docdbServerVersion string = ''
param privateDnsZoneName string = 'privatelink.mongocluster.cosmos.azure.com'

// ---------- VMs ----------
param vmAdminUser string = 'reproadmin'
@secure()
param vmAdminPassword string
param probeVmSize string = 'Standard_D4s_v5'
param loadVmSize string = 'Standard_D16s_v5'
@minValue(0)
@maxValue(8)
param loadVmCount int = 2
param repoUrl string = 'https://github.com/suzyvaque/azure-documentdb-connection-test'
param repoBranch string = 'test'
param setupScriptUrl string = 'https://raw.githubusercontent.com/suzyvaque/azure-documentdb-connection-test/${repoBranch}/scripts/vm-setup.ps1'

// ---------- Grafana ----------
@description('Object ID of the user who gets Grafana Admin. Keep the real value in parameters.local.json only.')
param adminObjectId string

var clusterName = 'docdb-repro-${suffix}'
var keyVaultName = 'kv-repro-${suffix}'
var grafanaName = 'amg-repro-${suffix}'

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: tags
}

module network 'modules/network.bicep' = {
  scope: rg
  name: 'network'
  params: {
    location: location
    tags: tags
    addressSpace: vnetAddressSpace
    peSubnetPrefix: peSubnetPrefix
    clientSubnetPrefix: clientSubnetPrefix
    bastionSubnetPrefix: bastionSubnetPrefix
    bastionSku: bastionSku
  }
}

module monitoring 'modules/monitoring.bicep' = {
  scope: rg
  name: 'monitoring'
  params: {
    location: location
    tags: tags
  }
}

module keyvault 'modules/keyvault.bicep' = {
  scope: rg
  name: 'keyvault'
  params: {
    location: location
    tags: tags
    name: keyVaultName
    docdbAdminPassword: docdbAdminPassword
    vmAdminPassword: vmAdminPassword
  }
}

module docdb 'modules/docdb.bicep' = {
  scope: rg
  name: 'docdb'
  params: {
    location: location
    tags: tags
    clusterName: clusterName
    adminUser: docdbAdminUser
    adminPassword: docdbAdminPassword
    tier: docdbTier
    shardCount: docdbShardCount
    storageSizeGb: docdbStorageSizeGb
    haMode: docdbHaMode
    serverVersion: docdbServerVersion
    vnetId: network.outputs.vnetId
    peSubnetId: network.outputs.peSubnetId
    privateDnsZoneName: privateDnsZoneName
    workspaceId: monitoring.outputs.workspaceId
    keyVaultName: keyvault.outputs.name
  }
}

module vmProbe 'modules/vm.bicep' = {
  scope: rg
  name: 'vm-probe'
  params: {
    location: location
    tags: tags
    vmName: 'vm-probe'
    role: 'probe'
    vmSize: probeVmSize
    subnetId: network.outputs.clientSubnetId
    adminUser: vmAdminUser
    adminPassword: vmAdminPassword
    keyVaultName: keyvault.outputs.name
    dcrIds: monitoring.outputs.dcrIds
    repoUrl: repoUrl
    repoBranch: repoBranch
    setupScriptUrl: setupScriptUrl
  }
}

module vmLoad 'modules/vm.bicep' = [for i in range(1, loadVmCount): {
  scope: rg
  name: 'vm-load-${padLeft(i, 2, '0')}'
  params: {
    location: location
    tags: tags
    vmName: 'vm-load-${padLeft(i, 2, '0')}'
    role: 'load'
    vmSize: loadVmSize
    subnetId: network.outputs.clientSubnetId
    adminUser: vmAdminUser
    adminPassword: vmAdminPassword
    keyVaultName: keyvault.outputs.name
    dcrIds: monitoring.outputs.dcrIds
    repoUrl: repoUrl
    repoBranch: repoBranch
    setupScriptUrl: setupScriptUrl
  }
}]

module bastion 'modules/bastion.bicep' = {
  scope: rg
  name: 'bastion'
  params: {
    location: location
    tags: tags
    sku: bastionSku
    vnetId: network.outputs.vnetId
    bastionSubnetId: network.outputs.bastionSubnetId
  }
}

module grafana 'modules/grafana.bicep' = {
  scope: rg
  name: 'grafana'
  params: {
    location: location
    tags: tags
    name: grafanaName
    workspaceId: monitoring.outputs.workspaceId
    adminObjectId: adminObjectId
  }
}

output resourceGroupName string = rg.name
output clusterName string = docdb.outputs.clusterName
output keyVaultName string = keyvault.outputs.name
output workspaceName string = monitoring.outputs.workspaceName
output grafanaName string = grafana.outputs.name
output grafanaEndpoint string = grafana.outputs.endpoint
