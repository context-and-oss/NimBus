using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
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
/// <remarks>
/// The injector admits at most as many requests at a time as the HTTP client has connections, so a
/// request never waits unseen in the client's connection pool. It waits here instead, where the wait
/// is measured: a request's <see cref="RequestRecord.Sent"/> time is taken when it is admitted, and
/// send lag counts from there. A request that gets no connection within the admission timeout is
/// given up as failed, so a slow target cannot keep the tool sending long after the schedule ended.
/// </remarks>
internal sealed class RoundTripInjector : IDisposable
{
    private static readonly Uri AccountsPath = new("api/accounts", UriKind.Relative);
    private static readonly MediaTypeHeaderValue JsonMediaType = new("application/json") { CharSet = "utf-8" };
    private readonly HttpClient _crm;
    private readonly string _runId;
    private readonly IReadOnlyList<string> _countries;
    private readonly ILoadClock _clock;
    private readonly RequestLog _log;
    private readonly SemaphoreSlim _admission;
    private readonly TimeSpan _admissionTimeout;

    /// <summary>Creates the injector.</summary>
    /// <param name="crm">The client for crm-api.</param>
    /// <param name="runId">The run id that tags every account.</param>
    /// <param name="countries">The account countries, rotated.</param>
    /// <param name="clock">The run clock.</param>
    /// <param name="log">Where every request and its outcome is recorded.</param>
    /// <param name="maxInFlight">Most requests in the HTTP client at once; the client's connection limit.</param>
    /// <param name="admissionTimeout">How long a request waits for a free connection before it is given up.</param>
    public RoundTripInjector(
        HttpClient crm, string runId, IReadOnlyList<string> countries, ILoadClock clock, RequestLog log, int maxInFlight, TimeSpan admissionTimeout)
    {
        ArgumentNullException.ThrowIfNull(countries);
        if (countries.Count == 0) throw new ArgumentException("At least one country is needed.", nameof(countries));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInFlight, 1);
        _crm = crm;
        _runId = runId;
        _countries = countries;
        _clock = clock;
        _log = log;
        _admission = new SemaphoreSlim(maxInFlight, maxInFlight);
        _admissionTimeout = admissionTimeout;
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

    /// <inheritdoc />
    public void Dispose() => _admission.Dispose();

    private async Task SendAsync(SendSlot slot, CancellationToken cancellationToken)
    {
        // Leave the scheduler's thread at once, so issuing the next request never waits on this one.
        await Task.Yield();
        var account = new { legalName = LoadTestSettings.AccountName(_runId, slot.Sequence), countryCode = CountryFor(slot.Sequence) };
        var body = JsonSerializer.SerializeToUtf8Bytes(account, TargetHttp.Json);

        bool admitted;
        try
        {
            admitted = await _admission.WaitAsync(_admissionTimeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Fail(slot, _clock.Elapsed, "cancelled before it was sent");
            return;
        }

        if (!admitted)
        {
            Fail(slot, _clock.Elapsed, $"no free connection to crm-api within {_admissionTimeout.TotalSeconds:0} s");
            return;
        }

        // Admitted: from here the request goes straight to a connection, so this is when it was sent.
        var sent = _clock.Elapsed;
        try
        {
            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = JsonMediaType;
            using var response = await _crm.PostAsync(AccountsPath, content, cancellationToken);
            var accepted = response.StatusCode == HttpStatusCode.Created;
            _log.OnCompleted(new RequestRecord(
                slot.Sequence, slot.StepIndex, slot.Due, sent, _clock.Elapsed, accepted, (int)response.StatusCode,
                accepted ? null : $"HTTP {(int)response.StatusCode}"));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            Fail(slot, sent, exception is HttpRequestException ? $"{exception.GetType().Name}: {exception.Message}" : "timeout or cancelled");
        }
        finally
        {
            _admission.Release();
        }
    }

    private void Fail(SendSlot slot, TimeSpan sent, string reason) =>
        _log.OnCompleted(new RequestRecord(slot.Sequence, slot.StepIndex, slot.Due, sent, _clock.Elapsed, false, 0, reason));
}
