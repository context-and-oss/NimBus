using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Attaches a Microsoft Entra bearer token scoped to Azure Resource Manager
/// (<c>https://management.azure.com/.default</c>) on outbound Cost Management requests.
/// </summary>
internal sealed class ArmAuthenticationHandler : DelegatingHandler
{
    /// <summary>The token scope for Azure Resource Manager.</summary>
    internal const string Scope = "https://management.azure.com/.default";

    private static readonly TokenRequestContext TokenRequest = new([Scope]);

    private readonly TokenCredential _credential;

    /// <summary>Creates the handler.</summary>
    /// <param name="credential">Credential used to acquire ARM access tokens.</param>
    public ArmAuthenticationHandler(TokenCredential credential)
    {
        _credential = credential ?? throw new ArgumentNullException(nameof(credential));
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await _credential.GetTokenAsync(TokenRequest, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
