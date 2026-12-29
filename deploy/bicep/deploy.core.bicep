import { defaultMonitorAlertThresholds } from 'templates/monitorThresholds.bicep'

param solutionId string
param environment string = 'dev'

// Value of the WebApp's Environment app setting, when it differs from the environment in the
// resource names. The alert default and the development diagnostics follow it; names and the
// plan size do not. Empty means environment. Pass the same value to deploy.webapp.bicep on every
// deployment: neither template remembers it.
@maxLength(64)
param environmentSetting string = ''

// Region for new resources. Defaults to the resource group's region; existing resources
// keep theirs through the per-resource overrides below.
param locationParam string = resourceGroup().location
param resolverId string

// Deprecated and ignored. It used to seed the Elastic Premium content share name, which
// then changed on every deployment and left the Resolver on a new, empty share. Still
// accepted so existing parameter files and pipelines keep deploying.
@description('Deprecated and ignored. The Elastic Premium content share name is now stable.')
#disable-next-line no-unused-params
param uniqueDeploy string = ''

// The Resolver's current WEBSITE_CONTENTSHARE on Elastic Premium. The CLI passes it for an
// existing Resolver so a redeployment keeps the share its code lives on. Empty means a new
// deployment, which gets a stable name derived from the resource group and app.
param existingResolverContentShare string = ''

// Per-resource location overrides. Empty means "use the global locationParam".
// The CLI populates these when it finds an existing resource in the resource
// group so we never try to move a resource into a different region — Azure
// refuses to recreate a named resource in a new location.
param serviceBusLocation string = ''
param appInsightsLocation string = ''
param cosmosLocation string = ''
param sqlLocation string = ''
param funcStorageLocation string = ''
param managementAppServicePlanLocation string = ''
param coreAppServicePlanLocation string = ''
param resolverFunctionAppLocation string = ''
param logAnalyticsLocation string = ''
param keyVaultLocation string = ''

// Storage provider selection. 'cosmos' (default, backwards-compatible) provisions a
// Cosmos DB account. 'sqlserver' skips Cosmos and may optionally provision Azure SQL
// when sqlMode is 'provision'; 'external' expects a customer-supplied sqlConnectionString.
@allowed([
  'cosmos'
  'sqlserver'
])
param storageProvider string = 'cosmos'

// Enables provisioning of the optional failure-classification Cosmos container.
// The WebApp feature remains disabled unless its application configuration is
// also enabled and valid.
param integrationIntelligenceEnabled bool = false

@allowed([
  'provision'
  'external'
])
param sqlMode string = 'provision'

// Deploy the Azure SQL database resource. Set to false for an existing database so an
// incremental deployment leaves its SKU and non-SKU settings untouched. Raw Bicep users
// who pass nothing keep creating the database as S0.
param deploySqlDatabase bool = true

// Azure SQL database SKU when creating the database. Default S0.
@allowed([
  'Basic'
  'S0'
  'S1'
  'S2'
  'S3'
  'S4'
])
param sqlDatabaseSku string = 'S0'

// The SQL admin login and password: used only while the server accepts SQL logins. A server
// created by nb has an Entra administrator and SQL authentication off, and needs neither.
param sqlAdminLogin string = ''
@secure()
param sqlAdminPassword string = ''

// How the apps sign in to a provisioned server.
// 'managed-identity' needs a contained database user per app, which only the nb CLI creates
// (docs/deployment.md has the T-SQL for other tooling), so raw Bicep defaults to 'password'.
@allowed([
  'password'
  'managed-identity'
])
param sqlAppAuth string = 'password'

// The server's Entra administrator: object id, display login, principal type (User, Group or
// Application) and tenant. Empty declares no administrators block.
param sqlEntraAdminObjectId string = ''
param sqlEntraAdminLogin string = ''
param sqlEntraAdminPrincipalType string = ''
param sqlEntraAdminTenantId string = ''

// Entra authentication only (no SQL logins). Applies at server creation; an existing server is
// switched with 'az sql server ad-only-auth enable'. Ignored without an Entra administrator.
param sqlEntraOnly bool = false

// External SQL connection string (sqlMode == 'external'), set as the Resolver's SqlConnection.
// Ignored otherwise: a provisioned server's connection string is built below.
@secure()
param sqlConnectionString string = ''

// Optional override for the SQL server name. Azure SQL server names are globally
// unique across all of Azure and are held in the DNS namespace for 24-72 hours
// after a delete, so users sometimes need to pick a fresh name to redeploy.
// Empty means "use the default sql-{solutionId}-{environment}".
param sqlServerName string = ''

// Resolver Function App hosting plan. 'FlexConsumption' (default, FC1, Linux)
// scales to zero and is significantly cheaper. 'ElasticPremium' (EP1, Windows)
// remains available for workloads that need it. The CLI pins the plan type of an
// existing deployment because Azure cannot convert between the two in place.
@allowed([
  'ElasticPremium'
  'FlexConsumption'
])
param resolverPlan string = 'FlexConsumption'

// SKU for the management App Service Plan hosting the WebApp. Empty means
// "environment default": B1 when environment is dev/development, S1 otherwise.
// environmentSetting does not change it.
param managementPlanSku string = ''

// Resolver Service Bus session concurrency per instance. Applied as a
// template-owned host override (AzureFunctionsJobHost__...), so it takes
// precedence over host.json. The Resolver is bounded by its Cosmos RU budget,
// not by the bus; 200 sessions per instance produced a 429 storm in production.
@minValue(1)
@maxValue(200)
param resolverMaxConcurrentSessions int = 16

// Elastic Premium per-app scale ceiling (siteConfig.functionAppScaleLimit).
// 0 means no per-app cap (today's behaviour) and is written explicitly, so a cap
// applied by an earlier deployment is cleared rather than left in place. The EP
// plan template allows at most 10 workers (maximumElasticWorkerCount), so 10 is
// the useful maximum.
@minValue(0)
@maxValue(10)
param resolverMaxInstances int = 0

// Flex Consumption maximumInstanceCount (platform range 1-1000; template default
// 100). Kept separate from the Elastic Premium parameter above because 0 has no
// "no cap" meaning on Flex.
@minValue(1)
@maxValue(1000)
param resolverFlexMaximumInstanceCount int = 100

