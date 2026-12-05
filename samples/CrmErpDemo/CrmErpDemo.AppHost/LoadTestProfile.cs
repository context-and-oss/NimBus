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
/// <para>An Azure deployment (<c>aspire deploy</c>) also reads <see cref="AzureSettings"/>: the
/// database tiers, each app's replicas and size, and the telemetry cap. A local run validates
/// them and applies none.</para>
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

    /// <summary>crm-api. Its size can change in Azure; its replica count cannot.</summary>
    public const string CrmApi = "CrmApi";

    /// <summary>erp-api. Its size can change in Azure; its replica count cannot.</summary>
    public const string ErpApi = "ErpApi";

    /// <summary>nimbus-ops. Its size can change in Azure; its replica count cannot.</summary>
    public const string NimbusOps = "NimbusOps";

    /// <summary>The apps that keep state in memory and therefore run exactly one replica.</summary>
    public static readonly IReadOnlyList<string> SingleReplicaApps = [CrmApi, ErpApi, NimbusOps];

    /// <summary>Every app whose shape an Azure deployment can change.</summary>
    public static readonly IReadOnlyList<string> Apps = [.. Hosts, .. SingleReplicaApps];

    private static readonly ReceiverSettings TunedReceiver = new(64, TimeSpan.FromSeconds(1), 0);

    private LoadTestProfile(
        string preset, IReadOnlyDictionary<string, ReceiverSettings> receivers, OutboxSettings outbox, int emulatorPort, AzureSettings azure)
    {
        Preset = preset;
        Receivers = receivers;
        Outbox = outbox;
        EmulatorPort = emulatorPort;
        Azure = azure;
    }

    /// <summary><see cref="Shipped"/> or <see cref="Tuned"/>.</summary>
    public string Preset { get; }

    /// <summary>The receiver settings per host; a host the preset and overrides leave alone is absent.</summary>
    public IReadOnlyDictionary<string, ReceiverSettings> Receivers { get; }

    /// <summary>The outbox settings for erp-api; null members are left as they are.</summary>
    public OutboxSettings Outbox { get; }

    /// <summary>The emulator's fixed host port (<c>LoadTest:EmulatorPort</c>, default <see cref="DefaultEmulatorPort"/>).</summary>
    public int EmulatorPort { get; }

    /// <summary>What an Azure deployment provisions differently under the switch.</summary>
    public AzureSettings Azure { get; }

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
        return new LoadTestProfile(preset, receivers, outbox, port, AzureSettings.Read(configuration));
    }

    /// <summary>The settings for one host, or <see cref="ReceiverSettings.None"/>.</summary>
    public ReceiverSettings ReceiverFor(string host) =>
        Receivers.TryGetValue(host, out var settings) ? settings : ReceiverSettings.None;

    /// <summary>
    /// The environment variables a Functions host gets (erp-adapter, dataplatform-adapter, Resolver).
    /// They override host.json, as the E2E profile already does.
    /// </summary>
    public IReadOnlyDictionary<string, string> FunctionsEnvironment(string host) =>
        ReceiverEnvironment(host, "AzureFunctionsJobHost__extensions__serviceBus__", camelCase: true);

    /// <summary>The environment variables a worker host gets (crm-adapter, the hubs): <c>Receiver__*</c>.</summary>
    public IReadOnlyDictionary<string, string> WorkerEnvironment(string host) =>
        ReceiverEnvironment(host, "Receiver__", camelCase: false);

    // One mapping for both kinds of host. Only the prefix and the case of the first letter differ:
    // host.json names are camelCase, the receiver options' are PascalCase.
    private Dictionary<string, string> ReceiverEnvironment(string host, string prefix, bool camelCase)
    {
        var settings = ReceiverFor(host);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings.MaxConcurrentSessions is { } sessions) environment[Key("MaxConcurrentSessions")] = Format(sessions);
        if (settings.SessionIdleTimeout is { } idle) environment[Key("SessionIdleTimeout")] = Format(idle);
        if (settings.PrefetchCount is { } prefetch) environment[Key("PrefetchCount")] = Format(prefetch);
        return environment;

        string Key(string name) => prefix + (camelCase ? char.ToLowerInvariant(name[0]) + name[1..] : name);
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

    /// <summary>
    /// What an Azure deployment provisions differently under the switch. Every default is what the
    /// demo deploys without it, so a load-test deployment with no parameters has the demo's shape.
    /// </summary>
    /// <param name="SqlSku"><c>LoadTest:Sql:Sku</c>: the service objective of the crm and erp databases, such as <c>S3</c>. Default <c>Basic</c>.</param>
    /// <param name="NimbusSqlSku"><c>LoadTest:Sql:NimbusSku</c>: the nimbus database's, where the Resolver writes. Default <paramref name="SqlSku"/>.</param>
    /// <param name="Shapes">Replicas and size per app; an app the configuration leaves alone is absent.</param>
    /// <param name="TelemetryDailyCapGb"><c>LoadTest:Telemetry:DailyCapGb</c>: the telemetry workspace's daily ingestion cap. Default 5.</param>
    /// <remarks>The Service Bus namespace stays on the demo's Standard tier; it has no parameter.</remarks>
    public sealed record AzureSettings(
        string SqlSku,
        string NimbusSqlSku,
        IReadOnlyDictionary<string, AppShape> Shapes,
        double TelemetryDailyCapGb)
    {
        /// <summary>The demo's database tier.</summary>
        public const string Basic = "Basic";

        // The DTU service objectives: Basic, Standard S0 to S12, Premium P1 to P15.
        private static readonly string[] SqlObjectives =
            ["Basic", "S0", "S1", "S2", "S3", "S4", "S6", "S7", "S9", "S12", "P1", "P2", "P4", "P6", "P11", "P15"];

        /// <summary>The shape of one app, or <see cref="AppShape.None"/>.</summary>
        public AppShape ShapeOf(string app) => Shapes.TryGetValue(app, out var shape) ? shape : AppShape.None;

        /// <summary>The database edition a service objective belongs to: Basic, Standard or Premium.</summary>
        public static string SqlTier(string objective)
        {
            ArgumentException.ThrowIfNullOrEmpty(objective);
            return objective[0] switch { 'S' => "Standard", 'P' => "Premium", _ => Basic };
        }

        /// <summary>Reads the <c>LoadTest:*</c> deploy parameters, and throws on a value that is not usable, naming the parameter.</summary>
        public static AzureSettings Read(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var sqlSku = OneOf("LoadTest:Sql:Sku", configuration["LoadTest:Sql:Sku"], SqlObjectives) ?? Basic;
            var nimbusSku = OneOf("LoadTest:Sql:NimbusSku", configuration["LoadTest:Sql:NimbusSku"], SqlObjectives) ?? sqlSku;

            var everyCpu = Cpu("LoadTest:Apps:Cpu", configuration["LoadTest:Apps:Cpu"]);
            var shapes = new Dictionary<string, AppShape>(StringComparer.Ordinal);
            foreach (var app in Apps)
            {
                var cpu = Cpu($"LoadTest:{app}:Cpu", configuration[$"LoadTest:{app}:Cpu"]) ?? everyCpu;
                var (min, max) = Replicas(app, configuration[$"LoadTest:{app}:Replicas"]);
                var shape = new AppShape(cpu, min, max);
                if (!shape.IsEmpty) shapes[app] = shape;
            }

            var cap = 5d;
            if (configuration["LoadTest:Telemetry:DailyCapGb"] is { Length: > 0 } capText
                && (!double.TryParse(capText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out cap) || cap <= 0))
            {
                throw new InvalidOperationException($"LoadTest:Telemetry:DailyCapGb '{capText}' is not a positive number of gigabytes.");
            }

            return new AzureSettings(sqlSku, nimbusSku, shapes, cap);
        }

        /// <summary>The Azure settings, one line each, appended to the report's settings in an Azure deployment.</summary>
        public string Describe()
        {
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"Databases: crm and erp {SqlSku}, nimbus {NimbusSqlSku}\n");
            foreach (var app in Apps)
            {
                text.Append(CultureInfo.InvariantCulture, $"{app} in Azure: {ShapeOf(app).Describe(pinned: !FunctionsHosts.Contains(app))}\n");
            }

            text.Append(CultureInfo.InvariantCulture, $"Telemetry cap: {TelemetryDailyCapGb} GB a day");
            return text.ToString();
        }

        // The Functions hosts are the only apps the demo does not pin to one replica.
        private static readonly string[] FunctionsHosts = [ErpAdapter, DataPlatformAdapter, Resolver];

        private static string? OneOf(string parameter, string? value, IReadOnlyList<string> allowed)
        {
            if (string.IsNullOrEmpty(value)) return null;
            return allowed.FirstOrDefault(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"{parameter} '{value}' is not known. Use one of: {string.Join(", ", allowed)}.");
        }

        // Container Apps sizes a container in quarter cores, up to 4 on the consumption profile.
        private static double? Cpu(string parameter, string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cpu)
                || cpu < 0.25 || cpu > 4 || cpu * 4 != Math.Floor(cpu * 4))
            {
                throw new InvalidOperationException($"{parameter} '{value}' is not a container size. Use vCPUs in steps of 0.25, from 0.25 to 4; memory follows at 2 GiB per vCPU.");
            }

            return cpu;
        }

        private static (int? Min, int? Max) Replicas(string app, string? value)
        {
            var parameter = $"LoadTest:{app}:Replicas";
            if (string.IsNullOrEmpty(value)) return (null, null);
            if (SingleReplicaApps.Contains(app))
                throw new InvalidOperationException($"{parameter} cannot be set: {app} keeps state in memory and runs exactly one replica. Change its size with LoadTest:{app}:Cpu instead.");

            var parts = value.Split('-');
            if (parts.Length is 1 or 2
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var min)
                && int.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var max)
                && min >= 1 && max >= min && max <= 30)
            {
                return (min, max);
            }

            throw new InvalidOperationException($"{parameter} '{value}' is not a replica count. Use a number such as 2, or a range such as 1-4, from 1 to 30.");
        }
    }

    /// <summary>An app's replicas and size in Azure; a null member is left as the demo deploys it.</summary>
    /// <param name="Cpu">vCPUs per replica. Memory follows at 2 GiB per vCPU.</param>
    /// <param name="MinReplicas">The fewest replicas.</param>
    /// <param name="MaxReplicas">The most replicas.</param>
    public sealed record AppShape(double? Cpu, int? MinReplicas, int? MaxReplicas)
    {
        /// <summary>Changes nothing.</summary>
        public static readonly AppShape None = new(null, null, null);

        /// <summary>True when no member is set.</summary>
        public bool IsEmpty => Cpu is null && MinReplicas is null;

        /// <summary>The memory that goes with <see cref="Cpu"/>, as Container Apps writes it.</summary>
        public string? Memory => Cpu is { } cpu ? string.Create(CultureInfo.InvariantCulture, $"{cpu * 2}Gi") : null;

        /// <summary>One line for the report. <paramref name="pinned"/>: the demo runs this app on one replica.</summary>
        public string Describe(bool pinned)
        {
            var replicas = MinReplicas is { } min
                ? (min == MaxReplicas ? string.Create(CultureInfo.InvariantCulture, $"{min}") : string.Create(CultureInfo.InvariantCulture, $"{min} to {MaxReplicas}"))
                : pinned ? "1" : "as shipped (scales by itself)";
            var size = Cpu is { } cpu ? string.Create(CultureInfo.InvariantCulture, $"{cpu} vCPU, {Memory}") : "as shipped";
            return $"replicas {replicas}, size {size}";
        }
    }
}
