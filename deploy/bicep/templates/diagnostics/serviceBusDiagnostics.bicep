// Diagnostic setting for the Service Bus namespace (hardening part 1).
// 'audit': operational logs, plus the runtime audit and VNet/IP filtering logs on Premium,
// which Microsoft documents as Premium-only. 'all': every log category. Metrics always.

param namespaceName string

// Log Analytics workspace resource id. Empty means no diagnostic setting.
param workspaceId string

@allowed([
  'audit'
  'all'
])
param level string = 'audit'

param isPremium bool = false

var auditCategories = concat(['OperationalLogs'], isPremium ? ['RuntimeAuditLogs', 'VNetAndIPFilteringLogs'] : [])

resource namespace 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: namespaceName
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(workspaceId)) {
  name: 'nimbus-diagnostics'
  scope: namespace
  properties: {
    workspaceId: workspaceId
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
        category: 'AllMetrics'
        enabled: true
      }
    ]
  }
}
