using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services.AgentApiKeys;

/// <summary>The issued agent API keys, read from the shared record through a short cache.</summary>
public interface IAgentApiKeyProvider
{
    /// <summary>
    /// The keys, re-read at most every 30 seconds after a success and every 5 seconds after a
    /// failure. A failed read keeps the last list. Null until the first successful read, so
    /// every key is refused rather than trusted blindly while the store is unreachable.
    /// </summary>
    Task<AgentApiKeySettings?> GetAsync();

    /// <summary>Replaces this instance's list at once, after a save through the Admin API.</summary>
    void Accept(AgentApiKeySettings settings);

    /// <summary>
    /// When the list was last read from the store or accepted from a save; null before the first.
    /// A failed read does not move it, so MCP keys can refuse a list that is too old.
    /// </summary>
    DateTimeOffset? LastReadAtUtc { get; }
}

/// <summary>Singleton cache over <see cref="IEndpointMetadataStore.GetAgentApiKeySettings"/>.</summary>
public sealed partial class AgentApiKeyProvider : IAgentApiKeyProvider, IDisposable
{
    /// <summary>How long a successful read is reused; also how long a revoked key may keep
    /// working on another instance.</summary>
    public static readonly TimeSpan SuccessTtl = TimeSpan.FromSeconds(30);

    /// <summary>How long to wait before retrying a failed read.</summary>
    public static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(5);

    private readonly IEndpointMetadataStore _store;
    private readonly ILogger<AgentApiKeyProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly Lock _stateLock = new();
    private Entry? _entry;
    private long _acceptGeneration;

    /// <summary>Creates the provider.</summary>
    public AgentApiKeyProvider(IEndpointMetadataStore store, ILogger<AgentApiKeyProvider> logger, TimeProvider time)
    {
        _store = store;
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc/>
    public async Task<AgentApiKeySettings?> GetAsync()
        => (await GetSnapshotAsync().ConfigureAwait(false)).Settings;

    internal static async Task<(AgentApiKeySettings? Settings, DateTimeOffset? ReadAt)> ReadSnapshotAsync(IAgentApiKeyProvider keys)
        => keys is AgentApiKeyProvider provider
            ? await provider.GetSnapshotAsync().ConfigureAwait(false)
            : (await keys.GetAsync().ConfigureAwait(false), keys.LastReadAtUtc);

    internal async Task<(AgentApiKeySettings? Settings, DateTimeOffset? ReadAt)> GetSnapshotAsync()
    {
        lock (_stateLock)
        {
            if (_entry is { } cached && _time.GetUtcNow() < cached.ExpiresAt)
                return (cached.Settings, cached.ReadAt);
        }

        // Single-flight: every agent request passes here, so one read refreshes for all.
        await _refresh.WaitAsync().ConfigureAwait(false);
        try
        {
            Entry? entry;
            long gen;
            lock (_stateLock)
            {
                if (_entry is { } cached && _time.GetUtcNow() < cached.ExpiresAt)
                    return (cached.Settings, cached.ReadAt);
                entry = _entry;
                gen = _acceptGeneration;
            }

            Entry next;
            try
            {
                var readAt = _time.GetUtcNow();
                var settings = await _store.GetAgentApiKeySettings().ConfigureAwait(false);
                next = new Entry(settings, readAt, readAt + SuccessTtl);
            }
            catch (Exception ex)
            {
                // Fail closed: keep the last list and its original read timestamp.
                LogAgentApiKeyReadFailed(_logger, ex);
                next = new Entry(entry?.Settings, entry?.ReadAt, _time.GetUtcNow() + FailureTtl);
            }

            lock (_stateLock)
            {
                if (_acceptGeneration == gen)
                {
                    _entry = next;
                    return (next.Settings, next.ReadAt);
                }

                return (_entry?.Settings, _entry?.ReadAt);
            }
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <inheritdoc/>
    public void Accept(AgentApiKeySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var acceptedAt = _time.GetUtcNow();
        var next = new Entry(settings.Clone(), acceptedAt, acceptedAt + SuccessTtl);
        lock (_stateLock)
        {
            _acceptGeneration++;
            _entry = next;
        }
    }

    /// <inheritdoc/>
    public DateTimeOffset? LastReadAtUtc
    {
        get
        {
            lock (_stateLock)
                return _entry?.ReadAt;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _refresh.Dispose();

    private sealed record Entry(AgentApiKeySettings? Settings, DateTimeOffset? ReadAt, DateTimeOffset ExpiresAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent API key read failed; keeping the last loaded keys")]
    private static partial void LogAgentApiKeyReadFailed(ILogger logger, Exception exception);
}
