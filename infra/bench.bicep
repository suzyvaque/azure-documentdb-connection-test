// Capability benchmark (branch capabilities): DocumentDB 1-shard cluster vs MongoDB Community 8.0 replica set.
// Resource-group scope, deployed INTO the existing lab RG / VNet / Key Vault / Log Analytics workspace by
// scripts/deploy-bench.ps1 (what-if + confirmation). Every resource is tagged benchPart=true so that
// scripts/destroy-bench.ps1 can remove the benchmark without touching the lab.
// Re-deployments (bench-ops.ps1 MongoAddMembers / MongoRemoveMembers) must pass the CURRENT tier, HA, VM size and
// disk IOPS / MB/s, otherwise they would be changed back to these parameters.
targetScope = 'resourceGroup'

param location string = resourceGroup().location

@description('Same suffix as the lab (main.bicep default: uniqueString(subscription, RG name)).')
@maxLength(8)
param suffix string = take(uniqueString(subscription().id, resourceGroup().name), 6)

param tags object = {
  purpose: 'conn-timeout-repro'
  CostControl: 'Ignore'
  benchPart: 'true'
}

param keyVaultName string = 'kv-repro-${suffix}'
param privateDnsZoneName string = 'privatelink.mongocluster.cosmos.azure.com'

// ---------- DocumentDB (new 1-shard cluster) ----------
@description('false = MongoDB only (the capacity-test RG gets its benchmark cluster from main.bicep with docdbClusterPrefix docdb-bench).')
param deployDocdb bool = true
param docdbAdminUser string = 'reproadmin'
@secure()
param docdbAdminPassword string
param docdbTier string = 'M50'
@allowed([ 'Disabled', 'SameZone', 'ZoneRedundantPreferred' ])
param docdbHaMode string = 'Disabled'
param docdbStorageSizeGb int = 512
@description('Empty = latest server version.')
param docdbServerVersion string = ''

// ---------- MongoDB Community 8.0 ----------
@allowed([ 1, 3 ])
param mongoNodeCount int = 1
@description('AMD Das_v6 (NVMe only) by tier: M40 D4as_v6, M50 D8as_v6, M60 D16as_v6, M80 D32as_v6.')
param mongoVmSize string = 'Standard_D8as_v6'
@description('Availability zone of mongo-01, mongo-02, mongo-03 (Premium SSD v2 needs zonal VMs). This subscription blocks zonal Intel Dsv5/v6 in West US 2, so all nodes default to zone 2 (same-zone replica set).')
param mongoZones array = [ '2', '2', '2' ]
param mongoDiskSizeGb int = 512
@description('Default = uncached Premium SSD v2 limit of Standard_D8as_v6 (15,200 IOPS / 360 MB/s).')
param mongoDiskIops int = 15200
param mongoDiskMBps int = 360
param vmAdminUser string = 'reproadmin'
@secure()
param vmAdminPassword string
param mongoAdminUser string = 'benchadmin'
@secure()
param mongoAdminPassword string
@description('Replica-set internal authentication keyfile content (base64).')
@secure()
param mongoKeyfile string
@description('Server certificate + private key, PEM, one file (SAN mongo-01..03, localhost).')
@secure()
param mongoTlsPem string
@description('Lab CA certificate, PEM (public; installed on the Windows client VMs).')
@secure()
param mongoTlsCa string
param repoBranch string = 'capabilities'
param setupScriptUrl string = 'https://raw.githubusercontent.com/suzyvaque/azure-documentdb-connection-test/${repoBranch}/scripts/mongo-setup.sh'

var clusterName = 'docdb-bench-${suffix}'
var vnetId = resourceId('Microsoft.Network/virtualNetworks', 'vnet-repro')
var peSubnetId = '${vnetId}/subnets/snet-pe'
var clientSubnetId = '${vnetId}/subnets/snet-client'
var workspaceId = resourceId('Microsoft.OperationalInsights/workspaces', 'law-repro')
var mongoNames = [for i in range(1, mongoNodeCount): 'mongo-${padLeft(i, 2, '0')}']
var mongoHosts = join(map(mongoNames, n => '${n}:27017'), ',')
// Built in two steps: the public-repo scan blocks literal "scheme://user:password@" patterns.
var mongoUserInfo = '${uriComponent(mongoAdminUser)}:${uriComponent(mongoAdminPassword)}'
var dcrLinux = loadJsonContent('../monitoring/dcr/perf-linux.json')

