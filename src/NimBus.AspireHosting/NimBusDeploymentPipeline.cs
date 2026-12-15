#pragma warning disable ASPIREPIPELINES001
#pragma warning disable ASPIREPIPELINES002
#pragma warning disable ASPIREPIPELINES003

using System.Diagnostics;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NimBus.AspireHosting;

/// <summary>Executes an external CLI process for the NimBus deployment pipeline step.</summary>
internal interface INimBusCliRunner
{
    Task<int> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environmentVariables,
        string workingDirectory,
        Action<string> onOutput,
        Action<string> onError,
        CancellationToken cancellationToken);
}

internal sealed class ProcessNimBusCliRunner : INimBusCliRunner
{
    internal static readonly ProcessNimBusCliRunner Shared = new();

    public async Task<int> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environmentVariables,
        string workingDirectory,
        Action<string> onOutput,
        Action<string> onError,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        foreach (var (key, value) in environmentVariables)
            startInfo.Environment[key] = value;

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                onOutput(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                onError(e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start '{fileName}'.");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort cleanup on cancellation.
            }

            throw;
        }

        // Ensure asynchronous output/error callbacks flush before returning.
        process.WaitForExit();
        return process.ExitCode;
    }
}

/// <summary>
/// Hooks <see cref="NimBusResource"/> into Aspire 17's deployment pipeline so <c>aspire deploy</c>
/// provisions the NimBus platform via <c>nb setup</c> before Aspire binds the existing Service Bus
/// namespace and deploys user endpoints/adapters to Azure Container Apps.
/// </summary>
internal static partial class NimBusDeploymentPipeline
{
    /// <summary>The step name Aspire's <see cref="AzureEnvironmentResource"/> uses to resolve Subscription/RG/Location.</summary>
    internal const string AzureProvisioningContextStepName = "create-provisioning-context";

    internal static string PlatformStepName(string stackName) => $"deploy-{stackName}-platform";

    internal static void Attach(IResourceBuilder<NimBusResource> nimbus)
    {
        var resource = nimbus.Resource;
        nimbus.WithPipelineStepFactory(_ => CreatePlatformStep(resource));
        nimbus.WithPipelineConfiguration(context => ConfigurePipeline(resource, context));
    }

    internal static PipelineStep CreatePlatformStep(NimBusResource resource) =>
        new()
        {
            Name = PlatformStepName(resource.Name),
            Description = $"Deploys the NimBus platform '{resource.Name}' (infrastructure, Service Bus topology, Resolver, WebApp, and auth) via nb setup.",
            Resource = resource,
            Tags = [WellKnownPipelineTags.ProvisionInfrastructure],
            DependsOnSteps = [WellKnownPipelineSteps.DeployPrereq],
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Action = context => ExecutePlatformDeployAsync(resource, context),
        };

    internal static void ConfigurePipeline(NimBusResource resource, PipelineConfigurationContext context)
    {
        var stepName = PlatformStepName(resource.Name);
        var platformStep = context.Steps.FirstOrDefault(s => string.Equals(s.Name, stepName, StringComparison.Ordinal));
        if (platformStep is null)
            return;

        // Run after Aspire validates Azure login and resolves subscription/resource-group/location.
        var provisioningContextStep = context.Steps.FirstOrDefault(
            s => string.Equals(s.Name, AzureProvisioningContextStepName, StringComparison.Ordinal));
        if (provisioningContextStep is not null)
        {
            platformStep.DependsOn(provisioningContextStep);
        }

        // When the stack owns the AzureServiceBusResource (PublishAsExisting), ensure nb setup
        // finishes creating the namespace + topology before Aspire's Bicep binds it and assigns
        // Service Bus RBAC roles to endpoint Container Apps.
        if (resource.AzureServiceBus is { } azureServiceBus
            && ReferenceEquals(resource.ServiceBus.Resource, azureServiceBus.Resource))
        {
            var sbProvisionSteps = context.GetSteps(azureServiceBus.Resource, WellKnownPipelineTags.ProvisionInfrastructure);
            foreach (var sbStep in sbProvisionSteps)
            {
                sbStep.DependsOn(platformStep);
            }

            foreach (var roleStep in context.GetSteps(WellKnownPipelineTags.ProvisionInfrastructure))
            {
                if (roleStep.Resource is AzureRoleAssignmentResource roleAssignment
                    && ReferenceEquals(roleAssignment.TargetAzureResource, azureServiceBus.Resource))
                {
                    roleStep.DependsOn(platformStep);
                }
            }
        }
    }

    internal static async Task ExecutePlatformDeployAsync(NimBusResource resource, PipelineStepContext context)
    {
        var options = resource.AzureDeployment;
        var ct = context.CancellationToken;

        if (options.SkipPlatformDeploy)
        {
            var skipTask = await context.ReportingStep.CreateTaskAsync(
                $"Skipping NimBus platform deploy for '{resource.Name}' (SkipPlatformDeploy=true)",
                ct).ConfigureAwait(false);
            await skipTask.SucceedAsync("Skipped — using existing NimBus platform deployment", ct).ConfigureAwait(false);
            return;
        }

        var configuration = context.Services.GetService<IConfiguration>() ?? resource.Builder.Configuration;
        var hostEnvironment = context.Services.GetService<IHostEnvironment>();
        var environmentName = hostEnvironment?.EnvironmentName ?? resource.Builder.Environment.EnvironmentName;

        var (resourceGroup, location) = await ResolveAzureTargetAsync(resource, configuration, context, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(resourceGroup))
        {
            throw new InvalidOperationException(
                $"Could not determine the Azure resource group for NimBus platform '{resource.Name}'. " +
                "Configure Azure:ResourceGroup (Azure__ResourceGroup), run with an Azure deployment environment, " +
                "or set WithAzureDeployment(o => o.ResourceGroup = \"...\").");
        }

        string? identityPassword = null;
        if (options.Auth == NimBusAzureAuthMode.Identity)
        {
            if (options.IdentityAdminPassword is null)
            {
                throw new InvalidOperationException(
                    $"Auth = Identity on '{resource.Name}' requires IdentityAdminPassword.");
            }

            identityPassword = await options.IdentityAdminPassword.Resource.GetValueAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(identityPassword))
            {
                throw new InvalidOperationException(
                    $"IdentityAdminPassword parameter '{options.IdentityAdminPassword.Resource.Name}' resolved to an empty value.");
            }
        }