// Flex Consumption always-ready instances for the Resolver's Service Bus trigger. 0 (default)
// keeps scale-to-zero, so the first message after an idle period waits for a cold start; each
// always-ready instance is billed while idle. Ignored on Elastic Premium, whose plan keeps at
// least one instance warm. resolverFlexMaximumInstanceCount caps on-demand instances only, so
// always-ready instances come on top of it and count against the regional core quota.
@minValue(0)
@maxValue(1000)
param resolverAlwaysReady int = 0

//##############################################
// Private networking. 'public' deploys what NimBus always deployed.
//##############################################

@allowed([
  'public'
  'private'
])
param networkMode string = 'public'

// With networkMode 'private': add private endpoints, DNS and VNet integration but keep
// every public path open (the private-transition state). Existing
// deployments pass through this state so nothing is locked before the apps reach it
// privately.
param allowPublicAccess bool = false

// Customer-owned subnets. Private endpoints take their addresses from the first; the
// resolver's outbound traffic uses the second (Flex: delegated to
// Microsoft.App/environments; Elastic Premium: Microsoft.Web/serverFarms).
param privateEndpointSubnetId string = ''
param resolverSubnetId string = ''

// The WebApp's integration subnet (delegated to Microsoft.Web/serverFarms). Read here only by a
// provisioned SQL server in public mode, which admits this subnet and resolverSubnetId through
// virtual network rules; both need the Microsoft.Sql service endpoint.
param managementSubnetId string = ''

// Region of the private-endpoint subnet's virtual network. Empty means locationParam.
param privateEndpointLocation string = ''

// 'create': NimBus creates the privatelink zones and links them to
// privateDnsLinkVnetIds. 'existing': the zones live in the resource group given by
// privateDnsZoneScope. 'external': no zone groups; customer policy or DNS writes records.
@allowed([
  ''
  'create'
  'existing'
  'external'
])
param privateDnsMode string = ''
param privateDnsZoneScope string = ''
param privateDnsLinkVnetIds array = []

// Service Bus tier. Empty means Standard in public mode and Premium in private mode;
// the CLI passes the existing namespace's tier so a Premium namespace is never sent
// Standard. Premium is required for private endpoints.
@allowed([
  ''
  'Standard'
  'Premium'
])
param serviceBusSku string = ''

@allowed([
  1
  2
  4
  8
  16
])
param serviceBusCapacity int = 1

// Override for the namespace name, e.g. a new Premium namespace next to the Standard
// one it replaces. Empty means sb-{solutionId}-{environment}.
param serviceBusNamespaceName string = ''

// Legacy pipeline compatibility: appended as '-<postfix>' to the names the legacy templates
// postfixed (Service Bus, Cosmos DB, SQL server, Resolver, WebApp) so a deployment matches
// existing resources. App Insights, the App Service plans and the function storage account
// were never postfixed and stay as they are. Must match the value passed to deploy.webapp.bicep.
@description('Legacy resource-name postfix. Lowercase letters and digits; empty means none.')
param resourceNamePostfix string = ''

// Override for the Resolver's storage account, e.g. the existing legacy msgstore account.
// Empty means st{solutionId}{environment}func. The CLI passes the existing account's SKU and
// kind so a redeployment does not change them.
param funcStorageAccountName string = ''
param funcStorageSkuName string = 'Standard_LRS'
param funcStorageKind string = 'StorageV2'
// The reused account's networkAcls, kept on redeploy. Empty for an account NimBus creates.
param funcStorageNetworkAcls object = {}

// Endpoint alert mail: the Resolver mails the subscribers on an endpoint's Alerts tab over
// SMTP (Azure Communication Services, Microsoft 365, a SendGrid relay). Off unless both
// alertMailSmtpHost and alertMailFrom are set. The Resolver's app settings are replaced on
// every deploy, so pass these on every deploy; settings added by hand are removed.
param alertMailSmtpHost string = ''
@minValue(1)
@maxValue(65535)
param alertMailSmtpPort int = 587
param alertMailSmtpUseSsl bool = true
param alertMailSmtpUsername string = ''
@secure()
param alertMailSmtpPassword string = ''
param alertMailFrom string = ''
// The management WebApp's public URL, linked from each mail. Empty means the default
// https://webapp-{solutionId}-{environment}-management.azurewebsites.net.
param alertMailWebAppUrl string = ''
// Whether Resolver endpoint alert mails include the (truncated, unmasked) error text.
// Empty leaves the setting out so the Resolver's default applies.
@allowed([
  ''
  'true'
  'false'
])
param alertMailIncludeErrorText string = ''

// Endpoint alert webhooks: the Resolver posts a signed request to the webhook subscriptions
// on an endpoint's Alerts tab. Off unless alertWebhookSigningKey is set (at least 32
// characters). deploy.webapp.bicep takes the same key, so the WebApp can show a subscription
// its signing secret. Like alert mail, pass these on every deploy.
@secure()
param alertWebhookSigningKey string = ''
// URL prefixes whose webhook requests also carry a bearer token for the Resolver's managed
// identity: [{ urlPrefix: 'https://my-agent.example.com/api/', audience: 'https://azuresre.dev' }].
// The identity still needs a role at the receiver; this template assigns none.
param alertWebhookBearerTokens array = []

//##############################################
// Azure Monitor (production hardening part 1)
//##############################################

// How much each resource sends to the Log Analytics workspace through its diagnostic setting.
// 'audit' (default): audit and operational logs plus metrics. 'all': every log category,
// including Cosmos DB data-plane requests, which on a busy account can cost more than the
// database itself. 'off': no diagnostic settings are created (existing ones are not deleted).
@allowed([
  'off'
  'audit'
  'all'
])
param monitorDiagnostics string = 'audit'

// Retention of the workspace NimBus creates. The CLI passes an existing workspace's retention
// when the option is not given, so a redeployment never shortens it.
@minValue(4)
@maxValue(730)
param monitorRetentionDays int = 30

// Optional daily ingestion cap in GB for the Log Analytics workspace NimBus creates (for
// example '0.25' or '0.5' for dev/demo, '1' or higher for production, or '-1' for unlimited).
// Empty (default) omits workspaceCapping so existing workspaces keep their configured cap and
// new workspaces use the Azure default (unlimited).
@description('Optional daily ingestion cap in GB for the Log Analytics workspace NimBus creates (e.g. "0.25", "0.5", "1", or "-1" for unlimited). Leave empty to keep the existing or default setting.')
param monitorDailyQuotaGb string = ''

