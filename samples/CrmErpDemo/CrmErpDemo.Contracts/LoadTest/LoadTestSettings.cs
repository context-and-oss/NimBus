using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace CrmErpDemo.Contracts.LoadTest;

/// <summary>
/// Explicit opt-in for the load-test routes on crm-api and erp-api
/// (docs/plan/2026-11-30-crmerp-load-test.md). The AppHost sets <c>LoadTest__Enabled=true</c>
/// only under <c>NIMBUS_LOADTEST=true</c>; a normal demo run maps nothing.
/// </summary>
public static class LoadTestSettings
{
    /// <summary>The configuration key that maps the load-test routes.</summary>
    public const string EnabledKey = "LoadTest:Enabled";

    /// <summary>The route prefix of every load-test route.</summary>
    public const string RoutePrefix = "/api/admin/load-test";

    /// <summary>The longest run id the routes accept.</summary>
    public const int MaxRunIdLength = 32;

    /// <summary>Whether the load-test routes are mapped.</summary>
    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue<bool>(EnabledKey);

    /// <summary>A run id is 1 to 32 ASCII letters or digits, so it is safe inside a name prefix.</summary>
    public static bool IsValidRunId(string? runId) =>
        runId is { Length: > 0 and <= MaxRunIdLength } && runId.All(char.IsAsciiLetterOrDigit);

    /// <summary>The prefix of every account name the load-test tool creates in a run.</summary>
    public static string NamePrefix(string runId) => $"lt-{runId}-";

    /// <summary>The account name of the <paramref name="sequence"/>th transaction of a run.</summary>
    public static string AccountName(string runId, long sequence) =>
        NamePrefix(runId) + sequence.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads the sequence number back from a name made by <see cref="AccountName"/>. Anything after
    /// the number (a version suffix such as <c>-v3</c>) is ignored.
    /// </summary>
    public static bool TryParseSequence(string runId, string name, out long sequence)
    {
        sequence = 0;
        var prefix = NamePrefix(runId);
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = name.AsSpan(prefix.Length);
        var end = rest.IndexOf('-');
        var digits = end < 0 ? rest : rest[..end];
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
    }

    /// <summary>
    /// Maps <c>GET /api/admin/load-test</c>, which reports the settings the AppHost applied, and
    /// returns the group for the service's own routes. Maps nothing and returns <c>null</c> unless
    /// <see cref="EnabledKey"/> is set, the same shape as <c>MapE2eControls</c>.
    /// </summary>
    public static RouteGroupBuilder? MapLoadTestGroup(this IEndpointRouteBuilder routes, IConfiguration configuration, string service)
    {
        if (!IsEnabled(configuration)) return null;
        var group = routes.MapGroup(RoutePrefix);
        var info = LoadTestTargetInfo.From(configuration, service);
        group.MapGet("/", () => Results.Ok(info));
        return group;
    }
}

/// <summary>
/// What a load-test target says about itself: the preset and settings the AppHost applied, the
/// broker and the message store. The tool copies it into every report.
/// </summary>
/// <param name="Enabled">Always true; the route exists only when the switch is on.</param>
/// <param name="Service">The answering service, <c>crm-api</c> or <c>erp-api</c>.</param>
/// <param name="Preset">The AppHost preset, <c>shipped</c> or <c>tuned</c>, or null when unknown.</param>
/// <param name="Settings">The receiver and outbox settings the AppHost applied, one per line.</param>
/// <param name="Broker">The broker the AppHost started: <c>emulator</c> or <c>azure</c>.</param>
/// <param name="StoreProvider">The NimBus message store: <c>sqlserver</c> or <c>cosmos</c>.</param>
public sealed record LoadTestTargetInfo(
    bool Enabled, string Service, string? Preset, string? Settings, string? Broker, string? StoreProvider)
{
    /// <summary>Reads the values the AppHost passes as <c>LoadTest__*</c> settings.</summary>
    public static LoadTestTargetInfo From(IConfiguration configuration, string service) => new(
        true,
        service,
        configuration["LoadTest:Preset"],
        configuration["LoadTest:Settings"],
        configuration["LoadTest:Broker"],
        configuration["LoadTest:StoreProvider"]);
}
