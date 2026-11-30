// Azure Bastion: Developer SKU (no public IP, shared infra) or Basic (dedicated, AzureBastionSubnet, public IP).
param location string
param tags object
@allowed([ 'Developer', 'Basic', 'None' ])
param sku string
param vnetId string
param bastionSubnetId string

resource pip 'Microsoft.Network/publicIPAddresses@2024-05-01' = if (sku == 'Basic') {
  name: 'pip-bastion-repro'
  location: location
  tags: tags
  sku: { name: 'Standard' }
  properties: { publicIPAllocationMethod: 'Static' }
}

resource bastionDev 'Microsoft.Network/bastionHosts@2024-05-01' = if (sku == 'Developer') {
  name: 'bas-repro'
  location: location
  tags: tags
  sku: { name: 'Developer' }
  properties: {
    virtualNetwork: { id: vnetId }
  }
}

resource bastionBasic 'Microsoft.Network/bastionHosts@2024-05-01' = if (sku == 'Basic') {
  name: 'bas-repro'
  location: location
  tags: tags
  sku: { name: 'Basic' }
  properties: {
    ipConfigurations: [
      {
        name: 'ipconfig1'
        properties: {
          subnet: { id: bastionSubnetId }
          publicIPAddress: { id: pip.id }
        }
      }
    ]
  }
}
