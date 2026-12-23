// Sample parameters for a production deployment of the NimBus core infrastructure.
// Deploy with (Azure CLI >= 2.53.0, Bicep CLI >= 0.22.6):
//   az deployment group create \
//     --resource-group rg-nimbus-prod \
//     --template-file ../deploy.core.bicep \
//     --parameters deploy.core.prod.bicepparam
// See docs/deployment.md ("Raw Bicep") for the full self-service walkthrough.
using '../deploy.core.bicep'

param solutionId = 'nimbus'
param environment = 'prod'

// Optional: the WebApp's Environment app setting, when it differs from the environment above.
// The alert default follows it too. Keep the same value in the core and the WebApp parameters.
// param environmentSetting = 'prod'

// Endpoint id of the central resolver. Must match the compiled-in constant
// (src/NimBus.Core/Constants.cs: ResolverId = 'Resolver').
param resolverId = 'Resolver'

// Elastic Premium only: the Resolver's content share name is derived from the resource
// group and app, and is stable across deployments (uniqueDeploy is deprecated and ignored,
// so it is not set here). A Resolver first deployed with an older template keeps its code
// only if you pass its current WEBSITE_CONTENTSHARE app setting:
//   --parameters existingResolverContentShare=<current share name>

param locationParam = 'westeurope'

// Production pins its choices explicitly instead of relying on defaults.
// NOTE: Azure cannot convert a plan between ElasticPremium (Windows) and
// FlexConsumption (Linux) in place — pick once, or delete the resolver
// Function App AND the core plan before switching.
param resolverPlan = 'FlexConsumption' // or 'ElasticPremium' (EP1, Windows)
param managementPlanSku = 'S1'
param storageProvider = 'cosmos' // or 'sqlserver' (+ sqlMode, then sqlAdmin* for provision or sqlConnectionString for external)

// Resolver capacity. The session count is a template-owned host override and
// wins over host.json. The instance ceiling is plan-specific: only the
// parameter matching resolverPlan above takes effect.
param resolverMaxConcurrentSessions = 16 // 1-200 Service Bus sessions per instance
param resolverFlexMaximumInstanceCount = 100 // FlexConsumption: 1-1000
// param resolverMaxInstances = 4            // ElasticPremium: 0 = no per-app cap, max 10

// Azure Monitor and secrets (docs/deployment.md, docs/slos.md). The defaults create a Log
// Analytics workspace with 'audit' diagnostic settings, turn the platform alerts on unless the environment setting is dev,
// and keep the deployment secrets in kv-{solutionId}-{environment}. Pass the same values to
// deploy.webapp.bicep.
// param monitorDiagnostics = 'audit'                  // off | audit | all
// param monitorRetentionDays = 30
// param monitorDailyQuotaGb = '5'                     // daily ingestion cap in GB (e.g. '0.25'-'0.5' dev/demo, '1'+ prod, '-1' unlimited; '' = keep existing)
// param monitorSamplingPercentage = 100               // 0-100 Application Insights ingestion sampling (-1 = keep existing/100%)
// param monitorAlertEmail = 'platform-ops@example.com'
// param monitorAlertThresholds = { resolverBacklog: 5000 }
// param keyVault = 'create'                           // or 'none'; keyVaultId for your own vault
