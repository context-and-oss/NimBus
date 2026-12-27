#pragma warning disable CA1707, CA2007
#pragma warning disable ASPIREPIPELINES001
#pragma warning disable ASPIREPIPELINES002
#pragma warning disable ASPIREPIPELINES003

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.AspireHosting.Tests;

/// <summary>
/// Publish/deploy mode (<c>builder.ExecutionContext.IsPublishMode</c>) behavior of <c>AddNimBus</c>:
/// skipping local-only resources, binding the existing Azure Service Bus namespace with RBAC,
/// configuring <c>WithAzureDeployment</c>, and hooking into Aspire 17's deployment pipeline.
/// </summary>
[TestClass]
public sealed class NimBusPublishDeployTests
{
    private const string PlatformAssembly = @"C:\repo\Contracts\bin\Release\net10.0\Acme.Orders.Contracts.dll";
    private const string PlatformType = "Acme.Orders.Contracts.OrdersPlatform";

    [TestMethod]
    public void AddNimBus_InPublishMode_SkipsAllLocalOnlyResources_AndAddsExistingAzureServiceBus()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");

        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);

        Assert.IsTrue(nimbus.Resource.IsPublishMode);
        Assert.IsNull(nimbus.Resource.Emulator);
        Assert.IsNull(nimbus.Resource.Topology);
        Assert.IsNull(nimbus.Resource.Resolver);
        Assert.IsNull(nimbus.Resource.WebApp);
        Assert.IsNull(nimbus.Resource.Store);

        var names = builder.Resources.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var forbidden in new[]
                 {
                     "nimbus-servicebus-emulator", "nimbus-sql", "nimbus-db",
                     "nimbus-topology", "nimbus-resolver", "nimbus-webapp", "nimbus-mailpit",
                 })
        {
            Assert.IsFalse(names.Contains(forbidden), $"Local-only resource '{forbidden}' must not be added in publish mode.");
        }

        var sb = builder.Resources.OfType<AzureServiceBusResource>().Single(r => r.Name == "nimbus-servicebus");
        Assert.AreSame(sb, nimbus.Resource.ServiceBus.Resource);
        var existing = sb.Annotations.OfType<ExistingAzureResourceAnnotation>().Single();
        Assert.AreEqual("sb-acme-prod", existing.Name);
        Assert.IsNull(existing.ResourceGroup);
        Assert.IsTrue(builder.Resources.OfType<AzureEnvironmentResource>().Any(), "AddAzureServiceBus ensures AzureEnvironmentResource is present.");
    }

    [TestMethod]
    public void WithAzureDeployment_UpdatesExistingServiceBusAnnotation_BeforeOrAfterAddEndpoint()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "staging");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        builder.AddExecutable("publisher", "dotnet", ".").WithReference(nimbus, o => o.Endpoint("StorefrontEndpoint"));

        nimbus.WithAzureDeployment(o =>
        {
            o.SolutionId = "contoso";
            o.Environment = "uat";
            o.ResourceGroup = "rg-contoso-nimbus";
            o.ResourceNamePostfix = "v2";
        });

        var sb = builder.Resources.OfType<AzureServiceBusResource>().Single(r => r.Name == "nimbus-servicebus");
        var existing = sb.Annotations.OfType<ExistingAzureResourceAnnotation>().Single();
        Assert.AreEqual("sb-contoso-uat-v2", existing.Name);
        Assert.AreEqual("rg-contoso-nimbus", existing.ResourceGroup);

        // Explicit ServiceBusNamespaceName overrides the derived name.
        nimbus.WithAzureDeployment(o => o.ServiceBusNamespaceName = "sb-custom-premium");
        existing = sb.Annotations.OfType<ExistingAzureResourceAnnotation>().Single();
        Assert.AreEqual("sb-custom-premium", existing.Name);
    }

    [TestMethod]
    public async Task WithReference_InPublishMode_WiresManagedIdentityServiceBus_RbacRoles_AndNoLocalTopologyWait()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);

        var endpoint = builder.AddExecutable("publisher", "dotnet", ".").WithReference(nimbus, o => o.Endpoint("StorefrontEndpoint"));

        var env = await AppModel.EnvironmentOf(endpoint.Resource);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", env["ConnectionStrings__servicebus"]);
        Assert.AreEqual("{nimbus-servicebus.outputs.serviceBusEndpoint}", nimbus.Resource.ServiceBus.Resource.ConnectionStringExpression.ValueExpression);
        Assert.AreEqual("{nimbus-servicebus.outputs.serviceBusHostName}", env["AzureWebJobsServiceBus__fullyQualifiedNamespace"]);
        Assert.IsFalse(env.ContainsKey("AzureWebJobsServiceBus"), "Publish mode must use Managed Identity __fullyQualifiedNamespace, not SAS AzureWebJobsServiceBus.");
        Assert.IsFalse(endpoint.Resource.Annotations.OfType<WaitAnnotation>().Any(), "Publish mode endpoints must not wait on a local topology tool.");

        var roleAnnotation = endpoint.Resource.Annotations.OfType<RoleAssignmentAnnotation>().Single();
        Assert.AreSame<IResource>(nimbus.Resource.ServiceBus.Resource, roleAnnotation.Target);
        Assert.IsEmpty(roleAnnotation.Roles, "The app gets roles on its endpoint's topic and subscriptions, none on the namespace.");
    }

    [TestMethod]
    public async Task AddEndpoint_InPublishMode_AddsProjectAndWiresServiceBusAndRbac()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var project = Path.Combine(Path.GetTempPath(), $"nimbus-pub-ep-{Guid.NewGuid():N}", "Publisher.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        try
        {
            var endpoint = nimbus.AddEndpoint("publisher", project, o => o.Endpoint("StorefrontEndpoint"));

            Assert.AreEqual("publisher", endpoint.Resource.Name);
            var env = await AppModel.EnvironmentOf(endpoint.Resource);
            Assert.AreEqual("{nimbus-servicebus.connectionString}", env["ConnectionStrings__servicebus"]);
            Assert.AreEqual("{nimbus-servicebus.outputs.serviceBusHostName}", env["AzureWebJobsServiceBus__fullyQualifiedNamespace"]);
            Assert.IsTrue(endpoint.Resource.Annotations.OfType<RoleAssignmentAnnotation>().Any());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(project)!, recursive: true);
        }
    }

    [TestMethod]
    public async Task WithReferenceDatabase_InPublishMode_ThrowsWithoutExplicitStore_AndWorksWithExplicitSqlStore()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var endpoint = builder.AddExecutable("billing", "dotnet", ".");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => endpoint.WithReference(nimbus, o => o.Endpoint("BillingEndpoint").Database()));
        StringAssert.Contains(ex.Message, "VNet", StringComparison.Ordinal);

        var explicitDb = builder.AddConnectionString("app-sql");
        nimbus.WithSqlServerStore(explicitDb);
        endpoint.WithReference(nimbus, o => o.Endpoint("BillingEndpoint").Database());

        var env = await AppModel.EnvironmentOf(endpoint.Resource);
        Assert.AreEqual("{app-sql.connectionString}", env["ConnectionStrings__nimbus"]);
        Assert.IsTrue(AppModel.WaitsFor(endpoint.Resource, "app-sql"));

        // Clearing back to null while a database consumer is attached is rejected.
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithSqlServerStore());
    }

    [TestMethod]
    public void LocalOnlyFluentMethods_AreSafeNoOpsInPublishMode()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");

        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithMcp()
            .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
            .WithAlertMail()
            .WithServiceBusEmulator(port: 5672)
            .WithSqlServerStore()
            .WithWebApp(_ => Assert.Fail("Local WebApp callback must not run in publish mode."))
            .WithResolver(_ => Assert.Fail("Local Resolver callback must not run in publish mode."));

        Assert.IsFalse(builder.Resources.Any(r => r.Name is "nimbus-mailpit" or "nimbus-servicebus-emulator" or "nimbus-sql" or "nimbus-db"));
        Assert.AreEqual(NimBusStoreProvider.SqlServer, nimbus.Resource.StoreProvider);
    }

    [TestMethod]
    public void AdoptingLocalRuntimeResources_ThrowsClearErrorInPublishMode()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var dummy = builder.AddExecutable("custom", "dotnet", ".")
            .WithHttpsEndpoint(name: "https")
            .WithHttpEndpoint(name: "http");

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithTopology(dummy));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithResolver(dummy));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithWebApp(dummy));
    }

    [TestMethod]
    public async Task WithServiceBus_InPublishMode_ReplacesDefaultAzureServiceBus_AndRewiresExistingEndpoints()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var endpoint = builder.AddExecutable("publisher", "dotnet", ".").WithReference(nimbus, o => o.Endpoint("StorefrontEndpoint"));
        var customSb = builder.AddConnectionString("custom-sb");

        nimbus.WithServiceBus(customSb);

        Assert.IsFalse(builder.Resources.OfType<AzureServiceBusResource>().Any(r => r.Name == "nimbus-servicebus"));
        Assert.IsTrue(builder.Resources.OfType<AzureEnvironmentResource>().Any(), "Shared AzureEnvironmentResource stays.");
        Assert.IsFalse(endpoint.Resource.Annotations.OfType<RoleAssignmentAnnotation>().Any());

        var env = await AppModel.EnvironmentOf(endpoint.Resource);
        Assert.AreEqual("{custom-sb.connectionString}", env["ConnectionStrings__servicebus"]);
        Assert.AreEqual("{custom-sb.connectionString}", env["AzureWebJobsServiceBus"]);
        Assert.IsFalse(env.ContainsKey("AzureWebJobsServiceBus__fullyQualifiedNamespace"));
    }

    [TestMethod]
    public void WithAzureDeployment_ValidationErrors_LeaveStackUnchanged()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var password = builder.AddParameter("admin-pwd", secret: true);
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithAzureDeployment(o => o.SolutionId = "valid");

        // Cosmos + CreateNetwork = true
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o =>
        {
            o.SolutionId = "mutated";
            o.StorageProvider = NimBusStoreProvider.CosmosDb;
            o.CreateNetwork = true;
        }));
        Assert.AreEqual("valid", nimbus.Resource.AzureDeployment.SolutionId, "Rejected call must not mutate options.");

        // VnetAddressPrefix without CreateNetwork
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o =>
        {
            o.CreateNetwork = false;
            o.VnetAddressPrefix = "10.50.0.0/22";
        }));

        // Identity without email / password / SQL
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o => o.Auth = NimBusAzureAuthMode.Identity));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o =>
        {
            o.Auth = NimBusAzureAuthMode.Identity;
            o.IdentityAdminEmail = "admin@acme.test";
        }));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o =>
        {
            o.StorageProvider = NimBusStoreProvider.CosmosDb;
            o.Auth = NimBusAzureAuthMode.Identity;
            o.IdentityAdminEmail = "admin@acme.test";
            o.IdentityAdminPassword = password;
        }));

        // Admin OIDs without EntraAuto
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o =>
        {
            o.Auth = NimBusAzureAuthMode.None;
            o.AdminUserObjectIds.Add("00000000-0000-0000-0000-000000000001");
        }));

        // PlatformFeed without PlatformPackage
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o => o.PlatformFeed = "https://feed.example/v3/index.json"));

        // Invalid postfix
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithAzureDeployment(o => o.ResourceNamePostfix = "bad_postfix!"));
    }

    [TestMethod]
    public void PipelineConfiguration_OrdersPlatformStepBetweenProvisioningContextAndServiceBus_AndOutOfPublish()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var sb = builder.Resources.OfType<AzureServiceBusResource>().Single(r => r.Name == "nimbus-servicebus");

        Assert.IsTrue(nimbus.Resource.Annotations.OfType<PipelineStepAnnotation>().Any());
        Assert.IsTrue(nimbus.Resource.Annotations.OfType<PipelineConfigurationAnnotation>().Any());

        var platformStep = NimBusDeploymentPipeline.CreatePlatformStep(nimbus.Resource);
        Assert.AreEqual("deploy-nimbus-platform", platformStep.Name);
        CollectionAssert.Contains(platformStep.Tags, WellKnownPipelineTags.ProvisionInfrastructure);
        CollectionAssert.Contains(platformStep.DependsOnSteps, WellKnownPipelineSteps.DeployPrereq);
        CollectionAssert.Contains(platformStep.RequiredBySteps, WellKnownPipelineSteps.Deploy);
        CollectionAssert.DoesNotContain(platformStep.RequiredBySteps, WellKnownPipelineSteps.Publish);

        // Simulate Aspire's pipeline configuration pass.
        var createContextStep = new PipelineStep { Name = NimBusDeploymentPipeline.AzureProvisioningContextStepName, Action = _ => Task.CompletedTask };
        var provisionSbStep = new PipelineStep
        {
            Name = "provision-nimbus-servicebus",
            Resource = sb,
            Tags = [WellKnownPipelineTags.ProvisionInfrastructure],
            Action = _ => Task.CompletedTask,
        };
        var endpoint = builder.AddExecutable("publisher", "dotnet", ".");
        var identity = new AzureUserAssignedIdentityResource("publisher-identity");
        var roleAssignment = new AzureRoleAssignmentResource("publisher-roles-nimbus-servicebus", sb, endpoint.Resource, identity, _ => { });
        var provisionRolesStep = new PipelineStep
        {
            Name = "provision-publisher-roles-nimbus-servicebus",
            Resource = roleAssignment,
            Tags = [WellKnownPipelineTags.ProvisionInfrastructure],
            Action = _ => Task.CompletedTask,
        };
        var publishStep = new PipelineStep { Name = WellKnownPipelineSteps.Publish, Action = _ => Task.CompletedTask };

        using var app = builder.Build();
        var model = new DistributedApplicationModel(builder.Resources);
        var configContext = new PipelineConfigurationContext
        {
            Services = app.Services,
            Steps = [createContextStep, platformStep, provisionSbStep, provisionRolesStep, publishStep],
            Model = model,
        };

        NimBusDeploymentPipeline.ConfigurePipeline(nimbus.Resource, configContext);

        CollectionAssert.Contains(platformStep.DependsOnSteps, createContextStep.Name);
        CollectionAssert.Contains(provisionSbStep.DependsOnSteps, platformStep.Name);
        CollectionAssert.Contains(provisionRolesStep.DependsOnSteps, platformStep.Name);
        CollectionAssert.DoesNotContain(publishStep.DependsOnSteps, platformStep.Name);
    }

    [TestMethod]
    public void BuildSetupInvocation_DefaultsToSql_CreateNetwork_CreateRg_EntraAuto_AndLocalAssembly()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);

        var invocation = nimbus.Resource.AzureDeployment.BuildSetupInvocation(
            nimbus.Resource,
            builder.Configuration,
            "Production",
            resourceGroup: "rg-acme-prod",
            location: "westeurope",
            resolvedIdentityPassword: null);

        Assert.AreEqual("dotnet", invocation.FileName);
        Assert.AreEqual("acme", invocation.SolutionId);
        Assert.AreEqual("prod", invocation.Environment);
        Assert.AreEqual("sb-acme-prod", invocation.ServiceBusNamespace);
        Assert.AreEqual("https://webapp-acme-prod-management.azurewebsites.net", invocation.WebAppUrl);
        Assert.AreEqual("func-acme-prod-resolver", invocation.ResolverName);
        Assert.IsEmpty(invocation.EnvironmentVariables);

        CollectionAssert.AreEqual(
            new[]
            {
                "tool", "exec", "Akaule.NimBus.CommandLine@5.14.0", "--",
                "setup",
                "--solution-id", "acme",
                "--environment", "prod",
                "--resource-group", "rg-acme-prod",
                "--yes",
                "--location", "westeurope",
                "--create-resource-group",
                "--storage-provider", "sqlserver",
                "--create-network",
                "--auth", "entra-auto",
                "--assembly", PlatformAssembly,
                "--platform", PlatformType,
            },
            invocation.Arguments.ToArray());
    }

    [TestMethod]
    public void BuildSetupInvocation_SupportsCosmos_PlatformPackage_IdentityPasswordViaEnvOnly_AndCliPathOverride()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "staging");
        builder.Configuration[NimBusAzureDeploymentOptions.CliPathConfigurationKey] = "/usr/local/bin/nb";
        var pwd = builder.AddParameter("admin-pwd", secret: true);

        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithAzureDeployment(o =>
            {
                o.SolutionId = "contoso";
                o.VnetAddressPrefix = "10.60.0.0/22";
                o.Auth = NimBusAzureAuthMode.Identity;
                o.IdentityAdminEmail = "owner@contoso.test";
                o.IdentityAdminPassword = pwd;
                o.PlatformPackage = "Contoso.Contracts@2.1.0";
                o.PlatformFeed = "https://pkgs.dev.azure.com/contoso/_packaging/feed/nuget/v3/index.json";
                o.ResourceNamePostfix = "eu";
                o.ResolverPlan = "FlexConsumption";
                o.ManagementPlanSku = "S1";
                o.AdditionalArguments.Add("--cost-visibility");
                o.AdditionalArguments.Add("on");
            });

        var invocation = nimbus.Resource.AzureDeployment.BuildSetupInvocation(
            nimbus.Resource,
            builder.Configuration,
            "Staging",
            resourceGroup: "rg-contoso-staging",
            location: "northeurope",
            resolvedIdentityPassword: "SuperSecret!Password99");

        Assert.AreEqual("/usr/local/bin/nb", invocation.FileName);
        Assert.AreEqual("sb-contoso-staging-eu", invocation.ServiceBusNamespace);
        Assert.AreEqual("SuperSecret!Password99", invocation.EnvironmentVariables["NIMBUS_IDENTITY_ADMIN_PASSWORD"]);
        CollectionAssert.DoesNotContain(invocation.Arguments.ToArray(), "SuperSecret!Password99", "Passwords must never be passed on the command line.");
        CollectionAssert.DoesNotContain(invocation.Arguments.ToArray(), "--assembly");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "--platform-package");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "Contoso.Contracts@2.1.0");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "--platform-feed");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "--vnet-address-prefix");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "10.60.0.0/22");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "--identity-admin-email");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "owner@contoso.test");
        CollectionAssert.Contains(invocation.Arguments.ToArray(), "--cost-visibility");

        // Cosmos mode via WithCosmosStore omits --create-network.
        var cosmosBuilder = AppModel.CreatePublishBuilder("5.14.0");
        var cosmos = cosmosBuilder.AddConnectionString("cosmos");
        var cosmosNimbus = cosmosBuilder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithCosmosStore(cosmos);
        var cosmosInvocation = cosmosNimbus.Resource.AzureDeployment.BuildSetupInvocation(
            cosmosNimbus.Resource,
            cosmosBuilder.Configuration,
            "Production",
            resourceGroup: "rg-acme-prod",
            location: "westeurope",
            resolvedIdentityPassword: null);

        CollectionAssert.Contains(cosmosInvocation.Arguments.ToArray(), "cosmos");
        CollectionAssert.DoesNotContain(cosmosInvocation.Arguments.ToArray(), "--create-network");
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_InvokesNbSetup_AndPopulatesPipelineSummary()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-prod";
        builder.Configuration["Azure:Location"] = "westeurope";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);

        var runner = new FakeCliRunner(exitCode: 0, stdout: ["Infrastructure deployed.", "WebApp healthy."]);
        nimbus.Resource.CliRunner = runner;

        using var app = builder.Build();
        var (stepContext, reportingStep) = CreateStepContext(builder, app.Services);

        await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

        Assert.AreEqual(1, runner.Invocations.Count);
        CollectionAssert.Contains(runner.Invocations[0].Arguments.ToArray(), "--resource-group");
        CollectionAssert.Contains(runner.Invocations[0].Arguments.ToArray(), "rg-acme-prod");
        CollectionAssert.Contains(runner.Invocations[0].Arguments.ToArray(), "--auth");
        CollectionAssert.Contains(runner.Invocations[0].Arguments.ToArray(), "entra-auto");

        Assert.AreEqual(CompletionState.Completed, reportingStep.Tasks.Single().CompletionState);
        Assert.AreEqual("https://webapp-acme-prod-management.azurewebsites.net", stepContext.Summary.Items.Single(i => i.Key == "NimBus WebApp").Value);
        Assert.AreEqual("sb-acme-prod.servicebus.windows.net", stepContext.Summary.Items.Single(i => i.Key == "NimBus Service Bus").Value);
        Assert.AreEqual("func-acme-prod-resolver", stepContext.Summary.Items.Single(i => i.Key == "NimBus Resolver").Value);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_SkipsCliWhenSkipPlatformDeployIsTrue()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithAzureDeployment(o => o.SkipPlatformDeploy = true);
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;

        using var app = builder.Build();
        var (stepContext, reportingStep) = CreateStepContext(builder, app.Services);

        await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

        Assert.IsEmpty(runner.Invocations);
        Assert.AreEqual(CompletionState.Completed, reportingStep.Tasks.Single().CompletionState);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_FailsTaskAndThrows_WhenNbSetupReturnsNonZero()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-prod";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        nimbus.Resource.CliRunner = new FakeCliRunner(exitCode: 1, stderr: ["RBAC permission missing"]);

        using var app = builder.Build();
        var (stepContext, reportingStep) = CreateStepContext(builder, app.Services);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext));

        StringAssert.Contains(ex.Message, "exit code 1", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "RBAC permission missing", StringComparison.Ordinal);
        Assert.AreEqual(CompletionState.CompletedWithError, reportingStep.Tasks.Single().CompletionState);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_ThrowsActionableError_WhenResourceGroupCannotBeResolved()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        nimbus.Resource.CliRunner = new FakeCliRunner(exitCode: 0);

        using var app = builder.Build();
        var (stepContext, _) = CreateStepContext(builder, app.Services);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext));

        StringAssert.Contains(ex.Message, "resource group", StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_StopsBeforeNbSetup_WhenResourceGroupRecordsDifferentPostfix()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;
        nimbus.Resource.ResourceGroupTagReader = new FakeTagReader(
            ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>
            {
                ["nimbus-resource-name-postfix"] = "blue",
            }));

        using var app = builder.Build();
        var (stepContext, _) = CreateStepContext(builder, app.Services);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext));

        Assert.IsEmpty(runner.Invocations, "nb setup must not run when the modeled namespace disagrees with the recorded deployment.");
        StringAssert.Contains(ex.Message, "sb-acme-dev", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "sb-acme-dev-blue", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "ResourceNamePostfix", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "blue", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_StopsBeforeNbSetup_WhenResourceGroupRecordsDifferentNamespaceTag()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;
        nimbus.Resource.ResourceGroupTagReader = new FakeTagReader(
            ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>
            {
                ["nimbus-resource-name-postfix"] = "blue",
                ["nimbus-service-bus-namespace"] = "sb-legacy-custom",
            }));

        using var app = builder.Build();
        var (stepContext, _) = CreateStepContext(builder, app.Services);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext));

        Assert.IsEmpty(runner.Invocations);
        StringAssert.Contains(ex.Message, "sb-acme-dev", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "sb-legacy-custom", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "ServiceBusNamespaceName", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_ProceedsWhenRecordedNamespaceMatchesIgnoringCase()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithAzureDeployment(o => o.ResourceNamePostfix = "blue");
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;
        nimbus.Resource.ResourceGroupTagReader = new FakeTagReader(
            ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>
            {
                ["NIMBUS-RESOURCE-NAME-POSTFIX"] = "BLUE",
            }));

        using var app = builder.Build();
        var logger = new RecordingLogger();
        var (stepContext, _) = CreateStepContext(builder, app.Services, logger);

        await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

        Assert.AreEqual(1, runner.Invocations.Count);
        Assert.IsEmpty(logger.Warnings);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_ProceedsWhenExplicitServiceBusNamespaceOverridesRecordedTags()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithAzureDeployment(o => o.ServiceBusNamespaceName = "sb-explicit-new");
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;
        var reader = new FakeTagReader(
            ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>
            {
                ["nimbus-resource-name-postfix"] = "blue",
                ["nimbus-service-bus-namespace"] = "sb-older",
            }));
        nimbus.Resource.ResourceGroupTagReader = reader;

        using var app = builder.Build();
        var (stepContext, _) = CreateStepContext(builder, app.Services);

        await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

        Assert.AreEqual(1, runner.Invocations.Count);
        Assert.AreEqual(0, reader.CallCount, "Explicit ServiceBusNamespaceName wins over recorded tags, so no preflight read is needed.");
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_ProceedsWhenCustomServiceBusResourceIsAttached()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
        var customSb = builder.AddConnectionString("custom-sb");
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithServiceBus(customSb);
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;
        var reader = new FakeTagReader(
            ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>
            {
                ["nimbus-resource-name-postfix"] = "blue",
            }));
        nimbus.Resource.ResourceGroupTagReader = reader;

        using var app = builder.Build();
        var (stepContext, _) = CreateStepContext(builder, app.Services);

        await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

        Assert.AreEqual(1, runner.Invocations.Count);
        Assert.AreEqual(0, reader.CallCount);
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_ProceedsWithoutWarning_WhenResourceGroupOrTagsAreAbsent()
    {
        foreach (var result in new[]
                 {
                     ResourceGroupTagReadResult.NotFound,
                     ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>()),
                     ResourceGroupTagReadResult.FromTags(new Dictionary<string, string> { ["env"] = "dev" }),
                 })
        {
            var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
            builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
            var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
            var runner = new FakeCliRunner(exitCode: 0);
            nimbus.Resource.CliRunner = runner;
            nimbus.Resource.ResourceGroupTagReader = new FakeTagReader(result);

            using var app = builder.Build();
            var logger = new RecordingLogger();
            var (stepContext, _) = CreateStepContext(builder, app.Services, logger);

            await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

            Assert.AreEqual(1, runner.Invocations.Count);
            Assert.IsEmpty(logger.Warnings);
        }
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_LogsOneWarningAndProceeds_WhenTagsCannotBeReadOrAreInvalid()
    {
        var readers = new IResourceGroupTagReader[]
        {
            new FakeTagReader(ResourceGroupTagReadResult.Unavailable("Azure CLI ('az') was not found on PATH.")),
            new FakeTagReader(ResourceGroupTagReadResult.Unavailable("Timed out reading resource group tags.")),
            new FakeTagReader(new InvalidOperationException("AuthorizationFailed")),
            new FakeTagReader(ResourceGroupTagReadResult.FromTags(new Dictionary<string, string> { ["nimbus-resource-name-postfix"] = "bad_tag!" })),
        };

        foreach (var reader in readers)
        {
            var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
            builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
            var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);
            var runner = new FakeCliRunner(exitCode: 0);
            nimbus.Resource.CliRunner = runner;
            nimbus.Resource.ResourceGroupTagReader = reader;

            using var app = builder.Build();
            var logger = new RecordingLogger();
            var (stepContext, _) = CreateStepContext(builder, app.Services, logger);

            await NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext);

            Assert.AreEqual(1, runner.Invocations.Count);
            Assert.AreEqual(1, logger.Warnings.Count, "Every read-error / invalid-tag case must log exactly one warning and continue.");
            Assert.IsFalse(logger.Warnings[0].Contains("AuthorizationFailed", StringComparison.Ordinal), "Raw exception text must not be echoed into the warning.");
        }
    }

    [TestMethod]
    public async Task ExecutePlatformDeployAsync_StopsBeforeNbSetup_WhenExplicitPostfixDiffersFromRecordedTag()
    {
        var builder = AppModel.CreatePublishBuilder("5.14.0", environment: "Development");
        builder.Configuration["Azure:ResourceGroup"] = "rg-acme-dev";
        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithAzureDeployment(o => o.ResourceNamePostfix = "green");
        var runner = new FakeCliRunner(exitCode: 0);
        nimbus.Resource.CliRunner = runner;
        nimbus.Resource.ResourceGroupTagReader = new FakeTagReader(
            ResourceGroupTagReadResult.FromTags(new Dictionary<string, string>
            {
                ["nimbus-resource-name-postfix"] = "blue",
            }));

        using var app = builder.Build();
        var (stepContext, _) = CreateStepContext(builder, app.Services);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NimBusDeploymentPipeline.ExecutePlatformDeployAsync(nimbus.Resource, stepContext));

        Assert.IsEmpty(runner.Invocations);
        StringAssert.Contains(ex.Message, "sb-acme-dev-green", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "sb-acme-dev-blue", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "ResourceNamePostfix", StringComparison.Ordinal);
    }

    [TestMethod]
    public void AzCliResourceGroupTagReader_ParseTagsJson_HandlesNullEmptyValidAndInvalidJson()
    {
        Assert.IsNull(AzCliResourceGroupTagReader.ParseTagsJson("").Tags);
        Assert.IsNull(AzCliResourceGroupTagReader.ParseTagsJson("null").Tags);
        Assert.IsNull(AzCliResourceGroupTagReader.ParseTagsJson("{}").Tags);

        var valid = AzCliResourceGroupTagReader.ParseTagsJson("""{"nimbus-resource-name-postfix":"blue"}""");
        Assert.IsNull(valid.Warning);
        Assert.AreEqual("blue", valid.Tags!["NIMBUS-RESOURCE-NAME-POSTFIX"]);

        var invalid = AzCliResourceGroupTagReader.ParseTagsJson("{not-json");
        Assert.IsNull(invalid.Tags);
        Assert.IsNotNull(invalid.Warning);
    }

    [TestMethod]
    [DataRow("Acme.Orders.Contracts.OrdersPlatform", "nimbus", "acme")]
    [DataRow("CrmErpDemo.Contracts.CrmErpPlatformConfiguration", "nimbus", "crmerpdemo")]
    [DataRow("OrdersPlatform", "nimbus", "orders")]
    [DataRow("SamplePlatformConfiguration", "nimbus", "sample")]
    [DataRow("Platform", "my-stack", "platform")]
    public void DeriveSolutionId_ExtractsNormalizedRootName(string platformType, string fallback, string expected)
    {
        Assert.AreEqual(expected, NimBusAzureDeploymentOptions.DeriveSolutionId(platformType, fallback));
    }

    [TestMethod]
    [DataRow("Production", "prod")]
    [DataRow("Development", "dev")]
    [DataRow("Staging", "staging")]
    [DataRow("QA-West", "qawest")]
    [DataRow(null, "prod")]
    public void NormalizeEnvironmentName_MapsStandardAndCustomNames(string? input, string expected)
    {
        Assert.AreEqual(expected, NimBusAzureDeploymentOptions.NormalizeEnvironmentName(input));
    }

    private static (PipelineStepContext Context, FakeReportingStep ReportingStep) CreateStepContext(
        IDistributedApplicationBuilder builder,
        IServiceProvider services,
        ILogger? logger = null)
    {
        var model = new DistributedApplicationModel(builder.Resources);
        var executionContext = new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish);
        var reportingStep = new FakeReportingStep();
        var pipelineContext = new PipelineContext(model, executionContext, services, logger ?? NullLogger.Instance, CancellationToken.None);
        var stepContext = new PipelineStepContext
        {
            PipelineContext = pipelineContext,
            ReportingStep = reportingStep,
        };
        return (stepContext, reportingStep);
    }

    private sealed class FakeTagReader : IResourceGroupTagReader
    {
        private readonly ResourceGroupTagReadResult? _result;
        private readonly Exception? _exception;

        public FakeTagReader(ResourceGroupTagReadResult result) => _result = result;

        public FakeTagReader(Exception exception) => _exception = exception;

        public int CallCount { get; private set; }

        public Task<ResourceGroupTagReadResult> ReadTagsAsync(string resourceGroup, CancellationToken cancellationToken)
        {
            CallCount++;
            if (_exception is not null)
                return Task.FromException<ResourceGroupTagReadResult>(_exception);

            return Task.FromResult(_result!);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class FakeCliRunner(int exitCode, string[]? stdout = null, string[]? stderr = null) : INimBusCliRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Env)> Invocations { get; } = [];

        public Task<int> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string> environmentVariables,
            string workingDirectory,
            Action<string> onOutput,
            Action<string> onError,
            CancellationToken cancellationToken)
        {
            Invocations.Add((fileName, arguments, environmentVariables));
            foreach (var line in stdout ?? []) onOutput(line);
            foreach (var line in stderr ?? []) onError(line);
            return Task.FromResult(exitCode);
        }
    }

    private sealed class FakeReportingStep : IReportingStep
    {
        public List<FakeReportingTask> Tasks { get; } = [];

        public Task<IReportingTask> CreateTaskAsync(string statusText, CancellationToken cancellationToken = default)
        {
            var task = new FakeReportingTask(statusText);
            Tasks.Add(task);
            return Task.FromResult<IReportingTask>(task);
        }

        public Task<IReportingTask> CreateTaskAsync(MarkdownString statusText, CancellationToken cancellationToken = default) =>
            CreateTaskAsync(statusText.Value, cancellationToken);

        public Task CompleteAsync(string completionText, CompletionState completionState = CompletionState.Completed, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task CompleteAsync(MarkdownString completionText, CompletionState completionState = CompletionState.Completed, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Log(Microsoft.Extensions.Logging.LogLevel logLevel, string message) { }

        public void Log(Microsoft.Extensions.Logging.LogLevel logLevel, string message, bool enableMarkdown) { }

        public void Log(Microsoft.Extensions.Logging.LogLevel logLevel, MarkdownString message) { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeReportingTask(string statusText) : IReportingTask
    {
        public string StatusText { get; private set; } = statusText;
        public CompletionState CompletionState { get; private set; } = CompletionState.InProgress;
        public string? CompletionMessage { get; private set; }

        public Task UpdateAsync(string statusText, CancellationToken cancellationToken = default)
        {
            StatusText = statusText;
            return Task.CompletedTask;
        }

        public Task UpdateAsync(MarkdownString statusText, CancellationToken cancellationToken = default) =>
            UpdateAsync(statusText.Value, cancellationToken);

        public Task CompleteAsync(string? completionMessage = null, CompletionState completionState = CompletionState.Completed, CancellationToken cancellationToken = default)
        {
            CompletionMessage = completionMessage;
            CompletionState = completionState;
            return Task.CompletedTask;
        }

        public Task CompleteAsync(MarkdownString completionMessage, CompletionState completionState = CompletionState.Completed, CancellationToken cancellationToken = default) =>
            CompleteAsync(completionMessage.Value, completionState, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