// Optional ingestion sampling percentage (0-100) for Application Insights. -1 (default) leaves
// SamplingPercentage unset so existing components keep their current setting and new components
// use the Azure default (100%).
@description('Optional Application Insights ingestion sampling percentage (0-100). Use -1 to leave unchanged or use the Azure default (100%).')
@minValue(-1)
@maxValue(100)
param monitorSamplingPercentage int = -1

// An existing Log Analytics workspace (resource id) to use instead of creating
// log-{solutionId}-{environment}. NimBus then creates no workspace.
param monitorWorkspaceId string = ''

// The sku object of the existing NimBus workspace, passed by the CLI so a redeployment keeps a
// commitment tier.
param logAnalyticsSku object = {
  name: 'PerGB2018'
}

// True when the Application Insights component already exists (the CLI passes this from its
// resource discovery), with the workspace it already uses. An existing component keeps its
// workspace, empty for a classic component, so telemetry never moves: attaching a workspace
// cannot be undone. A new component uses the NimBus workspace.
param appInsightsExists bool = false
param appInsightsWorkspaceId string = ''

// Platform alerts (production hardening part 2). 'on' creates the Azure Monitor alert rules;
// empty means on unless environmentSetting is dev or development. Rules notify
// monitorActionGroupId, or a simple action group that mails monitorAlertEmail; with neither
// they fire without notifying anyone. Thresholds default to defaultMonitorAlertThresholds
// (templates/monitorThresholds.bicep, documented in docs/slos.md); monitorAlertThresholds
// overrides any of them by name. Pass the same values to both templates.
@allowed([
  ''
  'on'
  'off'
])
param monitorAlerts string = ''
param monitorActionGroupId string = ''
param monitorAlertEmail string = ''
param monitorAlertThresholds object = {}

//##############################################
// Key Vault for deployment secrets (production hardening part 3)
//##############################################

// 'create' (default): NimBus creates kv-{solutionId}-{environment}, writes the secrets it is
// given (SQL connection string, SMTP password, webhook signing key) into it on every
// deployment, and the Resolver's app settings become Key Vault references. 'none' keeps the
// secrets as plain app settings. keyVaultId names a vault of your own instead and wins over
// keyVault. Pass the same values to deploy.webapp.bicep, which uses the same vault.
@allowed([
  'create'
  'none'
])
param keyVault string = 'create'
param keyVaultId string = ''

//##############################################
// Define names Azure resource names
//##############################################
var location = locationParam

// Resolve a per-resource location, falling back to the global locationParam.
// The resolver Function App MUST live in the same region as its App Service
// Plan (Azure rejects cross-region plan-to-app references with a NotFound
// error on the serverFarm). So its fallback is the core plan's location, not
// the global default.
var effectiveServiceBusLocation = empty(serviceBusLocation) ? location : serviceBusLocation
var effectiveAppInsightsLocation = empty(appInsightsLocation) ? location : appInsightsLocation
var effectiveCosmosLocation = empty(cosmosLocation) ? location : cosmosLocation
var effectiveSqlLocation = empty(sqlLocation) ? location : sqlLocation
var effectiveFuncStorageLocation = empty(funcStorageLocation) ? location : funcStorageLocation
var effectiveManagementAppServicePlanLocation = empty(managementAppServicePlanLocation) ? location : managementAppServicePlanLocation
var effectiveCoreAppServicePlanLocation = empty(coreAppServicePlanLocation) ? location : coreAppServicePlanLocation
var effectiveResolverFunctionAppLocation = empty(resolverFunctionAppLocation) ? effectiveCoreAppServicePlanLocation : resolverFunctionAppLocation

// Postfixed names follow the legacy layout; see resourceNamePostfix above.
var nameSuffix = empty(resourceNamePostfix) ? '' : '-${toLower(resourceNamePostfix)}'

var sbNamespace = empty(serviceBusNamespaceName) ? 'sb-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}' : serviceBusNamespaceName

var managementAppServicePlanName = 'asp-${toLower(solutionId)}-${toLower(environment)}-management'

var coreAppServicePlanName = 'asp-${toLower(solutionId)}-${toLower(environment)}-core'

var cosmosAccountName = 'cosmos-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'

var cosmosDbName = 'MessageDatabase'

var defaultSqlServerName = 'sql-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
var effectiveSqlServerName = empty(sqlServerName) ? defaultSqlServerName : sqlServerName

var sqlDbName = 'MessageDatabase'

var resolverFunctionAppName = 'func-${toLower(solutionId)}-${toLower(environment)}-resolver${nameSuffix}'

var effectiveFuncStorageAccountName = empty(funcStorageAccountName) ? 'st${toLower(solutionId)}${toLower(environment)}func' : funcStorageAccountName

var appInsightsName = 'ai-${toLower(solutionId)}-${toLower(environment)}-global-tracelog'

var logAnalyticsWorkspaceName = 'log-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
var createsWorkspace = empty(monitorWorkspaceId)
var effectiveLogAnalyticsLocation = empty(logAnalyticsLocation) ? location : logAnalyticsLocation
var effectiveWorkspaceId = createsWorkspace ? logAnalyticsWorkspace!.outputs.id : monitorWorkspaceId
var componentWorkspaceId = appInsightsExists ? appInsightsWorkspaceId : effectiveWorkspaceId
var diagnosticsWorkspaceId = monitorDiagnostics == 'off' ? '' : effectiveWorkspaceId
var diagnosticsLevel = monitorDiagnostics == 'all' ? 'all' : 'audit'

var usesCustomerVault = !empty(keyVaultId)
var createsVault = !usesCustomerVault && keyVault == 'create'
var usesKeyVault = usesCustomerVault || createsVault
var keyVaultIdSegments = split(keyVaultId, '/')
var keyVaultName = usesCustomerVault ? last(keyVaultIdSegments) : 'kv-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
// Ternaries, not &&: ARM evaluates only the taken branch, so a short id is never indexed.
var keyVaultSubscriptionId = usesCustomerVault ? keyVaultIdSegments[2] : subscription().subscriptionId
var keyVaultResourceGroup = usesCustomerVault ? keyVaultIdSegments[4] : resourceGroup().name
var effectiveKeyVaultLocation = empty(keyVaultLocation) ? location : keyVaultLocation

