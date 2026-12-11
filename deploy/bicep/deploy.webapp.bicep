import { defaultMonitorAlertThresholds } from 'templates/monitorThresholds.bicep'

param solutionId string
param environment string = 'dev'
param webAppVersion string
// Deprecated and ignored; removed in the next major version (docs/versioning.md). The
// Application Insights query API stopped accepting API keys on 2026-03-31, so the WebApp
// queries with its managed identity (Reader on the component, granted below). Still
// accepted, and still secure, so callers that pass a key keep deploying.
@secure()
@description('Deprecated and ignored. The WebApp queries Application Insights with its managed identity.')
#disable-next-line no-unused-params
param apiKey string = ''
param appInsightsAppId string
// Deprecated and ignored; removed in the next major version (docs/versioning.md). The WebApp
// exports no telemetry with it: Application Insights is registered only from a connection
// string (read below from the component deploy.core.bicep creates). Still accepted, and still
// secure, so callers that pass a key keep deploying.
@secure()
@description('Deprecated and ignored. The WebApp does not use the Application Insights instrumentation key.')
#disable-next-line no-unused-params
param instrumentationKey string = ''
// Cosmos endpoint is optional now: empty when the active provider is SQL Server.
param cosmosAccountEndpoint string = ''
// SQL connection string. Empty when the active provider is Cosmos. Exactly one of
// cosmosAccountEndpoint and sqlConnectionString must be non-empty. Secret-marked so
// it does not appear in deployment history; production deployments should pass a
// Key Vault reference (e.g. @Microsoft.KeyVault(...)) instead of a literal string.
@secure()
param sqlConnectionString string = ''
param serviceBusFullyQualifiedNamespace string

// How sqlConnectionString signs in to a provisioned server. With 'managed-identity' the
// string carries no password and the WebApp's managed identity needs a contained database
// user, which only the nb CLI creates.
@allowed([
  'password'
  'managed-identity'
])
param sqlAppAuth string = 'password'
// Region for new resources. Defaults to the resource group's region; existing resources
// keep theirs through the per-resource overrides below.
param locationParam string = resourceGroup().location

// Optional bootstrap admin for NimBus.Extensions.Identity. When both are set AND
// the active storage provider is SQL Server, the WebApp is configured to use
// ASP.NET Core Identity-backed username/password sign-in; the initializer hosted
// service seeds this single admin on first boot. Leave empty to keep the WebApp
// on its existing auth path (Entra ID / local-dev).
param identityAdminEmail string = ''
@secure()
param identityAdminPassword string = ''

// Endpoint alert webhooks: the key each webhook subscription's signing secret is derived
// from. Pass the same value as to deploy.core.bicep, on every deploy. Empty sets nothing: on
// a first deployment alert webhooks stay off (the WebApp then refuses webhook subscriptions);
// on a redeploy (webAppExists) the WebApp keeps its existing NimBus__Alerts__* settings.
@secure()
param alertWebhookSigningKey string = ''
// Alert rules: the WebApp evaluates rules and calls their webhook targets, so it
// gets the same token prefixes as the Resolver: [{ urlPrefix, audience }]. The WebApp's own
// identity needs the role at the receiver.
param alertWebhookBearerTokens array = []

// Alert rules mail their targets from the WebApp: the same SMTP settings as
// deploy.core.bicep gives the Resolver. Set only when both alertMailSmtpHost and alertMailFrom
// are set; otherwise a redeploy (webAppExists) keeps the WebApp's existing values. Pass them
// on every deploy, like the Resolver's, which loses them otherwise.
param alertMailSmtpHost string = ''
@minValue(1)
@maxValue(65535)
param alertMailSmtpPort int = 587
param alertMailSmtpUseSsl bool = true
param alertMailSmtpUsername string = ''
@secure()
param alertMailSmtpPassword string = ''
param alertMailFrom string = ''
// The WebApp's public URL, linked from each notice. Empty means this WebApp's default host name.
param alertMailWebAppUrl string = ''

