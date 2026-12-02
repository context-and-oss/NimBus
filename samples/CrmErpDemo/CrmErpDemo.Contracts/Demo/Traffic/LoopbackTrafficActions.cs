using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using CrmErpDemo.Contracts.Security;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;

namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>
/// The address an API reaches itself on. Resolved on first use, after the server has bound its
/// listeners: in Container Apps that is <c>http://[::]:8080</c>, which becomes <c>http://localhost:8080</c>.
/// </summary>
public sealed partial class LoopbackAddress(Func<Uri> resolve)
{
    private readonly Lazy<Uri> _address = new(resolve);

    /// <summary>The API's own base address.</summary>
    public Uri Value => _address.Value;

    /// <summary>Reads the address from the running server's listeners.</summary>
    public static LoopbackAddress FromServer(IServer server) => new(() =>
        Pick(server.Features.Get<IServerAddressesFeature>()?.Addresses ?? []));

    /// <summary>
    /// The first plain-HTTP listener (or the first listener when there is none), with a wildcard
    /// host replaced by <c>localhost</c>.
    /// </summary>
    public static Uri Pick(IEnumerable<string> addresses)
    {
        var all = addresses.ToList();
        var chosen = all.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault()
            ?? throw new InvalidOperationException("The server has no listening address to send simulated traffic to.");
        return new Uri(WildcardHost().Replace(chosen, "${scheme}localhost") + "/");
    }

    [GeneratedRegex(@"^(?<scheme>https?://)(\+|\*|\[::\]|0\.0\.0\.0)", RegexOptions.IgnoreCase)]
    private static partial Regex WildcardHost();
}

/// <summary>
/// The shared HTTP plumbing of the simulated users: one page of live rows per list read, JSON
/// writes, and the demo service key when the deployment requires sign-in, as the adapters send it.
/// Each API derives its own actions from it.
/// </summary>
public abstract class LoopbackTrafficActions(HttpClient http, LoopbackAddress loopback, IConfiguration configuration)
    : ITrafficActions
{
    private readonly string? _serviceKey = configuration[DemoSignIn.ServiceKeyConfigKey] is { Length: > 0 } key ? key : null;
    private DemoFakeData? _fake;

    /// <summary>The random source for choices and fake data; tests set a seeded one.</summary>
    public Random Random { get; init; } = Random.Shared;

    /// <summary>The fake data the simulated users type.</summary>
    protected DemoFakeData Fake => _fake ??= new DemoFakeData(Random, Countries);

    /// <summary>The countries this API's form offers.</summary>
    protected abstract IReadOnlyList<string> Countries { get; }

    /// <inheritdoc />
    public abstract Task<string> RunAsync(TrafficActionKind kind, TrafficSettings settings, CancellationToken cancellationToken);

    /// <summary>Reads up to 100 live (not deleted) rows of a list route.</summary>
    protected async Task<IReadOnlyList<T>> ListAsync<T>(string route, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, $"{route}?deleted=false&page=1&pageSize=100", body: null);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<List<T>>(JsonSerializerOptions.Web, cancellationToken).ConfigureAwait(false) ?? [];
    }

    /// <summary>Sends a write and returns the API's answer.</summary>
    protected async Task<T> WriteAsync<T>(HttpMethod method, string route, object? body, CancellationToken cancellationToken)
    {
        using var request = Request(method, route, body);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, cancellationToken).ConfigureAwait(false)
            ?? throw new HttpRequestException($"{method} {route} answered without a body.");
    }

    private HttpRequestMessage Request(HttpMethod method, string route, object? body)
    {
        var request = new HttpRequestMessage(method, new Uri(loopback.Value, route.TrimStart('/')));
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonSerializerOptions.Web);
        if (_serviceKey is not null) request.Headers.Add(DemoSignIn.ServiceKeyHeader, _serviceKey);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException(
                $"{request.Method} {request.RequestUri!.AbsolutePath} answered {(int)response.StatusCode} ({response.ReasonPhrase}).",
                inner: null,
                response.StatusCode);
        }

        return response;
    }
}
