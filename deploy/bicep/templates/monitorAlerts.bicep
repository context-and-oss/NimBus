// Azure Monitor platform alerts for the resources deploy.core.bicep owns (production
// hardening part 2). These watch the health of the platform for whoever runs it; endpoint
// business outcomes for NimBus users are Spec 053's alert rules in the WebApp. docs/slos.md
// lists every rule, its default threshold and the SLO it guards.

// Prefix of every rule name: nimbus-{solutionId}-{environment}[-postfix].
param namePrefix string

param serviceBusNamespaceName string
// The Resolver's topic (and subscription) name: Constants.ResolverId.
param resolverEntityName string
param cosmosAccountName string = ''
param sqlServerName string = ''
param sqlDatabaseName string = ''
param storageAccountName string
param appInsightsName string

// Thresholds: defaultMonitorAlertThresholds merged with the operator's overrides.
param thresholds object

// Action groups notified by every rule. Empty creates the rules without actions.
param actionGroupIds array = []

var actions = map(actionGroupIds, id => {
  actionGroupId: id
})

var serviceBusId = resourceId('Microsoft.ServiceBus/namespaces', serviceBusNamespaceName)
var storageId = resourceId('Microsoft.Storage/storageAccounts', storageAccountName)
var appInsightsId = resourceId('Microsoft.Insights/components', appInsightsName)

var silentWindows = {
  '5': 'PT5M'
  '15': 'PT15M'
  '30': 'PT30M'
  '60': 'PT1H'
}
var silentWindow = silentWindows[?string(thresholds.resolverSilentMinutes)] ?? fail('monitorAlertThresholds.resolverSilentMinutes must be 5, 15, 30 or 60.')

func criterion(name string, metric string, namespace string, operator string, threshold int, aggregation string, dimensions array) object => {
  criterionType: 'StaticThresholdCriterion'
  name: name
  metricName: metric
  metricNamespace: namespace
  operator: operator
  threshold: threshold
  timeAggregation: aggregation
  dimensions: dimensions
}

var resolverEntity = [
  {
    name: 'EntityName'
    operator: 'Include'
    values: [
      resolverEntityName
    ]
  }
]

var serviceBusRules = [
  {
    name: 'servicebus-deadlettered'
    description: 'Messages were dead-lettered on a Service Bus entity. Inspect them in the WebApp and resubmit or skip.'
    severity: 2
    scope: serviceBusId
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('deadlettered', 'DeadletteredMessages', 'Microsoft.ServiceBus/namespaces', 'GreaterThan', thresholds.deadLetteredMessages, 'Maximum', [
        {
          name: 'EntityName'
          operator: 'Include'
          values: [
            '*'
          ]
        }
      ])
    ]
  }
  {
    name: 'resolver-backlog'
    description: 'The Resolver topic holds more active messages than the backlog threshold: the Resolver is falling behind.'
    severity: 2
    scope: serviceBusId
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('backlog', 'ActiveMessages', 'Microsoft.ServiceBus/namespaces', 'GreaterThan', thresholds.resolverBacklog, 'Average', resolverEntity)
    ]
  }
  {
    // The Resolver has no HTTP health endpoint. It is silent when its topic holds messages but
    // delivers none for the whole window: stopped, crashed, not scaling, or locked out.
    name: 'resolver-silent'
    description: 'The Resolver topic has a backlog but delivered no message in the window: the Resolver is not processing.'
    severity: 1
    scope: serviceBusId
    window: silentWindow
    frequency: 'PT5M'
    criteria: [
      criterion('backlog', 'ActiveMessages', 'Microsoft.ServiceBus/namespaces', 'GreaterThan', 0, 'Minimum', resolverEntity)
      criterion('deliveries', 'OutgoingMessages', 'Microsoft.ServiceBus/namespaces', 'LessThanOrEqual', 0, 'Total', resolverEntity)
    ]
  }
  {
    name: 'servicebus-server-errors'
    description: 'Service Bus returned server errors.'
    severity: 2
    scope: serviceBusId
    window: 'PT5M'
    frequency: 'PT1M'
    criteria: [
      criterion('serverErrors', 'ServerErrors', 'Microsoft.ServiceBus/namespaces', 'GreaterThan', thresholds.serviceBusServerErrors, 'Total', [])
    ]
  }
  {
    name: 'servicebus-throttled'
    description: 'Service Bus throttled requests. Consider more messaging units (Premium) or fewer concurrent sessions.'
    severity: 3
    scope: serviceBusId
    window: 'PT5M'
    frequency: 'PT1M'
    criteria: [
      criterion('throttled', 'ThrottledRequests', 'Microsoft.ServiceBus/namespaces', 'GreaterThan', thresholds.serviceBusThrottledRequests, 'Total', [])
    ]
  }
]

