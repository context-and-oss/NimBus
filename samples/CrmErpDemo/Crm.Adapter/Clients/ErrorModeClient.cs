using System.Net.Http.Json;

namespace Crm.Adapter.Clients;

public interface IErrorModeClient
{
    Task<bool> IsErrorModeEnabledAsync(CancellationToken cancellationToken);

    /// <summary>
    /// For the adapter MCP server's <c>adapter_get_health</c>: whether crm-api answered, and whether
    /// the outage is on. Unlike <see cref="IsErrorModeEnabledAsync"/> it tells an unreachable CRM
    /// from one that answered.
    /// </summary>
    Task<CrmModeProbe> ProbeAsync(CancellationToken cancellationToken);
}

/// <summary>What the outage flag's read found.</summary>
/// <param name="Reachable">Whether crm-api answered the read.</param>
/// <param name="Outage">Whether the demo outage is on, so every crm-api call answers 503.</param>
/// <param name="Problem">Why crm-api is not reachable: the kind only, never a host or a message.</param>
public sealed record CrmModeProbe(bool Reachable, bool Outage, string? Problem);

/// <summary>
/// Reads the demo outage flag from crm-api. Fail-open with a short timeout and
/// swallow-all: if the flag cannot be read, assume off — and, critically, never
/// let a TaskCanceledException escape into the handler path, where it would be
/// mistaken for a downstream timeout by anything inspecting exception chains.
/// Mirrors Erp.Adapter.Functions' ServiceModeClient.
/// </summary>
public sealed class ErrorModeClient(HttpClient http, ILogger<ErrorModeClient> logger) : IErrorModeClient
{
    public async Task<bool> IsErrorModeEnabledAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await http.GetFromJsonAsync<ModeResponse>("/api/admin/error-mode", cancellationToken);
            return response?.Enabled ?? false;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read CRM error-mode flag — assuming disabled.");
            return false;
        }
    }

    public async Task<CrmModeProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var mode = await http.GetFromJsonAsync<ModeResponse>("/api/admin/error-mode", cancellationToken);
            return new CrmModeProbe(Reachable: true, Outage: mode?.Enabled ?? false, Problem: null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status)
        {
            return new CrmModeProbe(Reachable: false, Outage: false, Problem: $"crm-api answered {(int)status}");
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            && !cancellationToken.IsCancellationRequested)
        {
            // The kind only: the message can name hosts and ports.
            return new CrmModeProbe(Reachable: false, Outage: false, Problem: $"crm-api did not answer ({ex.GetType().Name})");
        }
    }

    private sealed record ModeResponse(bool Enabled, DateTimeOffset ChangedAt);
}
