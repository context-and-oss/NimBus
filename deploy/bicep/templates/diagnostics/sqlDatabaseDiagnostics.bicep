// Diagnostic setting for the provisioned Azure SQL database (hardening part 1).
// 'audit': errors, timeouts, deadlocks and Intelligent Insights, plus the basic metrics.
// 'all': every category. Azure SQL writes to the AzureDiagnostics table; it has no
// resource-specific tables. The 'audit' category group would not turn SQL auditing on, so the
// categories are named.

param serverName string
param databaseName string

// Log Analytics workspace resource id. Empty means no diagnostic setting.
param workspaceId string

@allowed([
  'audit'
  'all'
])
param level string = 'audit'

var auditCategories = [
  'Errors'
  'Timeouts'
  'Deadlocks'
  'SQLInsights'
]

resource server 'Microsoft.Sql/servers@2023-08-01-preview' existing = {
  name: serverName
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01-preview' existing = {
  parent: server
  name: databaseName
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(workspaceId)) {
  name: 'nimbus-diagnostics'
  scope: database
  properties: {
    workspaceId: workspaceId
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
        category: 'Basic'
        enabled: true
      }
    ]
  }
}