var cosmosRules = empty(cosmosAccountName) ? [] : [
  {
    name: 'cosmos-throttled'
    description: 'Cosmos DB answered requests with 429 (rate limited). The Resolver reschedules them, but a sustained rate needs more RU.'
    severity: 2
    scope: resourceId('Microsoft.DocumentDB/databaseAccounts', cosmosAccountName)
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('throttled', 'TotalRequests', 'Microsoft.DocumentDB/databaseAccounts', 'GreaterThan', thresholds.cosmosThrottledRequests, 'Count', [
        {
          name: 'StatusCode'
          operator: 'Include'
          values: [
            '429'
          ]
        }
      ])
    ]
  }
  {
    name: 'cosmos-ru'
    description: 'Cosmos DB normalized RU consumption stayed high: requests will start to be rate limited.'
    severity: 2
    scope: resourceId('Microsoft.DocumentDB/databaseAccounts', cosmosAccountName)
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('normalizedRu', 'NormalizedRUConsumption', 'Microsoft.DocumentDB/databaseAccounts', 'GreaterThan', thresholds.cosmosNormalizedRuPercent, 'Average', [])
    ]
  }
]

var sqlRules = empty(sqlServerName) ? [] : [
  {
    name: 'sql-dtu'
    description: 'The SQL database used most of its DTUs for 15 minutes.'
    severity: 2
    scope: resourceId('Microsoft.Sql/servers/databases', sqlServerName, sqlDatabaseName)
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('dtu', 'dtu_consumption_percent', 'Microsoft.Sql/servers/databases', 'GreaterThan', thresholds.sqlDtuPercent, 'Average', [])
    ]
  }
  {
    name: 'sql-storage'
    description: 'The SQL database is running out of storage. Set retention periods (docs/storage-providers.md) or move to a larger tier.'
    severity: 1
    scope: resourceId('Microsoft.Sql/servers/databases', sqlServerName, sqlDatabaseName)
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('storage', 'storage_percent', 'Microsoft.Sql/servers/databases', 'GreaterThan', thresholds.sqlStoragePercent, 'Maximum', [])
    ]
  }
]

var storageRules = [
  {
    name: 'storage-availability'
    description: 'The Resolver storage account answered with reduced availability; the Functions host depends on it.'
    severity: 1
    scope: storageId
    window: 'PT15M'
    frequency: 'PT5M'
    criteria: [
      criterion('availability', 'Availability', 'Microsoft.Storage/storageAccounts', 'LessThan', thresholds.storageAvailabilityPercent, 'Average', [])
    ]
  }
]

var metricRules = concat(serviceBusRules, cosmosRules, sqlRules, storageRules)

resource metricAlerts 'Microsoft.Insights/metricAlerts@2018-03-01' = [for rule in metricRules: {
  name: '${namePrefix}-${rule.name}'
  location: 'global'
  properties: {
    description: rule.description
    severity: rule.severity
    enabled: true
    scopes: [
      rule.scope
    ]
    evaluationFrequency: rule.frequency
    windowSize: rule.window
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: rule.criteria
    }
    autoMitigate: true
    actions: actions
  }
}]

// Log alerts on the NimBus OpenTelemetry metrics (NimBusMeters) that the Azure Monitor exporter
// writes to customMetrics. Counters arrive as per-interval sums in valueSum. The rules see the
// apps that export to this component: the Resolver and the WebApp always, endpoints only when
// they use the same connection string.
var logRules = [
  {
    name: 'outbox-parked'
    description: 'The transactional outbox parked messages it could not dispatch. Each needs an operator.'
    severity: 2
    metric: 'nimbus.outbox.parked'
    filter: ''
    threshold: thresholds.outboxParked
  }
  {
    name: 'store-failures'
    description: 'Message store operations are failing.'
    severity: 2
    metric: 'nimbus.store.operation.failed'
    filter: ''
    threshold: thresholds.storeOperationFailed
  }
  {
    name: 'publish-failures'
    description: 'Publishing to Service Bus is failing.'
    severity: 2
    metric: 'nimbus.message.publish.failed'
    filter: ''
    threshold: thresholds.publishFailed
  }
  {
    name: 'resolver-store-retries'
    description: 'The Resolver is rescheduling or dead-lettering messages because the store pushes back (usually throttling).'
    severity: 3
    metric: 'nimbus.resolver.store_retry'
    filter: ''
    threshold: thresholds.resolverStoreRetry
  }
  {
    name: 'circuit-breaker-opened'
    description: 'An endpoint circuit breaker opened: its receivers are paused.'
    severity: 2
    metric: 'nimbus.circuit_breaker.transitions_total'
    filter: '| where tostring(customDimensions[\'nimbus.circuit_breaker.to\']) == \'Open\'\n'
    threshold: thresholds.circuitBreakerOpened
  }
]

resource logAlerts 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [for rule in logRules: {
  name: '${namePrefix}-${rule.name}'
  location: resourceGroup().location
  properties: {
    description: rule.description
    severity: rule.severity
    enabled: true
    scopes: [
      appInsightsId
    ]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      allOf: [
        {
          query: 'customMetrics\n| where name == \'${rule.metric}\'\n${rule.filter}| extend Endpoint = tostring(customDimensions[\'nimbus.endpoint\'])\n| summarize Total = sum(valueSum) by Endpoint'
          timeAggregation: 'Total'
          metricMeasureColumn: 'Total'
          dimensions: [
            {
              name: 'Endpoint'
              operator: 'Include'
              values: [
                '*'
              ]
            }
          ]
          operator: 'GreaterThan'
          threshold: rule.threshold
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: actionGroupIds
    }
  }
}]

output metricAlertCount int = length(metricRules)
output logAlertCount int = length(logRules)
