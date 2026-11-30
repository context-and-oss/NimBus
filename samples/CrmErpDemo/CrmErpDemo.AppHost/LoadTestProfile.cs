using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace CrmErpDemo.AppHost;

/// <summary>
/// The load-test switch (<c>NIMBUS_LOADTEST=true</c>, plan Decision 6): a preset of receiver and
/// outbox settings, with individual <c>LoadTest:*</c> overrides on top. Off, it changes nothing.
/// </summary>
/// <remarks>
/// <para>Presets (<c>NIMBUS_LOADTEST_PRESET</c>):</para>
/// <list type="bullet">
/// <item><c>shipped</c> applies nothing, so a baseline measures the demo as it is.</item>
/// <item><c>tuned</c> (the default) starts from profile B of docs/throughput-tuning.md: 64 sessions,
/// a 1 second idle timeout and prefetch 0 on every receiver, and an outbox batch of 250.</item>
/// </list>
/// <para>Overrides, in increasing precedence: <c>LoadTest:Receivers:{setting}</c> for every receiver,
/// then <c>LoadTest:{host}:{setting}</c> for one host, where host is one of <see cref="Hosts"/> and
/// setting is <c>MaxConcurrentSessions</c>, <c>SessionIdleTimeout</c> or <c>PrefetchCount</c>; and
/// <c>LoadTest:Outbox:BatchSize</c> and <c>LoadTest:Outbox:PollingInterval</c> for erp-api.</para>
/// </remarks>
public sealed class LoadTestProfile
{
    /// <summary>The host port the emulator is pinned to, so the tool's <c>local</c> profile finds it.</summary>
    public const int DefaultEmulatorPort = 17672;

    /// <summary>The emulator's in-memory budget under the switch: 2 GiB instead of 512 MiB.</summary>
    public const long EmulatorMaxStoredBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>The preset that applies nothing.</summary>
    public const string Shipped = "shipped";

    /// <summary>The preset based on profile B of the tuning guide.</summary>
    public const string Tuned = "tuned";

    /// <summary>crm-adapter (worker receiver, <c>Receiver__*</c>).</summary>
    public const string CrmAdapter = "CrmAdapter";

    /// <summary>The regional hubs (worker receivers, <c>Receiver__*</c>).</summary>
    public const string Hubs = "Hubs";

    /// <summary>erp-adapter (Functions host, <c>AzureFunctionsJobHost__extensions__serviceBus__*</c>).</summary>
    public const string ErpAdapter = "ErpAdapter";

    /// <summary>dataplatform-adapter (Functions host).</summary>
    public const string DataPlatformAdapter = "DataPlatformAdapter";

    /// <summary>The Resolver (Functions host).</summary>
    public const string Resolver = "Resolver";

    /// <summary>Every host whose receiver the switch can tune.</summary>
    public static readonly IReadOnlyList<string> Hosts = [CrmAdapter, Hubs, ErpAdapter, DataPlatformAdapter, Resolver];

    private static readonly ReceiverSettings TunedReceiver = new(64, TimeSpan.FromSeconds(1), 0);

    private LoadTestProfile(string preset, IReadOnlyDictionary<string, ReceiverSettings> receivers, OutboxSettings outbox, int emulatorPort)
    {
        Preset = preset;
        Receivers = receivers;
        Outbox = outbox;
        EmulatorPort = emulatorPort;
    }

    /// <summary><see cref="Shipped"/> or <see cref="Tuned"/>.</summary>
    public string Preset { get; }

    /// <summary>The receiver settings per host; a host the preset and overrides leave alone is absent.</summary>
    public IReadOnlyDictionary<string, ReceiverSettings> Receivers { get; }

    /// <summary>The outbox settings for erp-api; null members are left as they are.</summary>
    public OutboxSettings Outbox { get; }

    /// <summary>The emulator's fixed host port (<c>LoadTest:EmulatorPort</c>, default <see cref="DefaultEmulatorPort"/>).</summary>
    public int EmulatorPort { get; }

