using System.Net;
using System.Net.Http.Json;
using CrmErpDemo.Contracts.Endpoints;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Injection;

/// <summary>
/// The <c>roundtrip</c> path: one <c>POST /api/accounts</c> on crm-api per transaction. The account
/// is named <c>lt-{runId}-{n}</c>, and its country rotates over the countries the regional hubs
/// claim, so every account reaches ERP and one hub and none lands on the unrouted hub.
/// </summary>
internal sealed class RoundTripInjector
{
    private static readonly Uri AccountsPath = new("api/accounts", UriKind.Relative);
    private readonly HttpClient _crm;
    private readonly string _runId;
    private readonly IReadOnlyList<string> _countries;
    private readonly ILoadClock _clock;
    private readonly RequestLog _log;

    /// <summary>Creates the injector.</summary>
    public RoundTripInjector(HttpClient crm, string runId, IReadOnlyList<string> countries, ILoadClock clock, RequestLog log)
    {
        ArgumentNullException.ThrowIfNull(countries);
        if (countries.Count == 0) throw new ArgumentException("At least one country is needed.", nameof(countries));
        _crm = crm;
        _runId = runId;
        _countries = countries;
        _clock = clock;
        _log = log;
    }

    /// <summary>The seven countries the Nordic and DACH hubs claim, in catalog order.</summary>
    public static IReadOnlyList<string> RoutedCountries =>
        RegionalHubs.All.Where(hub => !hub.IsUnrouted).SelectMany(hub => hub.Countries).ToList();

    /// <summary>The country of the <paramref name="sequence"/>th transaction.</summary>
    public string CountryFor(long sequence) => _countries[(int)(sequence % _countries.Count)];

    /// <summary>Starts the request for <paramref name="slot"/> and returns without waiting for it.</summary>
    public Task Fire(SendSlot slot, CancellationToken cancellationToken)
    {
        _log.OnIssued(slot);
        return SendAsync(slot, cancellationToken);
    }

    private async Task SendAsync(SendSlot slot, CancellationToken cancellationToken)
    {
        // Leave the scheduler's thread at once, so issuing the next request never waits on this one.
        await Task.Yield();
        var account = new { legalName = LoadTestSettings.AccountName(_runId, slot.Sequence), countryCode = CountryFor(slot.Sequence) };
        try
        {
            using var response = await _crm.PostAsJsonAsync(AccountsPath, account, TargetHttp.Json, cancellationToken);
            var accepted = response.StatusCode == HttpStatusCode.Created;
            _log.OnCompleted(new RequestRecord(
                slot.Sequence, slot.StepIndex, slot.Issued, _clock.Elapsed, accepted, (int)response.StatusCode,
                accepted ? null : $"HTTP {(int)response.StatusCode}"));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            var reason = exception is HttpRequestException ? $"{exception.GetType().Name}: {exception.Message}" : "timeout or cancelled";
            _log.OnCompleted(new RequestRecord(slot.Sequence, slot.StepIndex, slot.Issued, _clock.Elapsed, false, 0, reason));
        }
    }
}
