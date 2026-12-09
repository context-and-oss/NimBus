// The Log Analytics workspace NimBus creates when no --monitor-workspace-id is given: the
// destination of the diagnostic settings and of a new workspace-based Application Insights
// component.

param name string
param location string = resourceGroup().location

// 4-730 so an existing workspace's retention can be passed back unchanged; the nb option
// accepts 30-730.
@minValue(4)
@maxValue(730)
param retentionInDays int = 30

// The CLI passes an existing workspace's sku object so a redeployment keeps a commitment tier.
param sku object = {
  name: 'PerGB2018'
}

// Optional daily ingestion cap in GB (for example '0.25' or '0.5' for dev/demo, '1' or higher
// for production, or '-1' for unlimited). Typed as string because Bicep has no float parameter
// type and fractional GB caps are valid in Azure Monitor (minimum 0.023 GB/day on PerGB2018).
// Empty omits workspaceCapping so existing workspaces keep their configured cap and new
// workspaces use the Azure default (unlimited).
@description('Optional daily ingestion cap in GB (e.g. "0.25", "0.5", "1", or "-1" for unlimited). Leave empty to keep the existing or default setting.')
param dailyQuotaGb string = ''

param tags object = {}

var workspaceCappingProperties = empty(dailyQuotaGb) ? {} : {
  workspaceCapping: {
    dailyQuotaGb: json(dailyQuotaGb)
  }
}

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: name
  location: location
  tags: tags
  properties: union({
    sku: sku
    retentionInDays: retentionInDays
    features: {
      // Resource-context access: a reader of a resource (the WebApp reading its Application
      // Insights component) can query that resource's rows without workspace access.
      enableLogAccessUsingOnlyResourcePermissions: true
    }
  }, workspaceCappingProperties)
}

output id string = workspace.id
output name string = workspace.name
