// The Key Vault NimBus creates for its deployment secrets (production hardening part 3):
// RBAC authorization, soft delete and purge protection. With public access off, the firewall
// denies everything except trusted Azure services, and the apps reach the vault through its
// private endpoint. Purge protection cannot be turned off again, and a deleted vault keeps its
// name for the retention period: recover it (az keyvault recover) to redeploy with that name.

param name string
param location string = resourceGroup().location

@allowed([
  'Enabled'
  'Disabled'
])
param publicNetworkAccess string = 'Enabled'

param tags object = {}

var isLocked = publicNetworkAccess == 'Disabled'

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
    enablePurgeProtection: true
    publicNetworkAccess: publicNetworkAccess
    networkAcls: {
      bypass: 'AzureServices'
      defaultAction: isLocked ? 'Deny' : 'Allow'
    }
  }
}

output id string = vault.id
output name string = vault.name
