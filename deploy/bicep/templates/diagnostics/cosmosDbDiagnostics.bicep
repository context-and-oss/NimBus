// Diagnostic setting for the Cosmos DB account (hardening part 1).
// 'audit': control-plane requests and partition key RU consumption. 'all': every category,
// including data-plane requests, which log one row per request and on a busy account can cost
// more than the database itself.

param accountName string

// Log Analytics workspace resource id. Empty means no diagnostic setting.
param workspaceId string

@allowed([
  'audit'
  'all'
])
param level string = 'audit'

var auditCategories = [
  'ControlPlaneRequests'
  'PartitionKeyRUConsumption'
]

resource account 'Microsoft.DocumentDB/databaseAccounts@2022-05-15' existing = {
  name: accountName
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(workspaceId)) {
  name: 'nimbus-diagnostics'
  scope: account
  properties: {
    workspaceId: workspaceId
    // Resource-specific CDB* tables, as Microsoft recommends for the API for NoSQL.
    logAnalyticsDestinationType: 'Dedicated'
    logs: level == 'all'
      ? [
          {
            categoryGroup: 'allLogs'
            enabled: true
          }
        ]
      : map(auditCategories, category => {
          category: category
          enabled: true
        })
    metrics: [
      {
        category: 'Requests'
        enabled: true
      }
    ]
  }
}
