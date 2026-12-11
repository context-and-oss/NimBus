param serviceBusNamespaceName string
param cosmosAccountName string = ''
param principalId string

@allowed([
  'cosmos'
  'sqlserver'
])
param storageProvider string = 'cosmos'

// When the resolver runs on Flex Consumption, it needs identity-based access to
// the function-app storage account: the AzureWebJobsStorage host runtime AND the
// deployment package container (functionAppConfig.deployment.storage with
// SystemAssignedIdentity). Storage Blob Data Owner is the documented minimum for
// identity-based host storage — the host key store lives in blobs.
param funcStorageAccountName string = ''
param grantFuncStorageBlobAccess bool = false

// The management WebApp needs ARM control-plane access to list and delete orphaned
// containers. Resolver and adapter deployments leave this disabled.
param grantCosmosControlPlaneAccess bool = false

// The management WebApp's event logs endpoint queries Application Insights with its
// managed identity. Resolver and adapter deployments leave this disabled.
param appInsightsName string = ''
param grantAppInsightsQueryAccess bool = false

// Optional Azure Cost Management visibility (Spec 055). Only enabled for the management
// WebApp when the operator opts in with costVisibility='on'. Scoped to the resource group.
param grantCostManagementReader bool = false

// ----------------------------------------------------------------------------
// Service Bus Data Owner — required regardless of storage provider so the
// resolver identity can receive and complete messages via managed identity.
// ----------------------------------------------------------------------------

var serviceBusDataOwnerRoleId = '090c5cfd-751d-490a-894a-3ce6f1109419'

resource serviceBusNamespace 'Microsoft.ServiceBus/namespaces@2022-01-01-preview' existing = {
  name: serviceBusNamespaceName
}

resource serviceBusRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(serviceBusNamespace.id, principalId, serviceBusDataOwnerRoleId)
  scope: serviceBusNamespace
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataOwnerRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

// ----------------------------------------------------------------------------
// Cosmos DB Built-in Data Contributor — only when the active provider is Cosmos.
// Azure SQL has no Azure RBAC data-plane role: a provisioned SQL server's apps sign in
// as contained database users for their managed identities, which nb creates after the
// deployment (docs/deployment.md), or with the admin login on the 'password' path.
// ----------------------------------------------------------------------------

var cosmosDataContributorRoleId = '00000000-0000-0000-0000-000000000002'

resource cosmosAccount 'Microsoft.DocumentDB/databaseAccounts@2022-05-15' existing = if (storageProvider == 'cosmos') {
  name: cosmosAccountName
}

resource cosmosRoleAssignment 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2022-05-15' = if (storageProvider == 'cosmos') {
  parent: cosmosAccount
  name: guid(cosmosAccount.id, principalId, cosmosDataContributorRoleId)
  properties: {
    roleDefinitionId: '${cosmosAccount.id}/sqlRoleDefinitions/${cosmosDataContributorRoleId}'
    principalId: principalId
    scope: cosmosAccount.id
  }
}

// Cosmos DB Operator permits control-plane management without exposing account keys.
// Scope it to NimBus's database so the WebApp cannot manage the account or other databases.
var cosmosOperatorRoleId = '230815da-be43-4aae-9cb4-875f7bd000aa'

resource cosmosDatabase 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2022-05-15' existing = if (storageProvider == 'cosmos' && grantCosmosControlPlaneAccess) {
  parent: cosmosAccount
  name: 'MessageDatabase'
}

resource cosmosOperatorRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (storageProvider == 'cosmos' && grantCosmosControlPlaneAccess) {
  name: guid(cosmosDatabase.id, principalId, cosmosOperatorRoleId)
  scope: cosmosDatabase
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', cosmosOperatorRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

// ----------------------------------------------------------------------------
// Storage Blob Data Owner on the function storage account — only when the
// resolver runs on Flex Consumption (which uses SystemAssignedIdentity for both
// AzureWebJobsStorage and the app-package container).
// ----------------------------------------------------------------------------

var storageBlobDataOwnerRoleId = 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b'

resource funcStorageAccount 'Microsoft.Storage/storageAccounts@2021-09-01' existing = if (grantFuncStorageBlobAccess) {
  name: funcStorageAccountName
}

resource funcStorageBlobRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (grantFuncStorageBlobAccess) {
  name: guid(funcStorageAccount.id, principalId, storageBlobDataOwnerRoleId)
  scope: funcStorageAccount
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataOwnerRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

// ----------------------------------------------------------------------------
// Reader on the Application Insights component — only for the management WebApp.
// The query API (api.applicationinsights.io) stopped accepting API keys on
// 2026-03-31. A Microsoft Entra query needs Microsoft.Insights/components/query/read,
// and Reader is the role Microsoft documents for it. Scoped to the component, it
// reads that one resource and its telemetry, nothing else.
// ----------------------------------------------------------------------------

var readerRoleId = 'acdd72a7-3385-48ef-bd42-f606fba81ae7'

resource appInsightsComponent 'Microsoft.Insights/components@2020-02-02' existing = if (grantAppInsightsQueryAccess) {
  name: appInsightsName
}

resource appInsightsReaderRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (grantAppInsightsQueryAccess) {
  name: guid(appInsightsComponent.id, principalId, readerRoleId)
  scope: appInsightsComponent
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', readerRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

// ----------------------------------------------------------------------------
// Log Analytics Reader on the workspace behind a workspace-based Application
// Insights component — only for the management WebApp, and only when that
// workspace is in this resource group. Belt and braces next to Reader on the
// component: Microsoft documents the component grant as enough in resource-context
// mode, which NimBus's own workspace uses, but that is not yet verified for the
// WebApp's query path.
// ----------------------------------------------------------------------------

param logAnalyticsWorkspaceName string = ''

var logAnalyticsReaderRoleId = '73c42c96-874c-492b-b04d-ab87d138a893'

resource logAnalyticsWorkspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = if (!empty(logAnalyticsWorkspaceName)) {
  name: logAnalyticsWorkspaceName
}

resource logAnalyticsReaderRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(logAnalyticsWorkspaceName)) {
  name: guid(logAnalyticsWorkspace.id, principalId, logAnalyticsReaderRoleId)
  scope: logAnalyticsWorkspace
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', logAnalyticsReaderRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

// ----------------------------------------------------------------------------
// Cost Management Reader on this resource group — opt-in only for the management
// WebApp (Spec 055). Note that Microsoft's built-in Cost Management Reader role
// also includes Microsoft.Support/*; scoped to the resource group so the WebApp
// cannot query costs across the subscription.
// ----------------------------------------------------------------------------

var costManagementReaderRoleId = '72fafb9e-0641-4937-9268-a91bfd8191a3'

resource costManagementReaderRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (grantCostManagementReader) {
  name: guid(resourceGroup().id, principalId, costManagementReaderRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', costManagementReaderRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}
