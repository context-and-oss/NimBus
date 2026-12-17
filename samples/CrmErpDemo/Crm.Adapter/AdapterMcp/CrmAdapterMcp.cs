using Crm.Adapter.Clients;
using NimBus.Adapter.Mcp;

namespace Crm.Adapter.AdapterMcp;

/// <summary>
/// Wires the CRM adapter's MCP server (<c>docs/adapter-mcp.md</c>): the crm-api client
/// with its call log, and the server itself at <c>/mcp</c> when the deployment gives it an Entra
/// tenant and audience.
/// </summary>
public static class CrmAdapterMcp
{
    private const string Accounts = "accounts";
    private const string External = "external";
    private const string Contacts = "contacts";
    private const string Upsert = "upsert";
    private const string Orders = "orders";

    /// <summary>
    /// Registers the crm-api client the handlers write through, recording each call that names an
    /// account or a contact in the <see cref="AdapterCallLog"/>, so <c>adapter_get_last_call</c> can
    /// tell what CRM answered. The call log is outside the outage simulation, so it records the
    /// simulated 503s as the handlers see them. Needs an <see cref="IErrorModeClient"/>.
    /// </summary>
    /// <param name="services">The adapter's services.</param>
    /// <param name="crmApiBaseUrl">crm-api's base URL.</param>
    public static IHttpClientBuilder AddCrmApiClient(IServiceCollection services, string crmApiBaseUrl)
    {
        services.AddTransient<CrmOutageSimulationHandler>();
        return services
            .AddHttpClient<ICrmApiClient, CrmApiClient>(c => c.BaseAddress = new Uri(crmApiBaseUrl))
            .AddAdapterCallLog(CrmAdapterSystem.Account, AccountKey)
            .AddAdapterCallLog(CrmAdapterSystem.Contact, ContactKey)
            .AddAdapterCallLog(CrmAdapterSystem.Order, OrderKey)
            .AddHttpMessageHandler<CrmOutageSimulationHandler>();
    }

    /// <summary>
    /// Registers the MCP server when <c>AdapterMcp:TenantId</c> and <c>AdapterMcp:Audience</c> are
    /// both set, and returns whether it did. Without them <see cref="MapServer"/> maps nothing and
    /// <c>/mcp</c> answers 404: a local run and a deployment without an adapter registration serve
    /// no MCP server and still start.
    /// </summary>
    /// <param name="services">The adapter's services.</param>
    /// <param name="configuration">The adapter's configuration.</param>
    public static bool AddServer(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(AdapterMcpOptions.SectionName);
        if (string.IsNullOrWhiteSpace(section[nameof(AdapterMcpOptions.TenantId)])
            || string.IsNullOrWhiteSpace(section[nameof(AdapterMcpOptions.Audience)]))
        {
            return false;
        }

        services.AddAdapterMcp<CrmAdapterSystem>(configuration);
        return true;
    }

    /// <summary>Maps the server at <c>/mcp</c> when <see cref="AddServer"/> registered it.</summary>
    /// <param name="endpoints">The adapter's routes.</param>
    public static void MapServer(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints.ServiceProvider.GetService<AdapterMcpHandler>() is not null)
            endpoints.MapAdapterMcp("/mcp");
    }

    /// <summary>
    /// The account a request to crm-api is about: the ERP customer id after <c>accounts/external/</c>,
    /// as in <c>/api/accounts/external/{id}</c> and <c>…/{id}/deleted</c>, in lower-case form. Null for
    /// any other request, among them <c>link-erp</c>, which names the CRM account id instead.
    /// </summary>
    /// <param name="request">The outgoing request.</param>
    public static string? AccountKey(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var segments = Segments(request);
        var at = Array.IndexOf(segments, External);
        return at >= 2 && segments[at - 1] == Accounts ? GuidAt(segments, at + 1) : null;
    }

    /// <summary>
    /// The contact a request to crm-api is about: the contact id after <c>contacts/</c> or
    /// <c>contacts/upsert/</c>, as in <c>/api/contacts/{id}</c>, <c>…/{id}/deleted</c> and
    /// <c>/api/contacts/upsert/{id}</c>, in lower-case form. Null for any other request.
    /// </summary>
    /// <param name="request">The outgoing request.</param>
    public static string? ContactKey(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var segments = Segments(request);
        var at = Array.IndexOf(segments, Contacts);
        if (at < 0)
            return null;
        return at + 1 < segments.Length && segments[at + 1] == Upsert ? GuidAt(segments, at + 2) : GuidAt(segments, at + 1);
    }

    /// <summary>
    /// The order a request to crm-api is about: the order id after <c>orders/</c>, as in
    /// <c>/api/orders/{id}</c> and <c>/api/orders/{id}/status</c>, in lower-case form. Null for any
    /// other request.
    /// </summary>
    /// <param name="request">The outgoing request.</param>
    public static string? OrderKey(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var segments = Segments(request);
        var at = Array.IndexOf(segments, Orders);
        return at < 0 ? null : GuidAt(segments, at + 1);
    }

    private static string[] Segments(HttpRequestMessage request)
        => request.RequestUri?.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string? GuidAt(string[] segments, int index)
        => index < segments.Length && Guid.TryParse(segments[index], out var id) ? id.ToString("D") : null;
}