// Evaluated in the Key Vault module name, so invalid input fails at template validation.
var keyVaultValidation = usesCustomerVault
  ? (length(keyVaultIdSegments) != 9
      ? fail('keyVaultId must be a Key Vault resource id: /subscriptions/<id>/resourceGroups/<name>/providers/Microsoft.KeyVault/vaults/<name>.')
      : toLower('${keyVaultIdSegments[6]}/${keyVaultIdSegments[7]}') != 'microsoft.keyvault/vaults'
          ? fail('keyVaultId must be a Key Vault resource id: /subscriptions/<id>/resourceGroups/<name>/providers/Microsoft.KeyVault/vaults/<name>.')
          : '')
  : createsVault && length(keyVaultName) > 24
      ? fail('The Key Vault name ${keyVaultName} is longer than 24 characters. Shorten solutionId or environment, or pass keyVaultId.')
      : ''

var alertsEnabled = monitorAlerts == 'on' || (empty(monitorAlerts) && !isDevelopmentEnvironment)
var alertNamePrefix = 'nimbus-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
var actionGroupName = 'ag-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
var unknownThresholds = filter(objectKeys(monitorAlertThresholds), key => !contains(defaultMonitorAlertThresholds, key))
var alertThresholds = empty(unknownThresholds)
  ? union(defaultMonitorAlertThresholds, monitorAlertThresholds)
  : fail('Unknown monitorAlertThresholds key(s): ${join(unknownThresholds, ', ')}. See templates/monitorThresholds.bicep.')
var alertActionGroupIds = !empty(monitorActionGroupId)
  ? [monitorActionGroupId]
  : empty(monitorAlertEmail) ? [] : [resourceId('Microsoft.Insights/actionGroups', actionGroupName)]

var effectiveEnvironmentSetting = empty(trim(environmentSetting)) ? environment : trim(environmentSetting)
var isDevelopmentEnvironment = contains([
  'dev'
  'development'
], toLower(effectiveEnvironmentSetting))

// The plan size follows the name, so the setting never resizes an existing plan.
var isDevelopmentName = contains([
  'dev'
  'development'
], toLower(environment))

var effectiveManagementPlanSku = empty(managementPlanSku)
  ? (isDevelopmentName ? 'B1' : 'S1')
  : managementPlanSku

//##############################################
// Private networking: network state, DNS zones, validation
//##############################################

// public, private-transition (endpoints and VNet integration, public still open) or
// private (public access off everywhere).
var isPrivate = networkMode == 'private'
var publicAccess = isPrivate && !allowPublicAccess ? 'Disabled' : 'Enabled'
var effectiveServiceBusSku = serviceBusSku == 'Premium' || (empty(serviceBusSku) && isPrivate) ? 'Premium' : 'Standard'
var effectivePrivateEndpointLocation = empty(privateEndpointLocation) ? location : privateEndpointLocation

// Every network resource NimBus creates carries this tag; the rollback cleanup deletes
// only resources that do.
var networkTags = {
  'nimbus-deployment': '${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
}

var dnsZonePrefix = privateDnsMode == 'create'
  ? '${resourceGroup().id}/providers/Microsoft.Network/privateDnsZones/'
  : '${privateDnsZoneScope}/providers/Microsoft.Network/privateDnsZones/'
var registersDns = isPrivate && privateDnsMode != 'external'
var dnsZoneNames = {
  serviceBus: 'privatelink.servicebus.windows.net'
  cosmos: 'privatelink.documents.azure.com'
  sql: 'privatelink${az.environment().suffixes.sqlServerHostname}'
  blob: 'privatelink.blob.${az.environment().suffixes.storage}'
  queue: 'privatelink.queue.${az.environment().suffixes.storage}'
  table: 'privatelink.table.${az.environment().suffixes.storage}'
  file: 'privatelink.file.${az.environment().suffixes.storage}'
  sites: 'privatelink.azurewebsites.net'
  #disable-next-line no-hardcoded-env-urls
  keyVault: 'privatelink.vaultcore.azure.net'
}

// Zones this deployment's endpoints need; the WebApp template reuses the sites zone.
var requiredDnsZoneNames = concat(
  [
    dnsZoneNames.serviceBus
    dnsZoneNames.blob
    dnsZoneNames.queue
    dnsZoneNames.table
    dnsZoneNames.sites
  ],
  storageProvider == 'cosmos' ? [dnsZoneNames.cosmos] : [],
  storageProvider == 'sqlserver' && sqlMode == 'provision' ? [dnsZoneNames.sql] : [],
  resolverPlan == 'ElasticPremium' ? [dnsZoneNames.file] : [],
  createsVault ? [dnsZoneNames.keyVault] : [])

// Evaluated in a module name below, so invalid input fails at template validation
// instead of halfway through the deployment.
var networkValidation = !isPrivate
  ? ''
  : empty(privateEndpointSubnetId)
      ? fail('privateEndpointSubnetId is required when networkMode is private.')
      : empty(resolverSubnetId)
          ? fail('resolverSubnetId is required when networkMode is private.')
          : empty(privateDnsMode)
              ? fail('privateDnsMode (create, existing or external) is required when networkMode is private.')
              : privateDnsMode == 'existing' && empty(privateDnsZoneScope)
                  ? fail('privateDnsZoneScope is required when privateDnsMode is existing.')
                  : effectiveServiceBusSku != 'Premium'
                      ? fail('Private networking needs a Premium Service Bus namespace; Standard has no private endpoints.')
                      : ''

// A provisioned SQL server in public mode admits only the apps' subnets (security finding
// M6): no allow-all-Azure rule, so both apps must join their subnets.
var publicSqlNetwork = !isPrivate && storageProvider == 'sqlserver' && sqlMode == 'provision'
var sqlNetworkValidation = !publicSqlNetwork
  ? ''
  : empty(resolverSubnetId)
      ? fail('resolverSubnetId is required for a provisioned SQL server in public network mode: the server admits only the apps\' subnets. Use networkMode private otherwise.')
      : empty(managementSubnetId)
          ? fail('managementSubnetId is required for a provisioned SQL server in public network mode: the server admits only the apps\' subnets. Use networkMode private otherwise.')
          : ''

//##############################################
//# Create Service Bus namespace
//##############################################

module serviceBusNamespace 'templates/servicebusNamespace.bicep' = {
  name : 'ServicebusNamespaceDeploy${networkValidation}'
  params : {
    name: sbNamespace
    location: effectiveServiceBusLocation
    sku: effectiveServiceBusSku
    capacity: serviceBusCapacity
    publicNetworkAccess: publicAccess
  }
}

//##############################################
//# Private DNS zones (privateDnsMode 'create' only)
//##############################################

