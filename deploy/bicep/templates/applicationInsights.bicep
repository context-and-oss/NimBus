param name string
param location string = resourceGroup().location

// The workspace the component sends its telemetry to. Empty leaves an existing classic
// component as it is. The CLI passes an existing component's own workspace, so telemetry never
// moves between workspaces; Microsoft documents attaching a workspace as permanent.
param workspaceResourceId string = ''

var workspaceProperties = empty(workspaceResourceId) ? {} : {
  WorkspaceResourceId: workspaceResourceId
  IngestionMode: 'LogAnalytics'
}

resource ai 'Microsoft.Insights/components@2020-02-02' = {
  name: name
  location: location
  kind: 'web'
  properties: union({
    Application_Type: 'web'
  }, workspaceProperties)
}

@secure()
output instrumentationKey string = ai.properties.InstrumentationKey
output appId string = ai.properties.AppId
@secure()
output connectionString string = ai.properties.ConnectionString
output id string = ai.id
