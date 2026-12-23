// Sample parameters for a dev deployment of the NimBus core infrastructure.
// Deploy with (Azure CLI >= 2.53.0, Bicep CLI >= 0.22.6):
//   az deployment group create \
//     --resource-group rg-nimbus-dev \
//     --template-file ../deploy.core.bicep \
//     --parameters deploy.core.dev.bicepparam
// See docs/deployment.md ("Raw Bicep") for the full self-service walkthrough.
using '../deploy.core.bicep'

// Woven into every resource name: {type}-{solutionId}-{environment}[-suffix].
// Keep both lowercase alphanumeric. The Functions storage account name
// 'st{solutionId}{environment}func' must stay within 24 characters.
param solutionId = 'nimbus'
param environment = 'dev'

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

// Region for net-new resources. Existing resources must keep their region —
// pass the per-resource *Location override params if yours differ.
param locationParam = 'westeurope'

// Dev relies on the defaults:
//   storageProvider   = 'cosmos'
//   resolverPlan      = 'FlexConsumption'  (FC1, scale-to-zero Linux)
//   managementPlanSku = ''                 -> 'B1' for dev/development
//
// Resolver capacity (see docs/throughput-tuning.md):
//   resolverMaxConcurrentSessions    = 16   (1-200 Service Bus sessions per instance; template-owned host override)
//   resolverMaxInstances             = 0    (ElasticPremium only; 0 = no per-app cap, max 10)
//   resolverFlexMaximumInstanceCount = 100  (FlexConsumption only; 1-1000)

// Azure Monitor cost guardrails (see docs/deployment.md#azure-monitor):
//   monitorDailyQuotaGb       = '0.5'  (recommended dev/demo cap: '0.25'-'0.5' GB/day; '' = unchanged, '-1' = unlimited)
//   monitorSamplingPercentage = -1     (0-100 Application Insights ingestion sampling; -1 = unchanged/100%)
param monitorDailyQuotaGb = '0.5'
