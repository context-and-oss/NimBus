#pragma warning disable CA1707, CA2007
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>Reads the environment the demo AppHost gives a resource, without starting anything.</summary>
internal static class AppHostEnvironment
{
    /// <summary>
    /// Runs the resource's environment callbacks. Endpoint references and connection strings stay
    /// unresolved objects; a callback that needs a running app (service discovery) is skipped.
    /// </summary>
    internal static async Task<Dictionary<string, object>> Of(IDistributedApplicationTestingBuilder builder, string resourceName)
    {
        var resource = builder.Resources.OfType<IResourceWithEnvironment>().Single(r => r.Name == resourceName);
        var context = new EnvironmentCallbackContext(builder.ExecutionContext, resource);
        foreach (var annotation in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            try
            {
                await annotation.Callback(context);
            }
            catch (InvalidOperationException)
            {
                // Callbacks that need a running app are irrelevant here.
            }
        }

        return context.EnvironmentVariables;
    }
}