    /// <summary>
    /// Reads the switch. Returns null when <c>NIMBUS_LOADTEST</c> is not <c>true</c>, and throws on
    /// an unknown preset or a value that does not parse.
    /// </summary>
    public static LoadTestProfile? Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!string.Equals(configuration["NIMBUS_LOADTEST"], "true", StringComparison.OrdinalIgnoreCase))
            return null;

        var preset = (configuration["NIMBUS_LOADTEST_PRESET"] is { Length: > 0 } p ? p : Tuned).ToLowerInvariant();
        if (preset is not (Shipped or Tuned))
            throw new InvalidOperationException($"Unknown NIMBUS_LOADTEST_PRESET '{preset}'. Use '{Shipped}' or '{Tuned}' (default).");

        var all = ReceiverSettings.FromSection(configuration.GetSection("LoadTest:Receivers"));
        var receivers = new Dictionary<string, ReceiverSettings>(StringComparer.Ordinal);
        foreach (var host in Hosts)
        {
            var start = preset == Tuned ? TunedReceiver : ReceiverSettings.None;
            var merged = start.With(all).With(ReceiverSettings.FromSection(configuration.GetSection($"LoadTest:{host}")));
            if (!merged.IsEmpty) receivers[host] = merged;
        }

        var outboxSection = configuration.GetSection("LoadTest:Outbox");
        var outbox = new OutboxSettings(
            outboxSection.GetValue<int?>("BatchSize") ?? (preset == Tuned ? 250 : null),
            outboxSection.GetValue<TimeSpan?>("PollingInterval"));

        var port = configuration.GetValue<int?>("LoadTest:EmulatorPort") ?? DefaultEmulatorPort;
        return new LoadTestProfile(preset, receivers, outbox, port);
    }

    /// <summary>The settings for one host, or <see cref="ReceiverSettings.None"/>.</summary>
    public ReceiverSettings ReceiverFor(string host) =>
        Receivers.TryGetValue(host, out var settings) ? settings : ReceiverSettings.None;

    /// <summary>
    /// The environment variables a Functions host gets (erp-adapter, dataplatform-adapter, Resolver).
    /// They override host.json, as the E2E profile already does.
    /// </summary>
    public IReadOnlyDictionary<string, string> FunctionsEnvironment(string host)
    {
        var settings = ReceiverFor(host);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        const string prefix = "AzureFunctionsJobHost__extensions__serviceBus__";
        if (settings.MaxConcurrentSessions is { } sessions) environment[prefix + "maxConcurrentSessions"] = Format(sessions);
        if (settings.SessionIdleTimeout is { } idle) environment[prefix + "sessionIdleTimeout"] = Format(idle);
        if (settings.PrefetchCount is { } prefetch) environment[prefix + "prefetchCount"] = Format(prefetch);
        return environment;
    }

    /// <summary>The environment variables a worker host gets (crm-adapter, the hubs): <c>Receiver__*</c>.</summary>
    public IReadOnlyDictionary<string, string> WorkerEnvironment(string host)
    {
        var settings = ReceiverFor(host);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings.MaxConcurrentSessions is { } sessions) environment["Receiver__MaxConcurrentSessions"] = Format(sessions);
        if (settings.SessionIdleTimeout is { } idle) environment["Receiver__SessionIdleTimeout"] = Format(idle);
        if (settings.PrefetchCount is { } prefetch) environment["Receiver__PrefetchCount"] = Format(prefetch);
        return environment;
    }

    /// <summary>The environment variables erp-api gets for its outbox dispatcher: <c>Outbox__*</c>.</summary>
    public IReadOnlyDictionary<string, string> OutboxEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Outbox.BatchSize is { } batch) environment["Outbox__BatchSize"] = Format(batch);
        if (Outbox.PollingInterval is { } interval) environment["Outbox__PollingInterval"] = Format(interval);
        return environment;
    }

    /// <summary>The applied settings, one line per host, for the report (passed to the APIs as <c>LoadTest__Settings</c>).</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var host in Hosts)
        {
            var settings = ReceiverFor(host);
            text.Append(host).Append(": ").Append(settings.IsEmpty ? "as shipped" : settings.ToString()).Append('\n');
        }

        text.Append("Outbox: ").Append(
            Outbox.BatchSize is null && Outbox.PollingInterval is null
                ? "as shipped"
                : $"batch {(Outbox.BatchSize?.ToString(CultureInfo.InvariantCulture) ?? "as shipped")}, poll {(Outbox.PollingInterval is { } poll ? Format(poll) : "as shipped")}");
        return text.ToString();
    }

    private static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    /// <summary>Receiver settings; a null member is left as the host has it.</summary>
    public sealed record ReceiverSettings(int? MaxConcurrentSessions, TimeSpan? SessionIdleTimeout, int? PrefetchCount)
    {
        /// <summary>Changes nothing.</summary>
        public static readonly ReceiverSettings None = new(null, null, null);

        /// <summary>True when no member is set.</summary>
        public bool IsEmpty => MaxConcurrentSessions is null && SessionIdleTimeout is null && PrefetchCount is null;

        /// <summary>Reads one configuration section.</summary>
        public static ReceiverSettings FromSection(IConfigurationSection section) => new(
            section.GetValue<int?>("MaxConcurrentSessions"),
            section.GetValue<TimeSpan?>("SessionIdleTimeout"),
            section.GetValue<int?>("PrefetchCount"));

        /// <summary>These settings with every member <paramref name="overrides"/> sets replaced.</summary>
        public ReceiverSettings With(ReceiverSettings overrides) => new(
            overrides.MaxConcurrentSessions ?? MaxConcurrentSessions,
            overrides.SessionIdleTimeout ?? SessionIdleTimeout,
            overrides.PrefetchCount ?? PrefetchCount);

        /// <inheritdoc />
        public override string ToString() =>
            $"sessions {MaxConcurrentSessions?.ToString(CultureInfo.InvariantCulture) ?? "as shipped"}, " +
            $"idle {(SessionIdleTimeout is { } idle ? Format(idle) : "as shipped")}, " +
            $"prefetch {PrefetchCount?.ToString(CultureInfo.InvariantCulture) ?? "as shipped"}";
    }

    /// <summary>erp-api's outbox dispatcher settings; a null member is left as erp-api has it.</summary>
    public sealed record OutboxSettings(int? BatchSize, TimeSpan? PollingInterval);
}
