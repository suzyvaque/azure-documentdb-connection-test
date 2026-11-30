// Key Vault (RBAC) holding the DocumentDB admin password and the VM admin password.
param location string
param tags object
param name string
@secure()
param docdbAdminPassword string
@secure()
param vmAdminPassword string

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

resource secDocdbPwd 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'docdb-admin-password'
  properties: { value: docdbAdminPassword }
}

resource secVmPwd 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'vm-admin-password'
  properties: { value: vmAdminPassword }
}

output name string = kv.name
output id string = kv.id
