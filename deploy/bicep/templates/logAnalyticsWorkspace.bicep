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

param tags object = {}

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    sku: sku
    retentionInDays: retentionInDays
    features: {
      // Resource-context access: a reader of a resource (the WebApp reading its Application
      // Insights component) can query that resource's rows without workspace access.
      enableLogAccessUsingOnlyResourcePermissions: true
    }
  }
}

output id string = workspace.id
output name string = workspace.name