module privateDnsZones 'templates/privateDnsZones.bicep' = if (isPrivate && privateDnsMode == 'create') {
  name: 'privateDnsZonesDeploy'
  params: {
    zoneNames: requiredDnsZoneNames
    vnetIds: empty(privateDnsLinkVnetIds)
      ? [substring(privateEndpointSubnetId, 0, indexOf(privateEndpointSubnetId, '/subnets/'))]
      : privateDnsLinkVnetIds
    tags: networkTags
  }
}

//##############################################
//# Log Analytics workspace and Application Insights
//##############################################

module logAnalyticsWorkspace 'templates/logAnalyticsWorkspace.bicep' = if (createsWorkspace) {
  name: 'LogAnalyticsWorkspaceDeploy'
  params: {
    name: logAnalyticsWorkspaceName
    location: effectiveLogAnalyticsLocation
    retentionInDays: monitorRetentionDays
    dailyQuotaGb: monitorDailyQuotaGb
    sku: logAnalyticsSku
  }
}

module applicationinsights 'templates/applicationInsights.bicep' = {
  name: 'AppinsightsDeploy'
  params: {
    name: appInsightsName
    location: effectiveAppInsightsLocation
    workspaceResourceId: componentWorkspaceId
    samplingPercentage: monitorSamplingPercentage
  }
}

//##############################################
//# Cosmos DB: Create Account and Database
//##############################################

module cosmosAccount 'templates/cosmosDB.bicep' = if (storageProvider == 'cosmos') {
  name: 'cosmosDBDeploy'
  params: {
    name: cosmosAccountName
    dbname: cosmosDbName
    createIntelligenceContainer: integrationIntelligenceEnabled
    publicNetworkAccess: publicAccess
    location: effectiveCosmosLocation
  }
}

//##############################################
//# Azure SQL: Create server + database (only when storageProvider=sqlserver and sqlMode=provision)
//##############################################

module azureSql 'templates/azureSql.bicep' = if (storageProvider == 'sqlserver' && sqlMode == 'provision') {
  name: 'azureSqlDeploy${sqlNetworkValidation}'
  params: {
    serverName: effectiveSqlServerName
    databaseName: sqlDbName
    location: effectiveSqlLocation
    deployDatabase: deploySqlDatabase
    skuName: sqlDatabaseSku
    administratorLogin: sqlAdminLogin
    administratorPassword: sqlAdminPassword
    entraAdminObjectId: sqlEntraAdminObjectId
    entraAdminLogin: sqlEntraAdminLogin
    entraAdminPrincipalType: sqlEntraAdminPrincipalType
    entraAdminTenantId: sqlEntraAdminTenantId
    entraOnly: sqlEntraOnly
    publicNetworkAccess: publicAccess
    virtualNetworkRules: publicSqlNetwork ? [
      {
        name: 'nimbus-resolver'
        subnetId: resolverSubnetId
      }
      {
        name: 'nimbus-management'
        subnetId: managementSubnetId
      }
    ] : []
  }
}

//##############################################
//# Function Apps: Create storage account
//##############################################

module funcstorageaccount 'templates/storageaccount.bicep' = {
  name : 'FuncStorageAccountDeploy'
  params : {
    name: effectiveFuncStorageAccountName
    skuName: funcStorageSkuName
    kind: funcStorageKind
    existingNetworkAcls: funcStorageNetworkAcls
    location: effectiveFuncStorageLocation
    // Flex Consumption needs a blob container holding the app package, referenced
    // from the Function App via SystemAssignedIdentity. Provision it inline so
    // the container exists before resolverFunctionFlex tries to bind to it.
    createDeploymentContainer: resolverPlan == 'FlexConsumption'
    publicNetworkAccess: publicAccess
    // Once the account is private, the platform can no longer create the Elastic
    // Premium content share itself.
    contentShareName: isPrivate && resolverPlan == 'ElasticPremium' ? resolverContentShareName : ''
  }
}

//##############################################
//# Create App Service Plan for management app
//##############################################

module appserviceplan 'templates/appServicePlan.bicep' = {
  name: 'ManagementPlanDeploy'
  params: {
    name: managementAppServicePlanName
    skuName: effectiveManagementPlanSku
    location: effectiveManagementAppServicePlanLocation
  }
}

//##############################################
//# Resolver: Function App settings shared by both plan types
//##############################################

// Settings every resolver host needs regardless of plan type.
var sharedResolverSettings = [
  {
    name: 'ServiceBusNamespace'
    value: sbNamespace
  }
  {
    name: 'ResolverId'
    value: resolverId
  }
  {
    name: 'AzureWebJobsServiceBus__fullyQualifiedNamespace'
    value: serviceBusNamespace.outputs.fullyQualifiedNamespace
  }
  // The one tunable consumer bound. The Resolver's app settings are template-owned
  // and fully replaced on each deploy, so this override lives here and takes
  // precedence over host.json. The fixed bounds (prefetch 0, 1 s session idle
  // timeout, dynamic concurrency off) ship in host.json with the binary and are
  // pinned by ResolverHostConfigurationTests; keeping them out of the template
  // leaves each value with exactly one owner.
  {
    name: 'AzureFunctionsJobHost__extensions__serviceBus__maxConcurrentSessions'
    value: string(resolverMaxConcurrentSessions)
  }
]

// Elastic Premium needs the Windows host to know where its content share lives.
// Flex Consumption rejects these settings.
// A share name must stay the same across deployments: pointing WEBSITE_CONTENTSHARE at a
// new share leaves the app without its deployed code.
var resolverContentShareName = empty(existingResolverContentShare)
  ? '${toLower(resolverFunctionAppName)}${uniqueString(resourceGroup().id, resolverFunctionAppName)}'
  : existingResolverContentShare

var elasticPremiumExtraSettings = resolverPlan == 'ElasticPremium' ? [
  {
    name: 'WEBSITE_CONTENTSHARE'
    value: resolverContentShareName
  }
] : []

var cosmosResolverSetting = storageProvider == 'cosmos' ? [
  {
    name: 'CosmosAccountEndpoint'
    value: cosmosAccount!.outputs.accountEndpoint
  }
] : []

var alertMailEnabled = !empty(alertMailSmtpHost) && !empty(alertMailFrom)
var effectiveAlertMailWebAppUrl = empty(alertMailWebAppUrl)
  ? 'https://webapp-${toLower(solutionId)}-${toLower(environment)}-management${nameSuffix}.azurewebsites.net'
  : alertMailWebAppUrl

