// Diagnostic setting for the Resolver's storage account blob service (hardening part 1).
// 'audit': writes and deletes. 'all': reads too, which the Functions host does constantly.
// Blob logs always land in the resource-specific StorageBlobLogs table. Category groups are
// not documented for blob services, so the categories are named.

param accountName string

// Log Analytics workspace resource id. Empty means no diagnostic setting.
param workspaceId string

@allowed([
  'audit'
  'all'
])
param level string = 'audit'

var categories = concat(['StorageWrite', 'StorageDelete'], level == 'all' ? ['StorageRead'] : [])

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: accountName
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: account
  name: 'default'
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(workspaceId)) {
  name: 'nimbus-diagnostics'
  scope: blobService
  properties: {
    workspaceId: workspaceId
    logs: map(categories, category => {
      category: category
      enabled: true
    })
    metrics: [
      {
        category: 'Transaction'
        enabled: true
      }
    ]
  }
}