// Per-resource location override. Empty means "use the global locationParam".
// The CLI pins this to the existing web app's location when one is already
// present so we don't try to migrate it to a different region.
param webAppLocation string = ''

// The management App Service Plan location, supplied by the CLI. The WebApp
// MUST live in the same region as its plan (Azure rejects cross-region
// references with a NotFound error on the serverFarm), so when no explicit
// webAppLocation is supplied, we fall back to the plan's location instead of
// the global default.
param managementAppServicePlanLocation string = ''

// Always On keeps the WebApp warm. Supported on Basic and above; the CLI passes
// false when the management plan runs on a Free/Shared SKU (F1/D1).
param alwaysOnEnabled bool = true

// Default ASP.NET Core log level for the WebApp. src/NimBus.WebApp/appsettings.json sets
// "Logging:LogLevel:Default": "Debug" for local development; setting this explicitly in Azure
// prevents Bicep-deployed WebApps from flooding Log Analytics with Debug logs.
@description('Default ASP.NET Core log level for the WebApp (overrides the appsettings.json Debug default).')
@allowed([
  'Trace'
  'Debug'
  'Information'
  'Warning'
  'Error'
  'Critical'
  'None'
])
param defaultLogLevel string = 'Information'

// True when the WebApp already exists in the resource group (the CLI passes this
// from its resource discovery). Gates the list() call below, which fails against
// a site that has not been created yet.
param webAppExists bool = false

// Private networking. Same meaning as in deploy.core.bicep, which runs
// first and, with privateDnsMode 'create', has already created the privatelink zones.
@allowed([
  'public'
  'private'
])
param networkMode string = 'public'
param allowPublicAccess bool = false
param privateEndpointSubnetId string = ''
param privateEndpointLocation string = ''

// The WebApp's outbound (VNet integration) subnet, delegated to Microsoft.Web/serverFarms.
// Required in private mode, and in public mode for a provisioned SQL server, which admits
// only the apps' subnets. The WebApp joins it whenever it is given.
param managementSubnetId string = ''

@allowed([
  ''
  'create'
  'existing'
  'external'
])
param privateDnsMode string = ''
param privateDnsZoneScope string = ''

// Must match the value passed to deploy.core.bicep. Empty means sb-{solutionId}-{environment}.
param serviceBusNamespaceName string = ''

// Legacy pipeline compatibility; must match the value passed to deploy.core.bicep. Postfixes
// the Service Bus, Cosmos DB and WebApp names; the App Service plan and App Insights keep
// their names, as the legacy templates did.
@description('Legacy resource-name postfix. Lowercase letters and digits; empty means none.')
param resourceNamePostfix string = ''

// Azure Monitor (production hardening part 1). Same meaning as in deploy.core.bicep: pass the
// same values to both templates.
@allowed([
  'off'
  'audit'
  'all'
])
param monitorDiagnostics string = 'audit'
param monitorWorkspaceId string = ''

// The workspace the Application Insights component uses (the CLI reads it after the core
// deployment). When it is a workspace in this resource group, the WebApp identity also gets
// Log Analytics Reader on it. Empty grants nothing beyond Reader on the component.
param appInsightsWorkspaceId string = ''

// Platform alerts (production hardening part 2). 'on' creates the Azure Monitor alert rules;
// empty means on unless the environment is dev or development. Rules notify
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

// Key Vault for deployment secrets (production hardening part 3). Same meaning as in
// deploy.core.bicep, which runs first and creates the vault with 'create': pass the same
// values to both templates. With a vault, the WebApp's secrets (SQL connection string,
// bootstrap admin password, SMTP password, webhook signing key) are written to it and its app
// settings become Key Vault references.
@allowed([
  'create'
  'none'
])
param keyVault string = 'create'
param keyVaultId string = ''

// Optional Azure Cost Management visibility in the WebApp (Spec 055). Site Owner only.
// Tri-state matching monitorAlerts: '' leaves existing out-of-band NimBus__AzureCost__*
// settings untouched (new deployments default to disabled); 'on' writes the settings and
// grants resource-group-scoped Cost Management Reader; 'off' explicitly sets Enabled=false
// (the CLI also deletes the role assignment).
@allowed([
  ''
  'on'
  'off'
])
param costVisibility string = ''

