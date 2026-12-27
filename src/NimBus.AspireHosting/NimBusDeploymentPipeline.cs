#pragma warning disable ASPIREPIPELINES001
#pragma warning disable ASPIREPIPELINES002
#pragma warning disable ASPIREPIPELINES003

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NimBus.AspireHosting;

/// <summary>Result of reading resource group tags before invoking <c>nb setup</c>.</summary>
internal sealed record ResourceGroupTagReadResult(
    IReadOnlyDictionary<string, string>? Tags,
    string? Warning = null)
{
    internal static ResourceGroupTagReadResult NotFound { get; } = new((IReadOnlyDictionary<string, string>?)null);

    internal static ResourceGroupTagReadResult FromTags(IReadOnlyDictionary<string, string> tags) => new(tags);

    internal static ResourceGroupTagReadResult Unavailable(string warning) => new(null, warning);
}

/// <summary>Reads Azure resource group tags so the deployment step can detect namespace mismatches before running <c>nb setup</c>.</summary>
internal interface IResourceGroupTagReader
{
    Task<ResourceGroupTagReadResult> ReadTagsAsync(string resourceGroup, CancellationToken cancellationToken);
}

internal sealed class AzCliResourceGroupTagReader : IResourceGroupTagReader
{
    internal static readonly AzCliResourceGroupTagReader Shared = new();
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

    public async Task<ResourceGroupTagReadResult> ReadTagsAsync(string resourceGroup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resourceGroup)
            || resourceGroup.Any(static ch => ch is '\r' or '\n' || (OperatingSystem.IsWindows() && "\"&|<>^%!".Contains(ch, StringComparison.Ordinal))))
        {
            return ResourceGroupTagReadResult.Unavailable("Resource group name contains unsupported characters.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "az.cmd" : "az",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "group", "show", "--name", resourceGroup, "--query", "tags", "-o", "json" })
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) stderr.AppendLine(e.Data);
        };

        try
        {
            if (!process.Start())
                return ResourceGroupTagReadResult.Unavailable("Could not start Azure CLI to read resource group tags.");
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return ResourceGroupTagReadResult.Unavailable("Azure CLI ('az') was not found on PATH.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ReadTimeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            return ResourceGroupTagReadResult.Unavailable("Timed out reading resource group tags.");
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            if (stderr.ToString().Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase))
                return ResourceGroupTagReadResult.NotFound;

            return ResourceGroupTagReadResult.Unavailable($"Azure CLI exited with code {process.ExitCode}.");
        }

        return ParseTagsJson(stdout.ToString());
    }

    internal static ResourceGroupTagReadResult ParseTagsJson(string json)
    {
        var trimmed = json.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
            return ResourceGroupTagReadResult.NotFound;

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string?>>(trimmed);
            if (raw is null || raw.Count == 0)
                return ResourceGroupTagReadResult.NotFound;

            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in raw)
            {
                if (value is not null)
                    tags[key] = value;
            }

            return ResourceGroupTagReadResult.FromTags(tags);
        }
        catch (JsonException)
        {
            return ResourceGroupTagReadResult.Unavailable("Resource group tags could not be parsed as JSON.");
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup on timeout or cancellation.
        }
    }
}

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

        await VerifyRecordedNamespaceAsync(resource, options, configuration, invocation, context.Logger, ct).ConfigureAwait(false);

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

    private const string PostfixTag = "nimbus-resource-name-postfix";
    private const string ServiceBusNamespaceTag = "nimbus-service-bus-namespace";

    private static async Task VerifyRecordedNamespaceAsync(
        NimBusResource resource,
        NimBusAzureDeploymentOptions options,
        IConfiguration configuration,
        NimBusSetupInvocation invocation,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!resource.OwnsDefaultServiceBus || options.HasExplicitServiceBusNamespace(configuration))
            return;

        var tagReader = resource.ResourceGroupTagReader
            ?? (resource.CliRunner is null ? AzCliResourceGroupTagReader.Shared : null);
        if (tagReader is null)
            return;

        ResourceGroupTagReadResult readResult;
        try
        {
            readResult = await tagReader.ReadTagsAsync(invocation.ResourceGroup, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogTagReadSkipped(logger, invocation.ResourceGroup, "Could not read resource group tags before deployment.");
            return;
        }

        if (readResult.Warning is { } warning)
        {
            LogTagReadSkipped(logger, invocation.ResourceGroup, warning);
            return;
        }

        if (readResult.Tags is null || readResult.Tags.Count == 0)
            return;

        var tags = new Dictionary<string, string>(readResult.Tags, StringComparer.OrdinalIgnoreCase);
        string? recordedNamespace = null;
        string? optionHint = null;

        if (tags.TryGetValue(ServiceBusNamespaceTag, out var rawNamespace) && !string.IsNullOrWhiteSpace(rawNamespace))
        {
            recordedNamespace = rawNamespace.Trim();
            optionHint = $"WithAzureDeployment(o => o.ServiceBusNamespaceName = \"{recordedNamespace}\") or configuration '{NimBusAzureDeploymentOptions.ConfigurationPrefix}:ServiceBusNamespaceName'";
        }
        else if (tags.TryGetValue(PostfixTag, out var rawPostfix) && !string.IsNullOrWhiteSpace(rawPostfix))
        {
            string? recordedPostfix;
            try
            {
                recordedPostfix = NimBusAzureDeploymentOptions.NormalizePostfix(rawPostfix);
            }
            catch (InvalidOperationException)
            {
                LogTagReadSkipped(logger, invocation.ResourceGroup, "The recorded resource-name postfix tag is invalid.");
                return;
            }

            if (recordedPostfix is not null)
            {
                recordedNamespace = NimBusAzureDeploymentOptions.BuildServiceBusNamespace(invocation.SolutionId, invocation.Environment, recordedPostfix);
                optionHint = $"WithAzureDeployment(o => o.ResourceNamePostfix = \"{recordedPostfix}\") or configuration '{NimBusAzureDeploymentOptions.ConfigurationPrefix}:ResourceNamePostfix'";
            }
        }

        if (recordedNamespace is null || string.Equals(recordedNamespace, invocation.ServiceBusNamespace, StringComparison.OrdinalIgnoreCase))
            return;

        throw new InvalidOperationException(
            $"Resource group '{invocation.ResourceGroup}' already records NimBus Service Bus namespace '{recordedNamespace}', " +
            $"but Aspire modeled '{invocation.ServiceBusNamespace}'. " +
            "Stopping before running 'nb setup' so Aspire does not bind endpoints to a different namespace. " +
            $"Set {optionHint} and deploy again.");
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Skipping Service Bus namespace preflight check for resource group '{ResourceGroup}': {Reason} Continuing deployment.")]
    private static partial void LogTagReadSkipped(ILogger logger, string resourceGroup, string reason);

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
