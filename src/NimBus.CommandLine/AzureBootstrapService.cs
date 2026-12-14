using System.Globalization;
using System.Net;
using System.Text.Json;

namespace NimBus.CommandLine;

internal sealed record WebAppHealthProbeResult(bool Reachable, int? StatusCode, string Message);

/// <summary>
/// Helpers for first-time Azure bootstrap: creating a missing resource group, registering
/// required subscription resource providers, and probing the deployed WebApp's health endpoint.
/// </summary>
internal sealed class AzureBootstrapService
{
    private const int ProviderPollAttempts = 12;
    private static readonly TimeSpan ProviderPollInterval = TimeSpan.FromSeconds(5);

    private readonly IAzureCliRunner _az;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly HttpClient _httpClient;

    public AzureBootstrapService(
        IAzureCliRunner az,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        HttpClient? httpClient = null)
    {
        _az = az ?? throw new ArgumentNullException(nameof(az));
        _delay = delay ?? Task.Delay;
        _httpClient = httpClient ?? SharedHttpClient;
    }

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>
    /// Ensures <paramref name="resourceGroupName"/> exists, creating it in <paramref name="location"/>
    /// when absent.
    /// </summary>
    public async Task<bool> EnsureResourceGroupAsync(
        string resourceGroupName,
        string? location,
        CancellationToken cancellationToken)
    {
        var existsResult = await _az.TryRunAsync(
            ["group", "exists", "--name", resourceGroupName, "--output", "tsv"],
            cancellationToken).ConfigureAwait(false);

        if (existsResult.Succeeded && string.Equals(existsResult.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(location))
        {
            throw new CommandException(
                $"Resource group '{resourceGroupName}' does not exist. Pass --location <azure-region> with --create-resource-group to create it.");
        }

        CliOutput.WriteLine($"Creating resource group '{resourceGroupName}' in '{location}'...");
        await _az.EnsureSuccessAsync(
            ["group", "create", "--name", resourceGroupName, "--location", location],
            cancellationToken,
            $"Failed to create resource group '{resourceGroupName}' in '{location}'.").ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Registers any unregistered Azure resource providers required by the selected storage and
    /// networking configuration. Failures due to missing subscription-level permissions warn
    /// clearly with the exact admin commands instead of aborting prematurely.
    /// </summary>
    public async Task EnsureProvidersRegisteredAsync(
        StorageProviderChoice storageProvider,
        bool usesStarterNetwork,
        CancellationToken cancellationToken)
    {
        var required = new HashSet<string>(DoctorService.RequiredProvidersFor(storageProvider), StringComparer.OrdinalIgnoreCase);
        if (usesStarterNetwork)
        {
            required.Add("Microsoft.Network");
        }

        var states = await ReadProviderStatesAsync(cancellationToken).ConfigureAwait(false);
        if (states is null)
        {
            return;
        }

        var missing = required
            .Where(ns => !states.TryGetValue(ns, out var state) || !string.Equals(state, "Registered", StringComparison.OrdinalIgnoreCase))
            .OrderBy(ns => ns, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (missing.Count == 0)
        {
            return;
        }

        var waitingFor = new List<string>();
        var permissionFailures = new List<string>();

        foreach (var ns in missing)
        {
            CliOutput.WriteLine($"Registering Azure resource provider '{ns}'...");
            var reg = await _az.TryRunAsync(["provider", "register", "--namespace", ns], cancellationToken).ConfigureAwait(false);
            if (reg.Succeeded)
            {
                waitingFor.Add(ns);
            }
            else
            {
                permissionFailures.Add(ns);
            }
        }

        if (permissionFailures.Count > 0)
        {
            var commands = string.Join(" && ", permissionFailures.Select(ns => $"az provider register --namespace {ns}"));
            CliOutput.WriteLine(
                $"Warning: could not register provider(s) ({string.Join(", ", permissionFailures)}). " +
                $"Ask a subscription admin to run once: {commands}");
        }

        if (waitingFor.Count == 0)
        {
            return;
        }

        for (var attempt = 0; attempt < ProviderPollAttempts; attempt++)
        {
            var updated = await ReadProviderStatesAsync(cancellationToken).ConfigureAwait(false);
            if (updated is null)
            {
                return;
            }

            var stillPending = waitingFor
                .Where(ns => !updated.TryGetValue(ns, out var state) || !string.Equals(state, "Registered", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (stillPending.Count == 0)
            {
                CliOutput.WriteLine($"Registered Azure resource provider(s): {string.Join(", ", waitingFor)}.");
                return;
            }

            if (attempt < ProviderPollAttempts - 1)
            {
                await _delay(ProviderPollInterval, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                CliOutput.WriteLine(
                    $"Notice: provider(s) still registering ({string.Join(", ", stillPending)}). Continuing deployment.");
            }
        }
    }

    /// <summary>
    /// Best-effort probe of the deployed WebApp's <c>/health</c> endpoint to confirm startup.
    /// </summary>
    public async Task<WebAppHealthProbeResult> ProbeWebAppHealthAsync(string webAppName, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://{webAppName}.azurewebsites.net/health");
        try
        {
            using var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new WebAppHealthProbeResult(true, code, $"Healthy (HTTP {code})");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect or HttpStatusCode.Found)
            {
                return new WebAppHealthProbeResult(true, code, $"Responding and enforcing sign-in (HTTP {code})");
            }

            return new WebAppHealthProbeResult(false, code, $"Returned HTTP {code} (the app may still be warming up).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new WebAppHealthProbeResult(false, null, $"Could not reach {uri} yet ({ex.Message}).");
        }
    }

    /// <summary>
    /// Derives /24 resolver and webapp subnet prefixes from a /22 (or larger) IPv4 CIDR block,
    /// e.g. <c>10.42.0.0/22</c> -> (<c>10.42.0.0/24</c>, <c>10.42.1.0/24</c>).
    /// </summary>
    internal static (string VnetPrefix, string ResolverSubnetPrefix, string WebAppSubnetPrefix) ComputeStarterNetworkPrefixes(string? vnetAddressPrefix)
    {
        if (string.IsNullOrWhiteSpace(vnetAddressPrefix))
        {
            return ("10.42.0.0/22", "10.42.0.0/24", "10.42.1.0/24");
        }

        var trimmed = vnetAddressPrefix.Trim();
        var parts = trimmed.Split('/');
        if (parts.Length != 2
            || !IPAddress.TryParse(parts[0], out var ip)
            || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var prefixLength)
            || prefixLength is < 8 or > 23)
        {
            throw new CommandException(
                $"Invalid --vnet-address-prefix value '{vnetAddressPrefix}'. Expected an IPv4 CIDR block with prefix /8 through /23 (for example '10.42.0.0/22').");
        }

        var bytes = ip.GetAddressBytes();
        var raw = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        var mask = uint.MaxValue << (32 - prefixLength);
        var networkBase = raw & mask;
        var resolverBase = networkBase;
        var webAppBase = networkBase + 256u;

        return (
            $"{FormatIpv4(networkBase)}/{prefixLength}",
            $"{FormatIpv4(resolverBase)}/24",
            $"{FormatIpv4(webAppBase)}/24");
    }

    private static string FormatIpv4(uint value) =>
        new IPAddress([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]).ToString();

    private async Task<Dictionary<string, string>?> ReadProviderStatesAsync(CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            ["provider", "list", "--query", "[].{ns:namespace,state:registrationState}", "--output", "json"],
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("ns", out var nsProp) && item.TryGetProperty("state", out var stateProp))
                    {
                        var ns = nsProp.GetString();
                        var state = stateProp.GetString();
                        if (!string.IsNullOrWhiteSpace(ns) && !string.IsNullOrWhiteSpace(state))
                        {
                            map[ns] = state;
                        }
                    }
                }
            }

            return map;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
