// Azure Monitor platform alerts for the management WebApp (production hardening part 2).
// deploy.webapp.bicep deploys these; the core rules are in monitorAlerts.bicep.

param namePrefix string
param webAppName string
param thresholds object
param actionGroupIds array = []

var webAppId = resourceId('Microsoft.Web/sites', webAppName)

var rules = [
  {
    name: 'webapp-5xx'
    description: 'The management WebApp returned HTTP 5xx responses.'
    severity: 2
    window: 'PT5M'
    frequency: 'PT1M'
    metric: 'Http5xx'
    operator: 'GreaterThan'
    threshold: thresholds.webAppHttp5xx
    aggregation: 'Total'
  }
  {
    // App Service reports the share of instances passing the health check (/alive) in 5-minute grains.
    name: 'webapp-health'
    description: 'Instances of the management WebApp are failing their health check (/alive).'
    severity: 1
    window: 'PT15M'
    frequency: 'PT5M'
    metric: 'HealthCheckStatus'
    operator: 'LessThan'
    threshold: thresholds.webAppHealthCheckPercent
    aggregation: 'Average'
  }
]

resource alerts 'Microsoft.Insights/metricAlerts@2018-03-01' = [for rule in rules: {
  name: '${namePrefix}-${rule.name}'
  location: 'global'
  properties: {
    description: rule.description
    severity: rule.severity
    enabled: true
    scopes: [
      webAppId
    ]
    evaluationFrequency: rule.frequency
    windowSize: rule.window
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: rule.metric
          metricName: rule.metric
          metricNamespace: 'Microsoft.Web/sites'
          operator: rule.operator
          threshold: rule.threshold
          timeAggregation: rule.aggregation
        }
      ]
    }
    autoMitigate: true
    actions: map(actionGroupIds, id => {
      actionGroupId: id
    })
  }
}]
