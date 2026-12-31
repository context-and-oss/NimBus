// Provisions an Azure SQL server + database for the NimBus message store.
// Default tier S0 — adequate for typical message volumes; tune up via param for
// production scale.

param serverName string
param databaseName string
param location string

// The SQL admin login and password. Used only while SQL authentication is on: a server
// created with an Entra administrator and entraOnly accepts no SQL login.
param administratorLogin string = ''
@secure()
param administratorPassword string = ''

// The server's Entra administrator. Empty declares no
// administrators block, as raw Bicep deployments did before; the nb CLI always passes one.
param entraAdminObjectId string = ''
param entraAdminLogin string = ''
@allowed([
  ''
  'User'
  'Group'
  'Application'
])
param entraAdminPrincipalType string = ''
param entraAdminTenantId string = ''

// Entra authentication only. A new server takes it at creation; an existing server is
// switched by 'az sql server ad-only-auth enable' (nb --sql-entra-only), and nb then passes
// the state it read so the template never changes it. The administrators block names the
// value only when it is true: Azure refuses an update of an existing server that names it
// false ("Invalid value given for parameter AzureADOnlyAuthentication"), and a server whose
// block leaves it out keeps accepting SQL logins.
param entraOnly bool = false

// Deploy the database resource. Set to false for an existing database so an incremental
// deployment leaves its SKU, max size, elastic pool, serverless pause, zone redundancy
// and licence untouched. Raw Bicep users who omit it keep the existing behaviour.
param deployDatabase bool = true

@allowed([
  'Basic'
  'S0'
  'S1'
  'S2'
  'S3'
  'S4'
])
param skuName string = 'S0'

// 'Disabled' only in the private network state.
@allowed([
  'Enabled'
  'Disabled'
])
param publicNetworkAccess string = 'Enabled'

// Subnets the server admits through virtual network rules ({ name, subnetId }): the apps'
// integration subnets in the public network state. Each needs the Microsoft.Sql service
// endpoint. No allow-all-Azure firewall rule is declared in any state.
param virtualNetworkRules array = []

var hasEntraAdministrator = !empty(entraAdminObjectId)
var sqlAuthenticationEnabled = !hasEntraAdministrator || !entraOnly

resource sqlServer 'Microsoft.Sql/servers@2023-08-01-preview' = {
  name: serverName
  location: location
  properties: {
    administratorLogin: sqlAuthenticationEnabled ? administratorLogin : null
    administratorLoginPassword: sqlAuthenticationEnabled ? administratorPassword : null
    administrators: hasEntraAdministrator ? union({
      administratorType: 'ActiveDirectory'
      login: empty(entraAdminLogin) ? entraAdminObjectId : entraAdminLogin
      sid: entraAdminObjectId
    }, entraOnly ? {
      azureADOnlyAuthentication: true
    } : {}, empty(entraAdminPrincipalType) ? {} : {
      principalType: entraAdminPrincipalType
    }, empty(entraAdminTenantId) ? {} : {
      tenantId: entraAdminTenantId
    }) : null
    minimalTlsVersion: '1.2'
    publicNetworkAccess: publicNetworkAccess
  }
}

resource vnetRules 'Microsoft.Sql/servers/virtualNetworkRules@2023-08-01-preview' = [for rule in virtualNetworkRules: {
  parent: sqlServer
  name: rule.name
  properties: {
    virtualNetworkSubnetId: rule.subnetId
    ignoreMissingVnetServiceEndpoint: false
  }
}]

resource sqlDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' = if (deployDatabase) {
  parent: sqlServer
  name: databaseName
  location: location
  sku: {
    name: skuName
  }
}

output id string = sqlServer.id
output serverFqdn string = sqlServer.properties.fullyQualifiedDomainName
output databaseName string = databaseName
