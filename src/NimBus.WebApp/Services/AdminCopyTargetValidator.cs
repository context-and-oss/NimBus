using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using NimBus.Alerts;

namespace NimBus.WebApp.Services;

/// <summary>
/// Parsed, validated Cosmos DB copy destination. Holds the canonical HTTPS endpoint URI,
/// its lowercase host name (safe for audit logging), and the account key (never logged).
/// </summary>
public sealed record ValidatedAdminCopyTarget(Uri EndpointUri, string TargetHost, string AccountKey);

/// <summary>
/// Raised when an admin copy destination fails target validation (invalid connection string,
/// non-HTTPS or non-Cosmos endpoint, or non-public destination address). Messages are safe to
/// return to callers and never echo the account key or connection string.
/// </summary>
public sealed class AdminCopyTargetException : Exception
{
    /// <summary>Creates the exception with a sanitized validation message.</summary>
    public AdminCopyTargetException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Validates admin Cosmos copy targets so the WebApp connects only to public HTTPS Azure Cosmos DB
/// accounts and extracts the canonical host name for auditing.
/// </summary>
public interface IAdminCopyTargetValidator
{
    /// <summary>
    /// Parses <paramref name="connectionString"/> strictly, verifies that its endpoint is an HTTPS
    /// Azure Cosmos DB host on port 443, and verifies that DNS resolves exclusively to public
    /// addresses under <see cref="AlertWebhookConnectGuard"/>.
    /// </summary>
    Task<ValidatedAdminCopyTarget> ValidateAsync(string? connectionString, CancellationToken cancellationToken = default);
}

/// <summary>
/// Strict validator and guarded <see cref="CosmosClientOptions"/> builder for cross-account
/// admin Cosmos copy.
/// </summary>
public sealed class AdminCopyTargetValidator : IAdminCopyTargetValidator
{
    /// <summary>Sanitized error returned when a connection is blocked by the network connect guard.</summary>
    public const string BlockedTargetMessage =
        "Target Cosmos DB endpoint did not resolve exclusively to public network addresses.";

    // Authoritative Azure Cosmos DB endpoint suffixes (public Azure, Azure US Government, Azure China).
    private static readonly string[] AllowedCosmosSuffixes =
    [
        ".documents.azure.com",
        ".documents.azure.us",
        ".documents.azure.cn",
    ];

    // Pooled direct handler matching AlertWebhookSender: redirects and proxies disabled so
    // AlertWebhookConnectGuard.ConnectAsync always inspects the actual destination IP.
    private static readonly SocketsHttpHandler SharedGuardedHandler = new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = AlertWebhookConnectGuard.ConnectAsync,
    };

    /// <summary>Default validator using system DNS resolution.</summary>
    public static readonly AdminCopyTargetValidator Default = new();

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveAddresses;

    /// <summary>Creates a validator backed by system DNS.</summary>
    public AdminCopyTargetValidator()
        : this(Dns.GetHostAddressesAsync)
    {
    }

    internal AdminCopyTargetValidator(Func<string, CancellationToken, Task<IPAddress[]>> resolveAddresses)
    {
        _resolveAddresses = resolveAddresses ?? throw new ArgumentNullException(nameof(resolveAddresses));
    }

    /// <inheritdoc />
    public async Task<ValidatedAdminCopyTarget> ValidateAsync(string? connectionString, CancellationToken cancellationToken = default)
    {
        var (endpointRaw, accountKey) = ParseConnectionString(connectionString);
        var endpointUri = ValidateEndpointUri(endpointRaw);
        var targetHost = endpointUri.Host.ToLowerInvariant();

        IPAddress[] addresses;
        try
        {
            addresses = await _resolveAddresses(targetHost, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            throw new AdminCopyTargetException("Target Cosmos DB host could not be resolved.");
        }

        if (addresses.Length == 0 || addresses.Any(address => !AlertWebhookConnectGuard.IsPublic(address)))
        {
            throw new AdminCopyTargetException(BlockedTargetMessage);
        }

        var canonicalUri = new Uri($"https://{targetHost}:443/");
        return new ValidatedAdminCopyTarget(canonicalUri, targetHost, accountKey);
    }

    /// <summary>
    /// Builds <see cref="CosmosClientOptions"/> constrained to Gateway HTTPS mode, pinned to the
    /// validated endpoint (<see cref="CosmosClientOptions.LimitToEndpoint"/>), and routed through
    /// <see cref="AlertWebhookConnectGuard.ConnectAsync"/> with proxies and redirects disabled.
    /// </summary>
    public static CosmosClientOptions CreateGuardedClientOptions() => new()
    {
        ConnectionMode = ConnectionMode.Gateway,
        LimitToEndpoint = true,
        // CosmosClient disposes the HttpClient returned by HttpClientFactory when the client is
        // disposed; keep disposeHandler: false so the shared pooled handler remains reusable.
        HttpClientFactory = static () => new HttpClient(SharedGuardedHandler, disposeHandler: false),
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="exception"/> (or an inner exception)
    /// indicates <see cref="AlertWebhookConnectGuard"/> blocked the outbound socket.
    /// </summary>
    public static bool IsBlockedTargetException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is AlertWebhookBlockedException)
            return true;

        if (exception is AggregateException aggregate)
            return aggregate.InnerExceptions.Any(IsBlockedTargetException);

        return exception.InnerException is not null && IsBlockedTargetException(exception.InnerException);
    }

