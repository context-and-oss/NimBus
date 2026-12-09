param name string
param location string = resourceGroup().location

// The workspace the component sends its telemetry to. Empty leaves an existing classic
// component as it is. The CLI passes an existing component's own workspace, so telemetry never
// moves between workspaces; Microsoft documents attaching a workspace as permanent.
param workspaceResourceId string = ''

// Optional ingestion sampling percentage (0-100). -1 (default) omits SamplingPercentage so
// existing components keep their current setting and new components use the Azure default (100%).
@description('Optional Application Insights ingestion sampling percentage (0-100). Use -1 to leave unchanged or use the Azure default (100%).')
@minValue(-1)
@maxValue(100)
param samplingPercentage int = -1

var workspaceProperties = empty(workspaceResourceId) ? {} : {
  WorkspaceResourceId: workspaceResourceId
  IngestionMode: 'LogAnalytics'
}

var samplingProperties = samplingPercentage < 0 ? {} : {
  SamplingPercentage: samplingPercentage
}

resource ai 'Microsoft.Insights/components@2020-02-02' = {
  name: name
  location: location
  kind: 'web'
  properties: union({
    Application_Type: 'web'
  }, workspaceProperties, samplingProperties)
}

@secure()
output instrumentationKey string = ai.properties.InstrumentationKey
output appId string = ai.properties.AppId
@secure()
output connectionString string = ai.properties.ConnectionString
output id string = ai.id