var alertMailResolverSettings = alertMailEnabled ? concat([
  {
    name: 'NimBus__Alerts__Mail__Smtp__Host'
    value: alertMailSmtpHost
  }
  {
    name: 'NimBus__Alerts__Mail__Smtp__Port'
    value: string(alertMailSmtpPort)
  }
  {
    name: 'NimBus__Alerts__Mail__Smtp__UseSsl'
    value: string(alertMailSmtpUseSsl)
  }
  {
    name: 'NimBus__Alerts__Mail__From'
    value: alertMailFrom
  }
  {
    name: 'NimBus__Alerts__Mail__WebAppUrl'
    value: effectiveAlertMailWebAppUrl
  }
], empty(alertMailSmtpUsername) ? [] : [
  {
    name: 'NimBus__Alerts__Mail__Smtp__Username'
    value: alertMailSmtpUsername
  }
], empty(alertMailIncludeErrorText) ? [] : [
  {
    name: 'NimBus__Alerts__Mail__IncludeErrorText'
    value: alertMailIncludeErrorText
  }
]) : []

var alertWebhookEnabled = !empty(alertWebhookSigningKey)

// App settings express a list as Key__<index>__Name.
var alertWebhookResolverSettings = alertWebhookEnabled ? flatten(map(range(0, length(alertWebhookBearerTokens)), i => [
  {
    name: 'NimBus__Alerts__Webhook__BearerTokens__${i}__UrlPrefix'
    value: string(alertWebhookBearerTokens[i].urlPrefix)
  }
  {
    name: 'NimBus__Alerts__Webhook__BearerTokens__${i}__Audience'
    value: string(alertWebhookBearerTokens[i].audience)
  }
])) : []

var resolverappsettings = concat(sharedResolverSettings, elasticPremiumExtraSettings, cosmosResolverSetting, alertMailResolverSettings, alertWebhookResolverSettings)

// Secrets must remain secure across the nested module boundary. Passing them in
// the ordinary settings array would retain their values in nested deployment
// history even though sqlAdminPassword is a secure top-level parameter.
var sharedResolverSecretSettings = {
  // NimBus.ServiceDefaults registers the Azure Monitor exporter only when
  // APPLICATIONINSIGHTS_CONNECTION_STRING is present, so both plan branches need
  // it. The Elastic Premium branch previously received only
  // APPINSIGHTS_INSTRUMENTATIONKEY (injected by templates/functionApp.bicep) and
  // therefore exported no telemetry.
  APPLICATIONINSIGHTS_CONNECTION_STRING: applicationinsights.outputs.connectionString
}

var elasticPremiumSecretSettings = resolverPlan == 'ElasticPremium' ? {
  WEBSITE_CONTENTAZUREFILECONNECTIONSTRING: funcstorageaccount.outputs.connectionString
} : {}

// The Resolver's secrets go through templates/appSecrets.bicep: with a vault they are written
// there and the settings become Key Vault references. The two settings above stay plain: the
// connection string is not a secret Microsoft asks to protect, and Microsoft documents extra
// steps for a Key Vault reference in WEBSITE_CONTENTAZUREFILECONNECTIONSTRING that are not
// verified for NimBus yet.
var sqlResolverConnectionString = storageProvider != 'sqlserver'
  ? ''
  : sqlMode == 'provision'
      ? sqlAppAuth == 'managed-identity'
          ? 'Server=tcp:${azureSql!.outputs.serverFqdn},1433;Initial Catalog=${sqlDbName};Authentication=Active Directory Managed Identity;Encrypt=true;'
          : 'Server=tcp:${azureSql!.outputs.serverFqdn},1433;Initial Catalog=${sqlDbName};User ID=${sqlAdminLogin};Password=${sqlAdminPassword};Encrypt=true;'
      : sqlConnectionString

var resolverSecretValues = union(
  storageProvider == 'sqlserver' ? { 'resolver-sql-connection': sqlResolverConnectionString } : {},
  alertMailEnabled && !empty(alertMailSmtpPassword) ? { 'resolver-alert-mail-smtp-password': alertMailSmtpPassword } : {},
  alertWebhookEnabled ? { 'resolver-alert-webhook-signing-key': alertWebhookSigningKey } : {})

var resolverSecretSettingNames = union(
  storageProvider == 'sqlserver' ? { SqlConnection: 'resolver-sql-connection' } : {},
  alertMailEnabled && !empty(alertMailSmtpPassword) ? { NimBus__Alerts__Mail__Smtp__Password: 'resolver-alert-mail-smtp-password' } : {},
  alertWebhookEnabled ? { NimBus__Alerts__Webhook__SigningKey: 'resolver-alert-webhook-signing-key' } : {})

module keyVaultModule 'templates/keyVault.bicep' = if (createsVault) {
  name: 'KeyVaultDeploy${keyVaultValidation}'
  params: {
    name: keyVaultName
    location: effectiveKeyVaultLocation
    publicNetworkAccess: publicAccess
    tags: networkTags
  }
}

module resolverSecrets 'templates/appSecrets.bicep' = {
  name: 'ResolverSecretsDeploy${keyVaultValidation}'
  scope: resourceGroup(keyVaultSubscriptionId, keyVaultResourceGroup)
  params: {
    vaultName: usesKeyVault ? keyVaultName : ''
    secretValues: resolverSecretValues
    settingSecretNames: resolverSecretSettingNames
  }
  dependsOn: [
    keyVaultModule
  ]
}

var resolverSecretSettings = union(
  sharedResolverSecretSettings,
  elasticPremiumSecretSettings,
  resolverSecrets.outputs.settings)

//##############################################
//# Private endpoints for the data services (private mode only)
//##############################################

// Created after the services and before the Resolver joins the VNet (the dependsOn on
// both Resolver modules), so the app never starts in a network where its dependencies
// don't resolve.
module peServiceBus 'templates/privateEndpoint.bicep' = if (isPrivate) {
  name: 'peServiceBusDeploy'
  params: {
    name: 'pe-${sbNamespace}-namespace'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: serviceBusNamespace.outputs.id
    groupId: 'namespace'
    privateDnsZoneIds: registersDns ? ['${dnsZonePrefix}${dnsZoneNames.serviceBus}'] : []
    tags: networkTags
  }
  dependsOn: [
    privateDnsZones
  ]
}

