using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
/// <para>
/// In <c>hot-session</c> the run creates a few accounts and then updates them in turn
/// (<c>PUT /api/accounts/{id}</c>), each update naming the account <c>lt-{runId}-{n}-v{version}</c>.
/// An account is one NimBus session, so its messages must be handled in order, and its ERP customer
/// must end with the name of the last update. One account's requests go out one after another:
/// sent side by side, crm-api could publish them in either order.
/// </para>
/// <para>
/// The injector admits at most as many requests at a time as the HTTP client has connections, so a
/// request never waits unseen in the client's connection pool. It waits here instead, where the wait
/// is measured: a request's <see cref="RequestRecord.Sent"/> time is taken when it is admitted, and
/// send lag counts from there. A request that gets no connection within the admission timeout is
/// given up as failed, so a slow target cannot keep the tool sending long after the schedule ended.
/// </para>
/// </remarks>
internal sealed class RoundTripInjector : ILoadInjector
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
    private readonly int _hotAccounts;
    private readonly KeyedSendOrder _order = new();
    private readonly Guid?[] _accountIds;
    private readonly string?[] _lastNames;
    private long _createsAccepted;

    /// <summary>Creates the injector.</summary>
    /// <param name="crm">The client for crm-api.</param>
    /// <param name="runId">The run id that tags every account.</param>
    /// <param name="countries">The account countries, rotated.</param>
    /// <param name="clock">The run clock.</param>
    /// <param name="log">Where every request and its outcome is recorded.</param>
    /// <param name="maxInFlight">Most requests in the HTTP client at once; the client's connection limit.</param>
    /// <param name="admissionTimeout">How long a request waits for a free connection before it is given up.</param>
    /// <param name="hotAccounts">
    /// <c>hot-session</c>: how many accounts the run creates and then updates in turn. Zero when
    /// every request creates an account.
    /// </param>
    public RoundTripInjector(
        HttpClient crm, string runId, IReadOnlyList<string> countries, ILoadClock clock, RequestLog log, int maxInFlight, TimeSpan admissionTimeout,
        int hotAccounts = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hotAccounts);
        _hotAccounts = hotAccounts;
        _accountIds = new Guid?[hotAccounts];
        _lastNames = new string?[hotAccounts];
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

    /// <summary>Accounts the run created: every accepted request, or in <c>hot-session</c> the accepted creations.</summary>
    public long CreatesAccepted => Interlocked.Read(ref _createsAccepted);

    /// <summary>
    /// <c>hot-session</c>: per account created, the name of the last request crm-api accepted for it.
    /// Null when every request creates an account.
    /// </summary>
    public IReadOnlyDictionary<Guid, string>? ExpectedFinalNames()
    {
        if (_hotAccounts == 0) return null;
        lock (_accountIds)
        {
            return Enumerable.Range(0, _hotAccounts)
                .Where(i => _accountIds[i] is not null && _lastNames[i] is not null)
                .ToDictionary(i => _accountIds[i]!.Value, i => _lastNames[i]!);
        }
    }

    /// <inheritdoc />
    public Task Fire(SendSlot slot, CancellationToken cancellationToken)
    {
        _log.OnIssued(slot);
        // One deadline from the moment it is issued covers the wait for the account's earlier
        // requests and the wait for a connection.
        var deadline = _clock.Elapsed + _admissionTimeout;
        // Queued here, on the scheduler's thread, so an account's requests keep their fire order.
        return _hotAccounts == 0
            ? SendAsync(slot, deadline, cancellationToken)
            : _order.Enqueue(
                (slot.Sequence % _hotAccounts).ToString(System.Globalization.CultureInfo.InvariantCulture),
                () => SendAsync(slot, deadline, cancellationToken));
    }

    /// <inheritdoc />
    public void Dispose() => _admission.Dispose();

    private async Task SendAsync(SendSlot slot, TimeSpan deadline, CancellationToken cancellationToken)
    {
        // Leave the scheduler's thread at once, so issuing the next request never waits on this one.
        await Task.Yield();
        // hot-session: the first request for each account creates it, every later one updates it.
        var index = _hotAccounts == 0 ? 0 : (int)(slot.Sequence % _hotAccounts);
        var version = _hotAccounts == 0 ? 0 : slot.Sequence / _hotAccounts;
        var name = _hotAccounts == 0
            ? LoadTestSettings.AccountName(_runId, slot.Sequence)
            : LoadTestSettings.AccountName(_runId, index) + (version == 0 ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-v{version}"));
        Guid? update = null;
        if (version > 0)
        {
            lock (_accountIds) update = _accountIds[index];
            if (update is null)
            {
                Fail(slot, _clock.Elapsed, "its account was not created");
                return;
            }
        }

        var account = new { legalName = name, countryCode = CountryFor(_hotAccounts == 0 ? slot.Sequence : index) };
        var body = JsonSerializer.SerializeToUtf8Bytes(account, TargetHttp.Json);

        var remaining = deadline - _clock.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            Fail(slot, _clock.Elapsed, $"waited {_admissionTimeout.TotalSeconds:0} s for the earlier requests of its account");
            return;
        }

        bool admitted;
        try
        {
            admitted = await _admission.WaitAsync(remaining, cancellationToken);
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
            using var response = update is { } id
                ? await _crm.PutAsync(new Uri($"api/accounts/{id}", UriKind.Relative), content, cancellationToken)
                : await _crm.PostAsync(AccountsPath, content, cancellationToken);
            var accepted = response.StatusCode == (update is null ? HttpStatusCode.Created : HttpStatusCode.OK);
            if (accepted && update is null) Interlocked.Increment(ref _createsAccepted);
            if (accepted && _hotAccounts > 0)
            {
                var created = update ?? (await response.Content.ReadFromJsonAsync<CreatedAccount>(TargetHttp.Json, cancellationToken))?.Id;
                lock (_accountIds)
                {
                    _accountIds[index] = created;
                    _lastNames[index] = name;
                }
            }

            _log.OnCompleted(new RequestRecord(
                slot.Sequence, slot.StepIndex, slot.Due, sent, _clock.Elapsed, accepted, (int)response.StatusCode,
                accepted ? null : $"HTTP {(int)response.StatusCode}"));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            Fail(slot, sent, exception is HttpRequestException or JsonException ? $"{exception.GetType().Name}: {exception.Message}" : "timeout or cancelled");
        }
        finally
        {
            _admission.Release();
        }
    }

    private sealed record CreatedAccount(Guid Id);

    private void Fail(SendSlot slot, TimeSpan sent, string reason) =>
        _log.OnCompleted(new RequestRecord(slot.Sequence, slot.StepIndex, slot.Due, sent, _clock.Elapsed, false, 0, reason));
}
