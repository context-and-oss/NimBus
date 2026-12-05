using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;

namespace CrmErpDemo.LoadTest.Targets;

/// <summary>
/// Where a run sends load and what it observes (plan Decision 8). <c>local</c> uses the AppHost's
/// pinned ports; <c>azure</c> reads every value from user-secrets or environment variables
/// (<c>LoadTest:Profiles:azure:*</c>, as environment variables <c>LoadTest__Profiles__azure__*</c>).
/// </summary>
/// <param name="Name">The profile name.</param>
/// <param name="CrmApi">crm-api's base URL.</param>
/// <param name="ErpApi">erp-api's base URL.</param>
/// <param name="NimbusOps">nimbus-ops' base URL (the Monitor feed).</param>
/// <param name="ServiceBusConnectionString">A connection string, locally the emulator's.</param>
/// <param name="ServiceBusNamespace">A fully qualified namespace, signed in to with <c>DefaultAzureCredential</c>.</param>
/// <param name="ServiceKey">The demo service key crm-api and erp-api accept in Azure (<c>X-Demo-Service-Key</c>).</param>
/// <param name="DashboardToken">A nimbus-ops dashboard token (<c>X-NimBus-Dashboard-Token</c>).</param>
internal sealed record TargetProfile(
    string Name,
    Uri CrmApi,
    Uri ErpApi,
    Uri NimbusOps,
    string? ServiceBusConnectionString,
    string? ServiceBusNamespace,
    string? ServiceKey,
    string? DashboardToken)
{
    /// <summary>The emulator port the AppHost pins under the load-test switch.</summary>
    public const int LocalEmulatorPort = 17672;

    /// <summary>The profile names.</summary>
    public static readonly IReadOnlyList<string> Names = ["local", "azure"];

    private static readonly string[] AzureRequired = ["CrmApiUrl", "ErpApiUrl", "NimbusOpsUrl", "ServiceKey", "DashboardToken"];

    /// <summary>
    /// How the tool's own Service Bus clients connect (<c>ServiceBusTransport</c>): AMQP over TCP on
    /// port 5671 (<c>tcp</c>, the default), or AMQP over WebSockets on port 443 (<c>websockets</c>)
    /// for a network that blocks 5671.
    /// </summary>
    public ServiceBusTransportType Transport { get; init; } = ServiceBusTransportType.AmqpTcp;

    /// <summary>The options for the tool's publisher and sink clients.</summary>
    public ServiceBusClientOptions ClientOptions() => new() { TransportType = Transport };

    /// <summary>True when the broker is the NimBus Service Bus emulator.</summary>
    public bool IsEmulator =>
        ServiceBusConnectionString?.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Builds a profile from its defaults and the configuration.</summary>
    public static TargetProfile Resolve(string name, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection($"LoadTest:Profiles:{name}");
        switch (name)
        {
            case "local":
                return new TargetProfile(
                    name,
                    Url(section, "CrmApiUrl", "http://localhost:5080"),
                    Url(section, "ErpApiUrl", "http://localhost:5090"),
                    Url(section, "NimbusOpsUrl", "http://localhost:18080"),
                    section["ServiceBusConnectionString"] ??
                        $"Endpoint=sb://localhost:{LocalEmulatorPort};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=nimbus-local;UseDevelopmentEmulator=true",
                    null,
                    section["ServiceKey"],
                    section["DashboardToken"])
                { Transport = TransportOf(section) };

            case "azure":
                var missing = AzureRequired
                    .Where(key => string.IsNullOrWhiteSpace(section[key]))
                    .ToList();
                if (string.IsNullOrWhiteSpace(section["ServiceBusNamespace"]) && string.IsNullOrWhiteSpace(section["ServiceBusConnectionString"]))
                    missing.Add("ServiceBusNamespace");
                if (missing.Count > 0)
                {
                    throw new LoadTestException(
                        $"The azure profile needs {string.Join(", ", missing)}. Set them with " +
                        $"'dotnet user-secrets set LoadTest:Profiles:azure:<name> <value>' in the tool's project, " +
                        "or as LoadTest__Profiles__azure__<name> environment variables.");
                }

                return new TargetProfile(
                    name,
                    Url(section, "CrmApiUrl", null),
                    Url(section, "ErpApiUrl", null),
                    Url(section, "NimbusOpsUrl", null),
                    section["ServiceBusConnectionString"],
                    section["ServiceBusNamespace"],
                    section["ServiceKey"],
                    section["DashboardToken"])
                { Transport = TransportOf(section) };

            default:
                throw new LoadTestException($"Unknown profile '{name}'. Use one of: {string.Join(", ", Names)}.");
        }
    }

    private static ServiceBusTransportType TransportOf(IConfiguration section) =>
        section["ServiceBusTransport"]?.Trim().ToLowerInvariant() switch
        {
            null or "" or "tcp" => ServiceBusTransportType.AmqpTcp,
            "websockets" => ServiceBusTransportType.AmqpWebSockets,
            var other => throw new LoadTestException($"ServiceBusTransport '{other}' is not known. Use 'tcp' (port 5671, the default) or 'websockets' (port 443)."),
        };

    private static Uri Url(IConfiguration section, string key, string? fallback)
    {
        var value = section[key] ?? fallback ?? throw new LoadTestException($"{key} is required.");
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw new LoadTestException($"{key} '{value}' is not an http or https URL.");
    }
}