    private static (string Endpoint, string AccountKey) ParseConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new AdminCopyTargetException(
                "TargetConnectionString is required and must contain AccountEndpoint and AccountKey.");
        }

        string? endpoint = null;
        string? accountKey = null;

        foreach (var rawSegment in connectionString.Split(';'))
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0)
                continue;

            var equalsIndex = segment.IndexOf('=', StringComparison.Ordinal);
            if (equalsIndex <= 0)
            {
                throw new AdminCopyTargetException(
                    "TargetConnectionString must contain only AccountEndpoint and AccountKey entries.");
            }

            var key = segment[..equalsIndex].Trim();
            var value = segment[(equalsIndex + 1)..].Trim();

            if (key.Equals("AccountEndpoint", StringComparison.OrdinalIgnoreCase))
            {
                if (endpoint is not null)
                    throw new AdminCopyTargetException("TargetConnectionString must not repeat AccountEndpoint.");
                endpoint = value;
            }
            else if (key.Equals("AccountKey", StringComparison.OrdinalIgnoreCase))
            {
                if (accountKey is not null)
                    throw new AdminCopyTargetException("TargetConnectionString must not repeat AccountKey.");
                accountKey = value;
            }
            else
            {
                throw new AdminCopyTargetException(
                    "TargetConnectionString must contain only AccountEndpoint and AccountKey entries.");
            }
        }

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(accountKey))
        {
            throw new AdminCopyTargetException(
                "TargetConnectionString must include non-empty AccountEndpoint and AccountKey values.");
        }

        return (endpoint, accountKey);
    }

    private static Uri ValidateEndpointUri(string endpointRaw)
    {
        if (!Uri.TryCreate(endpointRaw, UriKind.Absolute, out var uri))
            throw new AdminCopyTargetException("Target AccountEndpoint must be a valid HTTPS Azure Cosmos DB URL.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new AdminCopyTargetException("Target AccountEndpoint must use HTTPS.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new AdminCopyTargetException("Target AccountEndpoint must not include user credentials.");

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new AdminCopyTargetException("Target AccountEndpoint must not include a query string or fragment.");

        if (!string.IsNullOrEmpty(uri.AbsolutePath) && uri.AbsolutePath != "/")
            throw new AdminCopyTargetException("Target AccountEndpoint must not include a path.");

        if (uri.Port != 443)
            throw new AdminCopyTargetException("Target AccountEndpoint must use HTTPS port 443.");

        if (uri.HostNameType != UriHostNameType.Dns)
            throw new AdminCopyTargetException("Target AccountEndpoint must specify an Azure Cosmos DB DNS hostname.");

        var host = uri.Host;
        if (!IsAllowedCosmosHost(host))
        {
            throw new AdminCopyTargetException(
                "Target AccountEndpoint host must be an Azure Cosmos DB endpoint (*.documents.azure.com, *.documents.azure.us, or *.documents.azure.cn).");
        }

        return uri;
    }

    private static bool IsAllowedCosmosHost(string host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253 || host.EndsWith('.'))
            return false;

        foreach (var suffix in AllowedCosmosSuffixes)
        {
            if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                continue;

            var prefix = host[..^suffix.Length];
            if (prefix.Length == 0 || prefix.StartsWith('.') || prefix.EndsWith('.'))
                return false;

            // Validate every DNS label before the suffix so malformed labels cannot slip through.
            var labels = prefix.Split('.');
            foreach (var label in labels)
            {
                if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                    return false;

                foreach (var ch in label)
                {
                    if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                        return false;
                }
            }

            return true;
        }

        return false;
    }
}
