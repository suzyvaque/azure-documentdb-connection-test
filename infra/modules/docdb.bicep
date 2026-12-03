// Azure DocumentDB cluster (public access off), private endpoint + private DNS, diagnostics,
// and the connection-string secrets in Key Vault.
// Used by main.bicep (lab cluster, defaults) and bench.bicep (capability benchmark cluster: existing DNS zone,
// own private endpoint and secret names).
param location string
param tags object
param clusterName string
param adminUser string
@secure()
param adminPassword string
param tier string
param shardCount int
param storageSizeGb int
param haMode string
param serverVersion string
param vnetId string
param peSubnetId string
param privateDnsZoneName string
param workspaceId string
param keyVaultName string
@description('false = use the existing zone privateDnsZoneName in this RG (created and linked by the lab deployment).')
param createDnsZone bool = true
param peName string = 'pe-docdb'
@description('Key Vault secrets: <secretPrefix>-conn and <secretPrefix>-conn-template.')
#disable-next-line secure-secrets-in-params // a name prefix, not a secret
param secretPrefix string = 'docdb'

resource cluster 'Microsoft.DocumentDB/mongoClusters@2026-09-01' = {
  name: clusterName
  location: location
  tags: tags
  // serverVersion is omitted when empty (the API rejects null) so the service picks the latest.
  properties: union({
    administrator: {
      userName: adminUser
      password: adminPassword
    }
    compute: { tier: tier }
    sharding: { shardCount: shardCount }
    storage: { sizeGb: storageSizeGb }
    highAvailability: { targetMode: haMode }
    publicNetworkAccess: 'Disabled'
  }, empty(serverVersion) ? {} : { serverVersion: serverVersion })
}

resource dnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = if (createDnsZone) {
  name: privateDnsZoneName
  location: 'global'
  tags: tags
}

resource dnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = if (createDnsZone) {
  parent: dnsZone
  name: 'link-vnet-repro'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: { id: vnetId }
  }
}

resource pe 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: peName
  location: location
  tags: tags
  properties: {
    subnet: { id: peSubnetId }
    privateLinkServiceConnections: [
      {
        name: '${peName}-conn'
        properties: {
          privateLinkServiceId: cluster.id
          groupIds: [ 'MongoCluster' ]
        }
      }
    ]
  }
}

resource peDns 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: pe
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'mongocluster'
        properties: { privateDnsZoneId: resourceId('Microsoft.Network/privateDnsZones', privateDnsZoneName) }
      }
    ]
  }
  dependsOn: [ dnsZone ]
}

resource diag 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'diag-to-law-repro'
  scope: cluster
  properties: {
    workspaceId: workspaceId
    logs: [ { category: 'vCoreMongoRequests', enabled: true } ]
    metrics: [ { category: 'AllMetrics', enabled: true } ]
  }
}

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: keyVaultName
}

// Portal-style global SRV string with <user>/<password> placeholders.
var connTemplate = cluster.properties.connectionString

resource secConnTemplate 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: '${secretPrefix}-conn-template'
  properties: { value: connTemplate }
}

resource secConn 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: '${secretPrefix}-conn'
  properties: {
    value: replace(replace(connTemplate, '<user>', uriComponent(adminUser)), '<password>', uriComponent(adminPassword))
  }
}

output clusterId string = cluster.id
output clusterName string = cluster.name