//##############################################
// Define names Azure resource names
//##############################################
var location = locationParam
var effectivePlanLocation = empty(managementAppServicePlanLocation) ? location : managementAppServicePlanLocation
var effectiveWebAppLocation = empty(webAppLocation) ? effectivePlanLocation : webAppLocation

var nameSuffix = empty(resourceNamePostfix) ? '' : '-${toLower(resourceNamePostfix)}'

var sbNamespace = empty(serviceBusNamespaceName) ? 'sb-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}' : serviceBusNamespaceName

var isPrivate = networkMode == 'private'
var publicAccess = isPrivate && !allowPublicAccess ? 'Disabled' : 'Enabled'
var effectivePrivateEndpointLocation = empty(privateEndpointLocation) ? location : privateEndpointLocation
var sitesDnsZoneId = privateDnsMode == 'create'
  ? '${resourceGroup().id}/providers/Microsoft.Network/privateDnsZones/privatelink.azurewebsites.net'
  : '${privateDnsZoneScope}/providers/Microsoft.Network/privateDnsZones/privatelink.azurewebsites.net'

// Evaluated in the WebApp module name, so invalid input fails at template validation.
var networkValidation = !isPrivate
  ? ''
  : empty(privateEndpointSubnetId)
      ? fail('privateEndpointSubnetId is required when networkMode is private.')
      : empty(managementSubnetId)
          ? fail('managementSubnetId is required when networkMode is private.')
          : empty(privateDnsMode)
              ? fail('privateDnsMode (create, existing or external) is required when networkMode is private.')
              : privateDnsMode == 'existing' && empty(privateDnsZoneScope)
                  ? fail('privateDnsZoneScope is required when privateDnsMode is existing.')
                  : ''

var appServicePlanName = 'asp-${toLower(solutionId)}-${toLower(environment)}-management'

var managementWebAppName = 'webapp-${toLower(solutionId)}-${toLower(environment)}-management${nameSuffix}'

var cosmosAccountName = 'cosmos-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'

var appInsightsName = 'ai-${toLower(solutionId)}-${toLower(environment)}-global-tracelog'

var logAnalyticsWorkspaceName = 'log-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
var effectiveWorkspaceId = empty(monitorWorkspaceId)
  ? resourceId('Microsoft.OperationalInsights/workspaces', logAnalyticsWorkspaceName)
  : monitorWorkspaceId
var diagnosticsWorkspaceId = monitorDiagnostics == 'off' ? '' : effectiveWorkspaceId

var usesCustomerVault = !empty(keyVaultId)
var usesKeyVault = usesCustomerVault || keyVault == 'create'
var keyVaultIdSegments = split(keyVaultId, '/')
var keyVaultName = usesCustomerVault ? last(keyVaultIdSegments) : 'kv-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
// Ternaries: ARM evaluates only the taken branch, so an empty id is never indexed.
var keyVaultSubscriptionId = usesCustomerVault ? keyVaultIdSegments[2] : subscription().subscriptionId
var keyVaultResourceGroup = usesCustomerVault ? keyVaultIdSegments[4] : resourceGroup().name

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

// A role can be granted here only on a workspace in this subscription and resource group; a
// managed or shared workspace elsewhere keeps relying on resource-context access.
var componentWorkspaceSegments = split(appInsightsWorkspaceId, '/')
// A ternary, not &&: ARM evaluates only the taken branch, so an empty id is never indexed.
var grantsWorkspaceReader = length(componentWorkspaceSegments) == 9
  ? toLower(componentWorkspaceSegments[2]) == toLower(subscription().subscriptionId) && toLower(componentWorkspaceSegments[4]) == toLower(resourceGroup().name)
  : false

var isDevelopmentEnvironment = contains([
  'dev'
  'development'
], toLower(environment))

//##############################################
// Create Web App: Conflict Resolution Web App
//##############################################