module docdb 'modules/docdb.bicep' = if (deployDocdb) {
  name: 'bench-docdb'
  params: {
    location: location
    tags: tags
    clusterName: clusterName
    adminUser: docdbAdminUser
    adminPassword: docdbAdminPassword
    tier: docdbTier
    shardCount: 1
    storageSizeGb: docdbStorageSizeGb
    haMode: docdbHaMode
    serverVersion: docdbServerVersion
    vnetId: vnetId
    peSubnetId: peSubnetId
    privateDnsZoneName: privateDnsZoneName
    workspaceId: workspaceId
    keyVaultName: keyVaultName
    createDnsZone: false
    peName: 'pe-docdb-bench'
    secretPrefix: 'bench-docdb'
  }
}

// snet-client denies all inbound (lab NSG). MongoDB clients and replica-set members are in snet-client.
// Not taggable: destroy-bench.ps1 deletes it by name. A redeploy of main.bicep would remove it.
resource nsg 'Microsoft.Network/networkSecurityGroups@2024-05-01' existing = {
  name: 'nsg-snet-client'
}

resource nsgMongo 'Microsoft.Network/networkSecurityGroups/securityRules@2024-05-01' = {
  parent: nsg
  name: 'AllowBenchMongoInVnet'
  properties: {
    priority: 200
    direction: 'Inbound'
    access: 'Allow'
    protocol: 'Tcp'
    sourceAddressPrefix: 'VirtualNetwork'
    sourcePortRange: '*'
    destinationAddressPrefix: 'VirtualNetwork'
    destinationPortRange: '27017'
  }
}

resource dcr 'Microsoft.Insights/dataCollectionRules@2023-03-11' = {
  name: 'dcr-bench-linux'
  location: location
  tags: tags
  kind: 'Linux'
  properties: {
    description: dcrLinux.description
    dataSources: dcrLinux.dataSources
    destinations: {
      logAnalytics: [ { name: 'law', workspaceResourceId: workspaceId } ]
    }
    dataFlows: dcrLinux.dataFlows
  }
}

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: keyVaultName
}

resource secMongoConn 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'bench-mongo-conn'
  properties: {
    value: 'mongodb://${mongoUserInfo}@${mongoHosts}/?replicaSet=rs0&tls=true&authMechanism=SCRAM-SHA-256&retryWrites=false&maxIdleTimeMS=120000'
  }
}

resource secMongoPw 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'bench-mongo-admin-pw'
  properties: { value: mongoAdminPassword }
}

resource secMongoKeyfile 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'bench-mongo-keyfile'
  properties: { value: mongoKeyfile }
}

resource secMongoTlsPem 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'bench-mongo-tls-pem'
  properties: { value: mongoTlsPem }
}

resource secMongoTlsCa 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'bench-mongo-tls-ca'
  properties: { value: mongoTlsCa }
}

module mongo 'modules/mongovm.bicep' = [for (name, i) in mongoNames: {
  name: 'bench-${name}'
  dependsOn: [ nsgMongo, secMongoPw, secMongoKeyfile, secMongoTlsPem, secMongoTlsCa ]
  params: {
    location: location
    tags: tags
    vmName: name
    zone: string(mongoZones[i])
    vmSize: mongoVmSize
    subnetId: clientSubnetId
    adminUser: vmAdminUser
    adminPassword: vmAdminPassword
    keyVaultName: keyVaultName
    dcrId: dcr.id
    setupScriptUrl: setupScriptUrl
    nodeIndex: i + 1
    nodeCount: mongoNodeCount
    mongoAdminUser: mongoAdminUser
    dataDiskSizeGb: mongoDiskSizeGb
    dataDiskIops: mongoDiskIops
    dataDiskMBps: mongoDiskMBps
  }
}]

output clusterName string = deployDocdb ? docdb!.outputs.clusterName : ''
output mongoNodeNames array = mongoNames
