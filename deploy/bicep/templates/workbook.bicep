// The NimBus overview workbook (production hardening part 2): throughput, failure rate,
// latency, backlog, outbox and deferred counters, Resolver writes, Cosmos RU and SQL DTU.
// The workbook body is deploy/workbooks/nimbus-overview.workbook.json; resource ids are
// filled in here, and the store chart that does not apply is dropped.

param name string
param displayName string
param location string = resourceGroup().location
param appInsightsId string
param serviceBusId string
param cosmosAccountId string = ''
param sqlDatabaseId string = ''

var template = json(loadTextContent('../../workbooks/nimbus-overview.workbook.json'))
var items = filter(template.items, item => (item.name != 'cosmos-ru' || !empty(cosmosAccountId)) && (item.name != 'sql-dtu' || !empty(sqlDatabaseId)))
var body = string(union(template, {
  items: items
}))
var serializedData = replace(replace(replace(replace(body, '__APP_INSIGHTS_ID__', appInsightsId), '__SERVICE_BUS_ID__', serviceBusId), '__COSMOS_ACCOUNT_ID__', cosmosAccountId), '__SQL_DATABASE_ID__', sqlDatabaseId)

resource workbook 'Microsoft.Insights/workbooks@2023-06-01' = {
  name: name
  location: location
  kind: 'shared'
  properties: {
    displayName: displayName
    category: 'workbook'
    sourceId: appInsightsId
    serializedData: serializedData
  }
}

output id string = workbook.id