// Validate exactly one of the storage settings is supplied. Empty strings on both
// sides would silently leave the WebApp without a storage backend.
var hasCosmos = !empty(cosmosAccountEndpoint)
var hasSql = !empty(sqlConnectionString)
var validStorageInput = (hasCosmos && !hasSql) || (!hasCosmos && hasSql)

// Evaluated in the WebApp module name with the network checks, so the deployment fails at
// template validation instead of starting a WebApp without a store.
var storageValidation = validStorageInput ? '' : fail('Exactly one of cosmosAccountEndpoint or sqlConnectionString must be provided.')

// A managed-identity string must not smuggle the admin password back into an app setting.
var sqlAuthValidation = sqlAppAuth == 'managed-identity' && contains(toLower(sqlConnectionString), 'password=')
  ? fail('sqlConnectionString must not contain a password when sqlAppAuth is managed-identity.')
  : ''

var coreWebAppSettings = [
  {
    name: 'AzureWebJobsServiceBus__fullyQualifiedNamespace'
    value: serviceBusFullyQualifiedNamespace
  }
  {
    name: 'ServiceBusNamespace'
    value: sbNamespace
  }
  {
    name: 'UnresolvedEventLimit'
    value: '50'
  }
  {
    name: 'Environment'
    value: environment
  }
  {
    name: 'AppInsights:ApplicationId'
    value: appInsightsAppId
  }
  {
    name: 'WebAppVersion'
    value: webAppVersion
  }
  {
    // App Service always terminates at its front end, so RemoteIpAddress there
    // is the proxy. Without this the per-client-IP login limiter degenerates to
    // one bucket for the whole site. Template-owned on purpose: it describes
    // deployment topology, not a tuning preference — so unlike the numeric
    // RateLimiting__* limits it does NOT survive a portal edit. Local and
    // Aspire runs keep the safe 'false' default. See docs/rate-limiting.md.
    name: 'RateLimiting__TrustForwardedForHeader'
    value: 'true'
  }
  {
    // src/NimBus.WebApp/appsettings.json ships with Default=Debug for local development.
    // Override explicitly in Azure so deployed WebApps do not flood Log Analytics.
    name: 'Logging__LogLevel__Default'
    value: defaultLogLevel
  }
  {
    name: 'Logging__LogLevel__Azure'
    value: 'Warning'
  }
  {
    name: 'Logging__LogLevel__System.Net.Http.HttpClient'
    value: 'Warning'
  }
  {
    name: 'Logging__LogLevel__Polly'
    value: 'Warning'
  }
]

var cosmosSetting = hasCosmos ? [
  {
    name: 'CosmosAccountEndpoint'
    value: cosmosAccountEndpoint
  }
  {
    // Container administration uses ARM because Entra-authenticated Cosmos data-plane
    // clients cannot create or delete containers.
    name: 'CosmosAccountResourceId'
    value: resourceId('Microsoft.DocumentDB/databaseAccounts', cosmosAccountName)
  }
] : []

// NimBus Identity (username/password) is wired only on SQL deployments and only
// when a bootstrap admin email is supplied. The connection string reuses the
// MessageDatabase; Identity tables live under a separate schema (default
// 'nimbus') so they don't collide with the message-store schema.
var identityEnabled = hasSql && !empty(identityAdminEmail)
var identitySettings = identityEnabled ? [
  {
    name: 'NimBusIdentity__RequireEmailConfirmation'
    value: 'false'
  }
  {
    name: 'NimBusIdentity__Bootstrap__Email'
    value: identityAdminEmail
  }
] : []

var alertMailEnabled = !empty(alertMailSmtpHost) && !empty(alertMailFrom)

// Alert rules: SMTP for mail targets, the same keys the Resolver reads.
var alertMailSettings = alertMailEnabled ? concat([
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
    value: empty(alertMailWebAppUrl) ? 'https://${managementWebAppName}.azurewebsites.net' : alertMailWebAppUrl
  }
], empty(alertMailSmtpUsername) ? [] : [
  {
    name: 'NimBus__Alerts__Mail__Smtp__Username'
    value: alertMailSmtpUsername
  }
]) : []

