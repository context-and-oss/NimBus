// Starter virtual network for public-mode NimBus deployments using provisioned Azure SQL.
// Creates two properly delegated subnets with the Microsoft.Sql service endpoint and a NAT
// gateway for reliable outbound connectivity so the SQL server admits only the Resolver and
// WebApp subnets (no AllowAllWindowsAzureIps rule).

param solutionId string
param environment string = 'dev'
param locationParam string = resourceGroup().location

@allowed([
  'ElasticPremium'
  'FlexConsumption'
])
param resolverPlan string = 'FlexConsumption'

param vnetAddressPrefix string = '10.42.0.0/22'
param resolverSubnetPrefix string = '10.42.0.0/24'
param webAppSubnetPrefix string = '10.42.1.0/24'

var resolverDelegationServiceName = resolverPlan == 'FlexConsumption'
  ? 'Microsoft.App/environments'
  : 'Microsoft.Web/serverFarms'
var vnetName = 'vnet-${solutionId}-${environment}'
var natGatewayName = 'nat-${solutionId}-${environment}'
var natPublicIpName = 'pip-${solutionId}-${environment}-nat'

resource natPublicIp 'Microsoft.Network/publicIPAddresses@2024-05-01' = {
  name: natPublicIpName
  location: locationParam
  sku: {
    name: 'Standard'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
    publicIPAddressVersion: 'IPv4'
  }
}

resource natGateway 'Microsoft.Network/natGateways@2024-05-01' = {
  name: natGatewayName
  location: locationParam
  sku: {
    name: 'Standard'
  }
  properties: {
    idleTimeoutInMinutes: 4
    publicIpAddresses: [
      {
        id: natPublicIp.id
      }
    ]
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: vnetName
  location: locationParam
  properties: {
    addressSpace: {
      addressPrefixes: [
        vnetAddressPrefix
      ]
    }
    subnets: [
      {
        name: 'snet-resolver'
        properties: {
          addressPrefix: resolverSubnetPrefix
          natGateway: {
            id: natGateway.id
          }
          serviceEndpoints: [
            {
              service: 'Microsoft.Sql'
            }
          ]
          delegations: [
            {
              name: 'resolver-delegation'
              properties: {
                serviceName: resolverDelegationServiceName
              }
            }
          ]
        }
      }
      {
        name: 'snet-webapp'
        properties: {
          addressPrefix: webAppSubnetPrefix
          natGateway: {
            id: natGateway.id
          }
          serviceEndpoints: [
            {
              service: 'Microsoft.Sql'
            }
          ]
          delegations: [
            {
              name: 'webapp-delegation'
              properties: {
                serviceName: 'Microsoft.Web/serverFarms'
              }
            }
          ]
        }
      }
    ]
  }
}

resource resolverSubnet 'Microsoft.Network/virtualNetworks/subnets@2024-05-01' existing = {
  parent: vnet
  name: 'snet-resolver'
}

resource webAppSubnet 'Microsoft.Network/virtualNetworks/subnets@2024-05-01' existing = {
  parent: vnet
  name: 'snet-webapp'
}

output vnetId string = vnet.id
output resolverSubnetId string = resolverSubnet.id
output webAppSubnetId string = webAppSubnet.id
