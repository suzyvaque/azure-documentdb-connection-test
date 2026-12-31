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

@description('Tags applied to the resource group and every resource. CostControl=Ignore opts the lab out of the nightly VM deallocation in this subscription; the tag guard runbook re-applies these tags every 5 minutes.')
param tags object = {
  purpose: 'conn-timeout-repro'
  CostControl: 'Ignore'
}

// ---------- network ----------
param vnetAddressSpace string = '10.50.0.0/16'
param peSubnetPrefix string = '10.50.1.0/24'
param clientSubnetPrefix string = '10.50.2.0/24'
param bastionSubnetPrefix string = '10.50.3.0/26'

@description('None = no Bastion (use az vm run-command). Basic needs a public IP.')
@allowed([ 'Developer', 'Basic', 'None' ])
param bastionSku string = 'Developer'

@description('false when the subscription cannot create public IPs: no NAT Gateway, snet-client uses default outbound access.')
param useNatGateway bool = true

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
@description('Cluster name = <docdbClusterPrefix>-<suffix>. docdb-bench + docdbKvNamePrefix bench-docdb + docdbExtraTags {benchPart: true} makes this cluster the capability-benchmark cluster (capacity test RG).')
param docdbClusterPrefix string = 'docdb-repro'
param docdbKvNamePrefix string = 'docdb'
param docdbExtraTags object = {}

// ---------- VMs ----------
param vmAdminUser string = 'reproadmin'
@secure()
param vmAdminPassword string
param probeVmSize string = 'Standard_D4s_v5'
param loadVmSize string = 'Standard_D16s_v5'
@description('Disk controller of the load VMs: NVMe for NVMe-only AMD v6 sizes (e.g. Standard_F16as_v6).')
@allowed([ 'SCSI', 'NVMe' ])
param loadVmDiskController string = 'SCSI'
@minValue(0)
@maxValue(8)
param loadVmCount int = 2
param repoUrl string = 'https://github.com/suzyvaque/azure-documentdb-connection-test'
param repoBranch string = 'test'
param setupScriptUrl string = 'https://raw.githubusercontent.com/suzyvaque/azure-documentdb-connection-test/${repoBranch}/scripts/vm-setup.ps1'

// ---------- Grafana ----------
@description('Object ID of the user who gets Grafana Admin. Keep the real value in parameters.local.json only.')
param adminObjectId string

var clusterName = '${docdbClusterPrefix}-${suffix}'
var keyVaultName = 'kv-repro-${suffix}'
var grafanaName = 'amg-repro-${suffix}'
var automationName = 'aa-repro-${suffix}'

// Deterministic IDs (instead of module outputs) so that what-if can show every resource.
var rgId = '/subscriptions/${subscription().subscriptionId}/resourceGroups/${resourceGroupName}'
var vnetId = '${rgId}/providers/Microsoft.Network/virtualNetworks/vnet-repro'
var peSubnetId = '${vnetId}/subnets/snet-pe'
var clientSubnetId = '${vnetId}/subnets/snet-client'
var bastionSubnetId = '${vnetId}/subnets/AzureBastionSubnet'
var workspaceId = '${rgId}/providers/Microsoft.OperationalInsights/workspaces/law-repro'
var dcrIds = [
  '${rgId}/providers/Microsoft.Insights/dataCollectionRules/dcr-repro-events'
  '${rgId}/providers/Microsoft.Insights/dataCollectionRules/dcr-repro-human'
  '${rgId}/providers/Microsoft.Insights/dataCollectionRules/dcr-repro-perf'
]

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
    useNatGateway: useNatGateway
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
  dependsOn: [ network ]
  params: {
    location: location
    tags: tags
    name: keyVaultName
    docdbAdminPassword: docdbAdminPassword
    vmAdminPassword: vmAdminPassword
    vnetId: vnetId
    peSubnetId: peSubnetId
  }
}

module docdb 'modules/docdb.bicep' = {
  scope: rg
  name: 'docdb'
  dependsOn: [ network, monitoring, keyvault ]
  params: {
    location: location
    tags: union(tags, docdbExtraTags)
    clusterName: clusterName
    adminUser: docdbAdminUser
    adminPassword: docdbAdminPassword
    tier: docdbTier
    shardCount: docdbShardCount
    storageSizeGb: docdbStorageSizeGb
    haMode: docdbHaMode
    serverVersion: docdbServerVersion
    vnetId: vnetId
    peSubnetId: peSubnetId
    privateDnsZoneName: privateDnsZoneName
    workspaceId: workspaceId
    keyVaultName: keyVaultName
    secretPrefix: docdbKvNamePrefix
  }
}

module vmProbe 'modules/vm.bicep' = {
  scope: rg
  name: 'vm-probe'
  dependsOn: [ network, monitoring, keyvault ]
  params: {
    location: location
    tags: tags
    vmName: 'vm-probe'
    role: 'probe'
    vmSize: probeVmSize
    subnetId: clientSubnetId
    adminUser: vmAdminUser
    adminPassword: vmAdminPassword
    keyVaultName: keyVaultName
    dcrIds: dcrIds
    repoUrl: repoUrl
    repoBranch: repoBranch
    setupScriptUrl: setupScriptUrl
  }
}

module vmLoad 'modules/vm.bicep' = [for i in range(1, loadVmCount): {
  scope: rg
  name: 'vm-load-${padLeft(i, 2, '0')}'
  dependsOn: [ network, monitoring, keyvault ]
  params: {
    location: location
    tags: tags
    vmName: 'vm-load-${padLeft(i, 2, '0')}'
    role: 'load'
    vmSize: loadVmSize
    diskControllerType: loadVmDiskController
    subnetId: clientSubnetId
    adminUser: vmAdminUser
    adminPassword: vmAdminPassword
    keyVaultName: keyVaultName
    dcrIds: dcrIds
    repoUrl: repoUrl
    repoBranch: repoBranch
    setupScriptUrl: setupScriptUrl
  }
}]

module bastion 'modules/bastion.bicep' = if (bastionSku != 'None') {
  scope: rg
  name: 'bastion'
  dependsOn: [ network ]
  params: {
    location: location
    tags: tags
    sku: bastionSku
    vnetId: vnetId
    bastionSubnetId: bastionSubnetId
  }
}

module grafana 'modules/grafana.bicep' = {
  scope: rg
  name: 'grafana'
  dependsOn: [ monitoring ]
  params: {
    location: location
    tags: tags
    name: grafanaName
    workspaceId: workspaceId
    adminObjectId: adminObjectId
  }
}

module tagGuard 'modules/tagguard.bicep' = {
  scope: rg
  name: 'tagguard'
  params: {
    location: location
    tags: tags
    name: automationName
    runbookUrl: 'https://raw.githubusercontent.com/suzyvaque/azure-documentdb-connection-test/${repoBranch}/scripts/runbooks/Set-ReproTags.ps1'
  }
}

output resourceGroupName string = rg.name
output clusterName string = docdb.outputs.clusterName
output keyVaultName string = keyVaultName
output workspaceName string = monitoring.outputs.workspaceName
output grafanaName string = grafana.outputs.name
output grafanaEndpoint string = grafana.outputs.endpoint
output automationAccountName string = tagGuard.outputs.name