// App settings express a list as Key__<index>__Name.
var alertWebhookTokenSettings = empty(alertWebhookSigningKey) ? [] : flatten(map(range(0, length(alertWebhookBearerTokens)), i => [
  {
    name: 'NimBus__Alerts__Webhook__BearerTokens__${i}__UrlPrefix'
    value: string(alertWebhookBearerTokens[i].urlPrefix)
  }
  {
    name: 'NimBus__Alerts__Webhook__BearerTokens__${i}__Audience'
    value: string(alertWebhookBearerTokens[i].audience)
  }
]))

var costVisibilitySettings = costVisibility == 'on' ? [
  {
    name: 'NimBus__AzureCost__Enabled'
    value: 'true'
  }
  {
    name: 'NimBus__AzureCost__SubscriptionId'
    value: subscription().subscriptionId
  }
  {
    name: 'NimBus__AzureCost__ResourceGroupName'
    value: resourceGroup().name
  }
] : costVisibility == 'off' ? [
  {
    name: 'NimBus__AzureCost__Enabled'
    value: 'false'
  }
] : []

var baseWebAppSettings = concat(coreWebAppSettings, cosmosSetting, identitySettings, alertMailSettings, alertWebhookTokenSettings, costVisibilitySettings)

// Secret settings cross the nested-deployment boundary as a secure object. If
// they were folded into the ordinary settings array, Azure deployment history
// could retain their literal values even though the top-level params are secure.
// The component deploy.core.bicep creates. The WebApp's Application Insights SDK turns on
// only with a connection string (Startup.Observability.cs), and ingestion by instrumentation
// key alone is retired, so the key on its own left the deployed WebApp with no telemetry.
// Read under the same condition the query-access grant below uses. Kept plain here, like the
// Resolver's in deploy.core.bicep: Microsoft does not treat the connection string as a vault
// secret.
resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

var coreWebAppSecretSettings = empty(appInsightsAppId) ? {} : {
  APPLICATIONINSIGHTS_CONNECTION_STRING: appInsights.properties.ConnectionString
}

// Every secret goes through templates/appSecrets.bicep: with a vault it is written there and
// its settings become Key Vault references, otherwise they carry the value.
var webAppSecretValues = union(
  hasSql ? { 'webapp-sql-connection': sqlConnectionString } : {},
  identityEnabled ? { 'webapp-identity-admin-password': identityAdminPassword } : {},
  // The key the Resolver signs alert webhooks with (deploy.core.bicep takes the same value).
  // With it the WebApp accepts webhook subscriptions and shows each its signing secret once.
  empty(alertWebhookSigningKey) ? {} : { 'webapp-alert-webhook-signing-key': alertWebhookSigningKey },
  alertMailEnabled && !empty(alertMailSmtpPassword) ? { 'webapp-alert-mail-smtp-password': alertMailSmtpPassword } : {})

var webAppSecretSettingNames = union(
  hasSql ? { SqlConnection: 'webapp-sql-connection' } : {},
  identityEnabled
    ? {
        NimBusIdentity__ConnectionString: 'webapp-sql-connection'
        NimBusIdentity__Bootstrap__Password: 'webapp-identity-admin-password'
      }
    : {},
  empty(alertWebhookSigningKey) ? {} : { NimBus__Alerts__Webhook__SigningKey: 'webapp-alert-webhook-signing-key' },
  alertMailEnabled && !empty(alertMailSmtpPassword) ? { NimBus__Alerts__Mail__Smtp__Password: 'webapp-alert-mail-smtp-password' } : {})