module peCosmos 'templates/privateEndpoint.bicep' = if (isPrivate && storageProvider == 'cosmos') {
  name: 'peCosmosDeploy'
  params: {
    name: 'pe-${cosmosAccountName}-sql'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: cosmosAccount!.outputs.id
    groupId: 'Sql'
    privateDnsZoneIds: registersDns ? ['${dnsZonePrefix}${dnsZoneNames.cosmos}'] : []
    tags: networkTags
  }
  dependsOn: [
    privateDnsZones
  ]
}

// An 'external' SQL server is the customer's; its private endpoint is theirs too.
module peSql 'templates/privateEndpoint.bicep' = if (isPrivate && storageProvider == 'sqlserver' && sqlMode == 'provision') {
  name: 'peSqlDeploy'
  params: {
    name: 'pe-${effectiveSqlServerName}-sqlserver'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: azureSql!.outputs.id
    groupId: 'sqlServer'
    privateDnsZoneIds: registersDns ? ['${dnsZonePrefix}${dnsZoneNames.sql}'] : []
    tags: networkTags
  }
  dependsOn: [
    privateDnsZones
  ]
}

// The vault's endpoint exists before the Resolver joins the VNet, so its Key Vault references
// resolve from the start. A vault named by keyVaultId is the customer's; its endpoint is theirs.
module peKeyVault 'templates/privateEndpoint.bicep' = if (isPrivate && createsVault) {
  name: 'peKeyVaultDeploy'
  params: {
    name: 'pe-${keyVaultName}-vault'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: keyVaultModule!.outputs.id
    groupId: 'vault'
    privateDnsZoneIds: registersDns ? ['${dnsZonePrefix}${dnsZoneNames.keyVault}'] : []
    tags: networkTags
  }
  dependsOn: [
    privateDnsZones
  ]
}

// The Functions host uses blob, queue and table; Elastic Premium also mounts its
// content share from Azure Files.
var storageGroupIds = concat(['blob', 'queue', 'table'], resolverPlan == 'ElasticPremium' ? ['file'] : [])

module peStorage 'templates/privateEndpoint.bicep' = [for groupId in storageGroupIds: if (isPrivate) {
  name: 'peStorage-${groupId}-Deploy'
  params: {
    name: 'pe-${effectiveFuncStorageAccountName}-${groupId}'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: funcstorageaccount.outputs.storageId
    groupId: groupId
    privateDnsZoneIds: registersDns ? ['${dnsZonePrefix}${dnsZoneNames[groupId]}'] : []
    tags: networkTags
  }
  dependsOn: [
    privateDnsZones
  ]
}]

//##############################################
//# Resolver: Hosting plan + Function App (Elastic Premium branch)
//##############################################

module functionappplanElastic 'templates/functionAppPlan.bicep' = if (resolverPlan == 'ElasticPremium') {
  name: 'functionAppplanDeploy'
  params: {
    name: coreAppServicePlanName
    skuName: 'EP1'
    location: effectiveCoreAppServicePlanLocation
  }
}

module resolverFunctionElastic 'templates/functionApp.bicep' = if (resolverPlan == 'ElasticPremium') {
  name: 'resolverDeploy'
  params: {
    appName: resolverFunctionAppName
    appInsightsInstrumentationKey: applicationinsights.outputs.instrumentationKey
    appServicePlanId: functionappplanElastic!.outputs.id
    functionAppVersion: '4'
    storageConnectionString: funcstorageaccount.outputs.connectionString
    location: effectiveResolverFunctionAppLocation
    settings: resolverappsettings
    secretSettings: resolverSecretSettings
    functionAppScaleLimit: resolverMaxInstances
    virtualNetworkSubnetId: isPrivate || publicSqlNetwork ? resolverSubnetId : ''
    publicNetworkAccess: publicAccess
  }
  dependsOn: [
    peServiceBus
    peCosmos
    peSql
    peStorage
    peKeyVault
  ]
}

//##############################################
//# Resolver: Hosting plan + Function App (Flex Consumption branch)
//##############################################

module functionappplanFlex 'templates/flexConsumptionPlan.bicep' = if (resolverPlan == 'FlexConsumption') {
  name: 'functionAppplanFlexDeploy'
  params: {
    name: coreAppServicePlanName
    location: effectiveCoreAppServicePlanLocation
  }
}

module resolverFunctionFlex 'templates/flexConsumptionFunctionApp.bicep' = if (resolverPlan == 'FlexConsumption') {
  name: 'resolverFlexDeploy'
  params: {
    appName: resolverFunctionAppName
    appServicePlanId: functionappplanFlex!.outputs.id
    storageAccountName: funcstorageaccount.outputs.storageName
    deploymentStorageBlobUri: '${funcstorageaccount.outputs.blobEndpoint}app-package-resolver'
    location: effectiveResolverFunctionAppLocation
    settings: resolverappsettings
    secretSettings: resolverSecretSettings
    maximumInstanceCount: resolverFlexMaximumInstanceCount
    alwaysReadyInstanceCount: resolverAlwaysReady
    virtualNetworkSubnetId: isPrivate || publicSqlNetwork ? resolverSubnetId : ''
    publicNetworkAccess: publicAccess
  }
  dependsOn: [
    peServiceBus
    peCosmos
    peSql
    peStorage
    peKeyVault
  ]
}

// Branch-aware principal id; one of the two modules deploys, the other is skipped.
var resolverPrincipalId = resolverPlan == 'FlexConsumption'
  ? resolverFunctionFlex!.outputs.principalId
  : resolverFunctionElastic!.outputs.principalId

var resolverSiteId = resolverPlan == 'FlexConsumption'
  ? resolverFunctionFlex!.outputs.id
  : resolverFunctionElastic!.outputs.id

// The Resolver has no HTTP triggers; this endpoint exists so an in-network runner can
// reach its Kudu/scm site to deploy once public access is off.
module peResolver 'templates/privateEndpoint.bicep' = if (isPrivate) {
  name: 'peResolverDeploy'
  params: {
    name: 'pe-${resolverFunctionAppName}-sites'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: resolverSiteId
    groupId: 'sites'
    privateDnsZoneIds: registersDns ? ['${dnsZonePrefix}${dnsZoneNames.sites}'] : []
    tags: networkTags
  }
  dependsOn: [
    privateDnsZones
  ]
}

//##############################################
//# Resolver: RBAC role assignments
//##############################################

