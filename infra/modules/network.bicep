// VNet, subnets, NSG (deny all inbound except Bastion RDP), NAT Gateway for outbound.
param location string
param tags object
param vnetName string = 'vnet-repro'
param addressSpace string
param peSubnetPrefix string
param clientSubnetPrefix string
param bastionSubnetPrefix string
param bastionSku string
@description('false = no public IP resources (NAT needs one): snet-client uses platform default outbound access instead.')
param useNatGateway bool = true

// Bastion Developer SKU connects from the platform address 168.63.129.16; Basic connects from AzureBastionSubnet.
var bastionSource = bastionSku == 'Developer' ? '168.63.129.16' : bastionSubnetPrefix

var bastionRule = [
  {
    name: 'AllowBastionRdpInbound'
    properties: {
      priority: 100
      direction: 'Inbound'
      access: 'Allow'
      protocol: 'Tcp'
      sourceAddressPrefix: bastionSource
      sourcePortRange: '*'
      destinationAddressPrefix: clientSubnetPrefix
      destinationPortRange: '3389'
    }
  }
]
resource natPip 'Microsoft.Network/publicIPAddresses@2024-05-01' = if (useNatGateway) {
  name: 'pip-nat-repro'
  location: location
  tags: tags
  sku: { name: 'Standard' }
  properties: { publicIPAllocationMethod: 'Static' }
}

resource nat 'Microsoft.Network/natGateways@2024-05-01' = if (useNatGateway) {
  name: 'nat-repro'
  location: location
  tags: tags
  sku: { name: 'Standard' }
  properties: {
    idleTimeoutInMinutes: 4
    publicIpAddresses: [ { id: natPip.id } ]
  }
}

resource nsgClient 'Microsoft.Network/networkSecurityGroups@2024-05-01' = {
  name: 'nsg-snet-client'
  location: location
  tags: tags
  properties: {
    securityRules: concat(bastionSku == 'None' ? [] : bastionRule, [
      {
        name: 'DenyAllInbound'
        properties: {
          priority: 4096
          direction: 'Inbound'
          access: 'Deny'
          protocol: '*'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '*'
        }
      }
    ])
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: [ addressSpace ] }
    subnets: [
      {
        name: 'snet-pe'
        properties: {
          addressPrefix: peSubnetPrefix
          privateEndpointNetworkPolicies: 'Disabled'
        }
      }
      {
        name: 'snet-client'
        properties: {
          addressPrefix: clientSubnetPrefix
          networkSecurityGroup: { id: nsgClient.id }
          natGateway: useNatGateway ? { id: nat.id } : null
          defaultOutboundAccess: !useNatGateway
        }
      }
      {
        name: 'AzureBastionSubnet'
        properties: { addressPrefix: bastionSubnetPrefix }
      }
    ]
  }
}

output vnetId string = vnet.id
output vnetName string = vnet.name
output peSubnetId string = vnet.properties.subnets[0].id
output clientSubnetId string = vnet.properties.subnets[1].id
output bastionSubnetId string = vnet.properties.subnets[2].id