module webAppSecrets 'templates/appSecrets.bicep' = {
  name: 'WebAppSecretsDeploy'
  scope: resourceGroup(keyVaultSubscriptionId, keyVaultResourceGroup)
  params: {
    vaultName: usesKeyVault ? keyVaultName : ''
    secretValues: webAppSecretValues
    settingSecretNames: webAppSecretSettingNames
  }
}
// The WebApp's Entra ID sign-in config (AzureAd__*), the platform-admin grants
// (Authorization__*) and the optional portal
// deep-link config (ServiceBusManagement__*) are set out of band — this template
// creates no app registration, so it cannot produce them. appSettings deployment
// is a FULL REPLACE, so without carrying the current values forward every re-run
// would wipe them and take authentication down. They flow through the secure
// settings object because AzureAd__ClientSecret must stay out of deployment
// history; template-managed settings win on any future key collision.
// NimBusIdentity__* and NimBus__* are carried forward the same way, whatever this
// deployment's identity, alert or storage parameters: a redeploy without identity options
// must keep NimBusIdentity__ConnectionString (the WebApp does not start without a sign-in
// method), and NimBus__Retention__* is the only switch for SQL Server cleanup. They may hold
// secrets (the identity connection string and bootstrap password, alert signing key and SMTP
// password, operator-set SMTP passwords), so they also travel in the secure object. A key the
// template sets in this deployment is left out here and takes the template's value: plain keys
// through templateManagedKeys, secure keys because they follow preservedExistingSettings in
// the union below. NimBus__Mcp__* stays on its plain path (preservedOperatorAppSettings), so
// it is excluded here to keep every key single.
var existingAppSettings = webAppExists ? list(resourceId('Microsoft.Web/sites/config', managementWebAppName, 'appsettings'), '2022-03-01').properties : {}
var preservedExistingSettings = toObject(
  filter(
    items(existingAppSettings),
    s => startsWith(s.key, 'AzureAd__') || startsWith(s.key, 'ServiceBusManagement__') || startsWith(s.key, 'Authorization__') || ((startsWith(s.key, 'NimBusIdentity__') || startsWith(s.key, 'NimBus__')) && !startsWith(s.key, 'NimBus__Mcp__') && !contains(templateManagedKeys, s.key))),
  s => s.key,
  s => s.value)

// Template-managed secrets win over a preserved setting of the same name.
var webAppSecretSettings = union(preservedExistingSettings, coreWebAppSecretSettings, webAppSecrets.outputs.settings)

var developmentDiagnosticSettings = isDevelopmentEnvironment ? [
  {
    name: 'ASPNETCORE_DETAILEDERRORS'
    value: 'true'
  }
  {
    name: 'ASPNETCORE_CAPTURESTARTUPERRORS'
    value: 'true'
  }
] : []

var webappsettings = concat(baseWebAppSettings, developmentDiagnosticSettings)

// Every app-setting key this template owns. Derived from the FINAL template-owned
// array so the exclusion below cannot miss a key, and written generically rather
// than as a literal comparison so it also hardens the documented "template wins
// on any key collision" rule above.
var templateManagedKeys = map(webappsettings, managed => managed.name)

// Operator-tuned rate limits (RateLimiting__*) are set out of band from the
// portal / az CLI, like the auth settings above, and appSettings deployment is a
// FULL REPLACE — without this a re-run silently restores the shipped defaults.
// Unlike the auth settings these are not secrets, so they travel in the plain
// settings array and stay visible in deployment history. Excluding the
// template-managed keys keeps the final array free of duplicate names, which
// Azure does not define behaviour for. map()/filter() rather than a
// for-expression: existingAppSettings comes from the runtime list() call, and a
// for-expression's collection must be calculable at deployment start (BCP178).
// The operator MCP endpoint's settings (NimBus__Mcp__*: Enabled, the MCP resource's
// Entra app registration, allowed origins) follow the same rule: this template
// creates no app registration, so they are set out of band once it exists and
// must survive a redeploy. None of them is a secret. So does the REST API's CORS
// allow-list (Cors__AllowedOrigins__*), which only the operator knows.
var preservedOperatorAppSettings = map(
  filter(
    items(existingAppSettings),
    setting => (startsWith(setting.key, 'RateLimiting__') || startsWith(setting.key, 'NimBus__Mcp__') || startsWith(setting.key, 'Cors__')) && !contains(templateManagedKeys, setting.key)),
  preserved => {
    name: preserved.key
    value: preserved.value
  })

