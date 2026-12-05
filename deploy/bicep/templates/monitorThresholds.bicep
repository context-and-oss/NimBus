// Default thresholds of the Azure Monitor platform alerts (production hardening part 2), in
// one place for both entry templates. Override any of them with the monitorAlertThresholds
// parameter ({ name: value }); docs/slos.md explains each and the SLO it guards.

@export()
@description('Default platform alert thresholds. Every key may be overridden through monitorAlertThresholds.')
var defaultMonitorAlertThresholds = {
  // Service Bus
  deadLetteredMessages: 0 // dead-lettered messages on any entity, maximum over 15 minutes
  resolverBacklog: 1000 // active messages on the Resolver topic, average over 15 minutes
  resolverSilentMinutes: 15 // backlog with no deliveries from the Resolver topic for this long: 5, 15, 30 or 60
  serviceBusServerErrors: 10 // server errors in 5 minutes
  serviceBusThrottledRequests: 10 // throttled requests in 5 minutes
  // Cosmos DB
  cosmosThrottledRequests: 100 // requests answered 429 in 15 minutes
  cosmosNormalizedRuPercent: 90 // normalized RU consumption, average over 15 minutes
  // Azure SQL (provisioned)
  sqlDtuPercent: 80 // DTU consumption, average over 15 minutes
  sqlStoragePercent: 85 // storage used, maximum over 15 minutes
  // Resolver storage account
  storageAvailabilityPercent: 99 // availability, average over 15 minutes
  // Management WebApp
  webAppHttp5xx: 10 // HTTP 5xx responses in 5 minutes
  webAppHealthCheckPercent: 100 // healthy instances (health check on /alive), average over 15 minutes
  // NimBus metrics in Application Insights (customMetrics), sums over 15 minutes
  outboxParked: 0
  storeOperationFailed: 10
  publishFailed: 10
  resolverStoreRetry: 100
  circuitBreakerOpened: 0
}
