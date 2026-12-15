#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using NimBus.ServiceBusEmulator.AspireHosting;

namespace NimBus.AspireHosting.Tests;

/// <summary>
/// Builds an app model in run mode or publish mode and reads back what a resource would run with,
/// without allocating or starting anything.
/// </summary>
internal static class AppModel
{
    /// <summary>Creates a local run-mode builder (<c>IsPublishMode == false</c>).</summary>
    internal static IDistributedApplicationBuilder CreateBuilder(string toolVersion)
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.Configuration[NimBusTools.VersionOverrideKey] = toolVersion;
        return builder;
    }

    /// <summary>Creates a publish/deploy-mode builder (<c>IsPublishMode == true</c>).</summary>
    internal static IDistributedApplicationBuilder CreatePublishBuilder(string toolVersion, string? environment = null)
    {
        var args = new List<string> { "--operation", "publish", "--publisher", "manifest", "--output-path", "unused" };
        if (!string.IsNullOrWhiteSpace(environment))
        {
            args.Add("--environment");
            args.Add(environment);
        }

        var builder = DistributedApplication.CreateBuilder([.. args]);
        builder.Configuration[NimBusTools.VersionOverrideKey] = toolVersion;
        return builder;
    }

    // Run the resource's argument and environment callbacks, rendering references as manifest
    // expressions ({servicebus.connectionString}) so nothing has to be allocated or started.
    internal static async Task<string[]> ArgsOf(IResource resource)
    {
        var args = new List<object>();
        var context = new CommandLineArgsCallbackContext(args);
        foreach (var annotation in resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        return args.Select(Render).ToArray();
    }

    internal static async Task<Dictionary<string, string>> EnvironmentOf(IResource resource)
    {
        var values = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish),
            values);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        return values.ToDictionary(pair => pair.Key, pair => Render(pair.Value));
    }

    internal static string Render(object value) => value switch
    {
        string text => text,
        IManifestExpressionProvider expression => expression.ValueExpression,
        _ => value.ToString() ?? string.Empty,
    };

    internal static bool WaitsFor(IResource resource, string dependency) =>
        resource.Annotations.OfType<WaitAnnotation>().Any(w => w.Resource.Name == dependency);
}