        var invocation = options.BuildSetupInvocation(
            resource,
            configuration,
            environmentName,
            resourceGroup,
            location,
            identityPassword);

        var deployTask = await context.ReportingStep.CreateTaskAsync(
            $"Deploying NimBus platform ({invocation.SolutionId}-{invocation.Environment})",
            ct).ConfigureAwait(false);

        LogStartingSetup(context.Logger, resource.Name, invocation.SolutionId, invocation.Environment, invocation.ResourceGroup, invocation.ServiceBusNamespace);

        var recentErrors = new Queue<string>();
        const int maxCapturedErrors = 20;

        var runner = resource.CliRunner ?? ProcessNimBusCliRunner.Shared;
        var exitCode = await runner.RunAsync(
            invocation.FileName,
            invocation.Arguments,
            invocation.EnvironmentVariables,
            invocation.WorkingDirectory,
            onOutput: line => LogSetupOutput(context.Logger, line),
            onError: line =>
            {
                LogSetupError(context.Logger, line);
                lock (recentErrors)
                {
                    if (recentErrors.Count >= maxCapturedErrors)
                        recentErrors.Dequeue();
                    recentErrors.Enqueue(line);
                }
            },
            ct).ConfigureAwait(false);

        if (exitCode != 0)
        {
            string details;
            lock (recentErrors)
            {
                details = recentErrors.Count > 0
                    ? Environment.NewLine + string.Join(Environment.NewLine, recentErrors)
                    : string.Empty;
            }

            await deployTask.FailAsync($"nb setup exited with code {exitCode}", ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"NimBus platform deployment (nb setup) failed for '{resource.Name}' with exit code {exitCode}.{details}");
        }

        await deployTask.SucceedAsync($"NimBus platform deployed ({invocation.WebAppUrl})", ct).ConfigureAwait(false);

        context.Summary.Add("NimBus WebApp", invocation.WebAppUrl);
        context.Summary.Add("NimBus Service Bus", $"{invocation.ServiceBusNamespace}.servicebus.windows.net");
        context.Summary.Add("NimBus Resolver", invocation.ResolverName);
    }

    internal static async Task<(string? ResourceGroup, string? Location)> ResolveAzureTargetAsync(
        NimBusResource resource,
        IConfiguration configuration,
        PipelineStepContext context,
        CancellationToken cancellationToken)
    {
        var options = resource.AzureDeployment;
        var resourceGroup = options.ResolveExplicitResourceGroup(configuration);
        var location = options.ResolveExplicitLocation(configuration);

        if (string.IsNullOrWhiteSpace(resourceGroup) || string.IsNullOrWhiteSpace(location))
        {
            var azureEnv = context.Model.Resources.OfType<AzureEnvironmentResource>().FirstOrDefault();
            if (azureEnv is not null)
            {
                if (string.IsNullOrWhiteSpace(resourceGroup))
                    resourceGroup = await TryReadParameterValueAsync(azureEnv.ResourceGroupName, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(location))
                    location = await TryReadParameterValueAsync(azureEnv.Location, cancellationToken).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(resourceGroup) || string.IsNullOrWhiteSpace(location))
        {
            var stateManager = context.Services.GetService<IDeploymentStateManager>();
            if (stateManager is not null)
            {
                var azureSection = await stateManager.AcquireSectionAsync("Azure", cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(resourceGroup))
                    resourceGroup = azureSection.Data["ResourceGroup"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(location))
                    location = azureSection.Data["Location"]?.GetValue<string>();
            }
        }

        if (string.IsNullOrWhiteSpace(resourceGroup))
            resourceGroup = configuration["Azure:ResourceGroup"];
        if (string.IsNullOrWhiteSpace(location))
            location = configuration["Azure:Location"];

        return (
            string.IsNullOrWhiteSpace(resourceGroup) ? null : resourceGroup.Trim(),
            string.IsNullOrWhiteSpace(location) ? null : location.Trim());
    }

    private static async Task<string?> TryReadParameterValueAsync(ParameterResource? parameter, CancellationToken cancellationToken)
    {
        if (parameter is null)
            return null;

        try
        {
            var value = await parameter.GetValueAsync(cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (MissingParameterValueException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Deploying NimBus platform '{StackName}' (solution={SolutionId}, environment={Environment}, resourceGroup={ResourceGroup}, serviceBus={ServiceBusNamespace}) via nb setup.")]
    private static partial void LogStartingSetup(
        ILogger logger,
        string stackName,
        string solutionId,
        string environment,
        string resourceGroup,
        string serviceBusNamespace);

    [LoggerMessage(Level = LogLevel.Information, Message = "[nb setup] {Line}")]
    private static partial void LogSetupOutput(ILogger logger, string line);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[nb setup] {Line}")]
    private static partial void LogSetupError(ILogger logger, string line);
}
