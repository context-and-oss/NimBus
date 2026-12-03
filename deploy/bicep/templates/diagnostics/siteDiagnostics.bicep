// Diagnostic setting for the management WebApp or the Resolver function app (hardening part 1).
// App Service logs always land in resource-specific tables. Category groups are not documented
// for Microsoft.Web/sites, so the categories are named.
//  - webapp (Windows): HTTP and application logs and the App Service audit log; 'all' adds the
//    IP restriction audit log. Console and platform logs are Linux-only on App Service.
//  - functionapp: FunctionAppLogs at both levels. No metrics: Microsoft documents that site
//    metrics are unavailable for Linux consumption-style function apps, and the Resolver's
//    metrics stay available in Azure Monitor without the setting.

param siteName string

@allowed([
  'webapp'
  'functionapp'
])
param kind string

// Log Analytics workspace resource id. Empty means no diagnostic setting.
param workspaceId string

@allowed([
  'audit'
  'all'
])
param level string = 'audit'

var webAppCategories = concat([
  'AppServiceHTTPLogs'
  'AppServiceAppLogs'
  'AppServiceAuditLogs'
], level == 'all' ? ['AppServiceIPSecAuditLogs'] : [])

var categories = kind == 'functionapp' ? ['FunctionAppLogs'] : webAppCategories

resource site 'Microsoft.Web/sites@2024-11-01' existing = {
  name: siteName
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(workspaceId)) {
  name: 'nimbus-diagnostics'
  scope: site
  properties: {
    workspaceId: workspaceId
    logs: map(categories, category => {
      category: category
      enabled: true
    })
    metrics: kind == 'functionapp' ? [] : [
      {
        category: 'AllMetrics'
        enabled: true
      }
    ]
  }
}