// Service Bus RBAC must always be granted to the resolver identity (managed-identity
// access to receive/complete messages). Cosmos role assignment is gated inside the
// module so SQL deployments don't try to create Cosmos sqlRoleAssignments resources.
// Flex Consumption additionally needs Storage Blob Data Owner on the function
// storage account for the deployment package + AzureWebJobsStorage host runtime
// (the host key store lives in blobs and requires Owner, not Contributor).
module resolverRoleAssignments 'templates/roleAssignments.bicep' = {
  name: 'resolverRoleAssignmentsDeploy'
  params: {
    serviceBusNamespaceName: sbNamespace
    cosmosAccountName: storageProvider == 'cosmos' ? cosmosAccountName : ''
    principalId: resolverPrincipalId
    storageProvider: storageProvider
    funcStorageAccountName: effectiveFuncStorageAccountName
    grantFuncStorageBlobAccess: resolverPlan == 'FlexConsumption'
  }
}

//##############################################
//# Diagnostic settings (production hardening part 1)
//##############################################

module serviceBusDiagnostics 'templates/diagnostics/serviceBusDiagnostics.bicep' = {
  name: 'ServiceBusDiagnosticsDeploy'
  params: {
    namespaceName: sbNamespace
    workspaceId: diagnosticsWorkspaceId
    level: diagnosticsLevel
    isPremium: effectiveServiceBusSku == 'Premium'
  }
  dependsOn: [
    serviceBusNamespace
  ]
}

module cosmosDiagnostics 'templates/diagnostics/cosmosDbDiagnostics.bicep' = if (storageProvider == 'cosmos') {
  name: 'CosmosDiagnosticsDeploy'
  params: {
    accountName: cosmosAccountName
    workspaceId: diagnosticsWorkspaceId
    level: diagnosticsLevel
  }
  dependsOn: [
    cosmosAccount
  ]
}

module sqlDiagnostics 'templates/diagnostics/sqlDatabaseDiagnostics.bicep' = if (storageProvider == 'sqlserver' && sqlMode == 'provision') {
  name: 'SqlDiagnosticsDeploy'
  params: {
    serverName: effectiveSqlServerName
    databaseName: sqlDbName
    workspaceId: diagnosticsWorkspaceId
    level: diagnosticsLevel
  }
  dependsOn: [
    azureSql
  ]
}

module funcStorageDiagnostics 'templates/diagnostics/storageDiagnostics.bicep' = {
  name: 'FuncStorageDiagnosticsDeploy'
  params: {
    accountName: effectiveFuncStorageAccountName
    workspaceId: diagnosticsWorkspaceId
    level: diagnosticsLevel
  }
  dependsOn: [
    funcstorageaccount
  ]
}

module resolverDiagnostics 'templates/diagnostics/siteDiagnostics.bicep' = {
  name: 'ResolverDiagnosticsDeploy'
  params: {
    siteName: resolverFunctionAppName
    kind: 'functionapp'
    workspaceId: diagnosticsWorkspaceId
    level: diagnosticsLevel
  }
  dependsOn: [
    resolverFunctionElastic
    resolverFunctionFlex
  ]
}

output logAnalyticsWorkspaceId string = effectiveWorkspaceId
output appInsightsWorkspaceId string = componentWorkspaceId

//##############################################
//# Platform alerts (production hardening part 2)
//##############################################

// The WebApp template references this group by name, so it is created here only.
module alertActionGroup 'templates/actionGroup.bicep' = if (alertsEnabled && empty(monitorActionGroupId) && !empty(monitorAlertEmail)) {
  name: 'AlertActionGroupDeploy'
  params: {
    name: actionGroupName
    email: monitorAlertEmail
  }
}

module platformAlerts 'templates/monitorAlerts.bicep' = if (alertsEnabled) {
  name: 'PlatformAlertsDeploy'
  params: {
    namePrefix: alertNamePrefix
    serviceBusNamespaceName: sbNamespace
    resolverEntityName: resolverId
    cosmosAccountName: storageProvider == 'cosmos' ? cosmosAccountName : ''
    sqlServerName: storageProvider == 'sqlserver' && sqlMode == 'provision' ? effectiveSqlServerName : ''
    sqlDatabaseName: sqlDbName
    storageAccountName: effectiveFuncStorageAccountName
    appInsightsName: appInsightsName
    thresholds: alertThresholds
    actionGroupIds: alertActionGroupIds
  }
  dependsOn: [
    alertActionGroup
    serviceBusNamespace
    cosmosAccount
    azureSql
    funcstorageaccount
    applicationinsights
  ]
}

// Shared workbook on the Application Insights component. Free, so it is deployed whether or
// not the alerts are on.
module overviewWorkbook 'templates/workbook.bicep' = {
  name: 'OverviewWorkbookDeploy'
  params: {
    name: guid(resourceGroup().id, 'nimbus-overview-workbook', alertNamePrefix)
    displayName: 'NimBus overview (${toLower(solutionId)}-${toLower(environment)}${nameSuffix})'
    location: effectiveAppInsightsLocation
    appInsightsId: applicationinsights.outputs.id
    serviceBusId: serviceBusNamespace.outputs.id
    cosmosAccountId: storageProvider == 'cosmos' ? cosmosAccount!.outputs.id : ''
    sqlDatabaseId: storageProvider == 'sqlserver' && sqlMode == 'provision' ? resourceId('Microsoft.Sql/servers/databases', effectiveSqlServerName, sqlDbName) : ''
  }
  dependsOn: [
    azureSql
  ]
}

//##############################################
//# Key Vault access and diagnostics (production hardening part 3)
//##############################################

module resolverKeyVaultAccess 'templates/keyVaultAccess.bicep' = if (usesKeyVault) {
  name: 'ResolverKeyVaultAccessDeploy'
  scope: resourceGroup(keyVaultSubscriptionId, keyVaultResourceGroup)
  params: {
    vaultName: keyVaultName
    principalId: resolverPrincipalId
  }
  dependsOn: [
    keyVaultModule
  ]
}

// Only on the vault NimBus creates; a vault of your own keeps its own diagnostic settings.
module keyVaultDiagnostics 'templates/diagnostics/keyVaultDiagnostics.bicep' = if (createsVault) {
  name: 'KeyVaultDiagnosticsDeploy'
  params: {
    vaultName: keyVaultName
    workspaceId: diagnosticsWorkspaceId
    level: diagnosticsLevel
  }
  dependsOn: [
    keyVaultModule
  ]
}

output keyVaultName string = usesKeyVault ? keyVaultName : ''