var webappsettingsFinal = concat(webappsettings, preservedOperatorAppSettings)

module webAppModule 'templates/webApp.bicep' = {
  name: 'webAppDeploy${networkValidation}${storageValidation}${sqlAuthValidation}'
  params: {
    appName:managementWebAppName
    appServicePlanId:'/subscriptions/${subscription().subscriptionId}/resourceGroups/${resourceGroup().name}/providers/Microsoft.Web/serverfarms/${appServicePlanName}'
    location:effectiveWebAppLocation
    alwaysOn: alwaysOnEnabled
    settings:webappsettingsFinal
    secretSettings: webAppSecretSettings
    virtualNetworkSubnetId: managementSubnetId
    publicNetworkAccess: publicAccess
  }
}

// Operators reach the WebApp (and the runner its scm site) through this endpoint once
// public access is off. The data-service endpoints it depends on were created by
// deploy.core.bicep, which runs first.
module peWebApp 'templates/privateEndpoint.bicep' = if (isPrivate) {
  name: 'peWebAppDeploy'
  params: {
    name: 'pe-${managementWebAppName}-sites'
    location: effectivePrivateEndpointLocation
    subnetId: privateEndpointSubnetId
    privateLinkServiceId: webAppModule.outputs.id
    groupId: 'sites'
    privateDnsZoneIds: privateDnsMode == 'external' ? [] : [sitesDnsZoneId]
    tags: {
      'nimbus-deployment': '${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'
    }
  }
}

//##############################################
// WebApp: RBAC role assignments
//##############################################

module webAppRoleAssignments 'templates/roleAssignments.bicep' = {
  name: 'webAppRoleAssignmentsDeploy'
  params: {
    serviceBusNamespaceName: sbNamespace
    cosmosAccountName: hasCosmos ? cosmosAccountName : ''
    principalId: webAppModule.outputs.identity
    storageProvider: hasCosmos ? 'cosmos' : 'sqlserver'
    grantCosmosControlPlaneAccess: hasCosmos
    // The event logs endpoint queries Application Insights as the site's managed identity.
    appInsightsName: appInsightsName
    grantAppInsightsQueryAccess: !empty(appInsightsAppId)
    // Microsoft documents Reader on a workspace-based component as enough in resource-context
    // mode. Log Analytics Reader on the workspace is added as well until that is confirmed
    // for the WebApp's query path (docs/azure-requirements.md).
    logAnalyticsWorkspaceName: grantsWorkspaceReader && !empty(appInsightsAppId) ? last(componentWorkspaceSegments) : ''
    grantCostManagementReader: costVisibility == 'on'
  }
}

//##############################################
// WebApp: diagnostic setting (production hardening part 1)
//##############################################

module webAppDiagnostics 'templates/diagnostics/siteDiagnostics.bicep' = {
  name: 'WebAppDiagnosticsDeploy'
  params: {
    siteName: webAppModule.outputs.name
    kind: 'webapp'
    workspaceId: diagnosticsWorkspaceId
    level: monitorDiagnostics == 'all' ? 'all' : 'audit'
  }
}

//##############################################
// WebApp: platform alerts (production hardening part 2)
//##############################################

// An action group from monitorAlertEmail is created by deploy.core.bicep, which runs first.
module webAppAlerts 'templates/webAppAlerts.bicep' = if (alertsEnabled) {
  name: 'WebAppAlertsDeploy'
  params: {
    namePrefix: alertNamePrefix
    webAppName: webAppModule.outputs.name
    thresholds: alertThresholds
    actionGroupIds: alertActionGroupIds
  }
}

//##############################################
// WebApp: Key Vault access (production hardening part 3)
//##############################################

module webAppKeyVaultAccess 'templates/keyVaultAccess.bicep' = if (usesKeyVault) {
  name: 'WebAppKeyVaultAccessDeploy'
  scope: resourceGroup(keyVaultSubscriptionId, keyVaultResourceGroup)
  params: {
    vaultName: keyVaultName
    principalId: webAppModule.outputs.identity
  }
}
