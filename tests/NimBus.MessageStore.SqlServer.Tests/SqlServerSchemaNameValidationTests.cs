#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Extensions;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.SqlServer;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// Schema-name validation for the SQL Server message store (review follow-up S6). None of these
/// tests needs a database: every check runs before a SQL connection is opened.
/// </summary>
[TestClass]
public sealed class SqlServerSchemaNameValidationTests
{
    // Unreachable on purpose: a test that opened a connection would hang on the timeout.
    private const string UnreachableConnectionString =
        "Server=tcp:192.0.2.1,1433;Database=NimBus;User Id=sa;Password=not-a-real-password;Connect Timeout=30;TrustServerCertificate=True";

    private const string RequiredMessage = "SqlServerMessageStoreOptions.Schema is required.";

    private static readonly string Name128 = new('a', 128);
    private static readonly string Name129 = new('a', 129);

    [TestMethod]
    [DataRow("bad]")]
    [DataRow("bad;DROP TABLE x")]
    [DataRow("--comment")]
    [DataRow("bad-name")]
    [DataRow("1abc")]
    [DataRow("a.b")]
    [DataRow("a b")]
    [DataRow(" nimbus")]
    [DataRow("nimbus\n")]
    [DataRow("schéma")]
    [DataRow("[nimbus]")]
    [DataRow("nim'bus")]
    public void Registration_rejects_invalid_schema_names(string schema)
    {
        var services = NewServices();
        var before = services.Count;

        var ex = Assert.ThrowsExactly<ArgumentException>(() => Register(services, schema));

        Assert.AreEqual("configure", ex.ParamName);
        AssertInvalidMessage(ex.Message);
        AssertNothingRegistered(services, before);
    }

    [TestMethod]
    public void Registration_rejects_a_name_longer_than_128_characters()
    {
        var services = NewServices();
        var before = services.Count;

        var ex = Assert.ThrowsExactly<ArgumentException>(() => Register(services, Name129));

        Assert.AreEqual("configure", ex.ParamName);
        AssertInvalidMessage(ex.Message);
        AssertNothingRegistered(services, before);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public void Registration_rejects_a_blank_schema(string schema)
    {
        var services = NewServices();
        var before = services.Count;

        var ex = Assert.ThrowsExactly<ArgumentException>(() => Register(services, schema));

        Assert.AreEqual("configure", ex.ParamName);
        StringAssert.Contains(ex.Message, RequiredMessage, StringComparison.Ordinal);
        AssertNothingRegistered(services, before);
    }

    [TestMethod]
    [DataRow("dbo")]
    [DataRow("_x")]
    [DataRow("Nimbus_2")]
    [DataRow("nimbus")]
    public void Registration_accepts_valid_schema_names(string schema)
    {
        var services = NewServices();
        Register(services, schema);

        using var provider = services.BuildServiceProvider();
        Assert.AreEqual(schema, provider.GetRequiredService<IOptions<SqlServerMessageStoreOptions>>().Value.Schema);
    }

    [TestMethod]
    public void Registration_accepts_a_128_character_name()
    {
        var services = NewServices();
        Register(services, Name128);

        using var provider = services.BuildServiceProvider();
        Assert.AreEqual(Name128, provider.GetRequiredService<IOptions<SqlServerMessageStoreOptions>>().Value.Schema);
    }

    [TestMethod]
    public void Parameterless_registration_keeps_the_default_schema()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SqlConnection"] = UnreachableConnectionString })
            .Build());

        new NimBusBuilder(services).AddSqlServerMessageStore();

        using var provider = services.BuildServiceProvider();
        Assert.AreEqual("nimbus", provider.GetRequiredService<IOptions<SqlServerMessageStoreOptions>>().Value.Schema);
    }

    [TestMethod]
    public void Startup_validator_rejects_a_schema_set_after_registration()
    {
        var services = NewServices();
        Register(services, "nimbus");
        services.Configure<SqlServerMessageStoreOptions>(o => o.Schema = "bad]");

        using var provider = services.BuildServiceProvider();
        var validator = provider.GetService<IStartupValidator>();

        Assert.IsNotNull(validator);
        var ex = Assert.ThrowsExactly<OptionsValidationException>(() => validator.Validate());
        AssertInvalidMessage(ex.Message);
    }

    [TestMethod]
    public void Startup_validator_accepts_a_valid_schema_set_after_registration()
    {
        var services = NewServices();
        Register(services, "nimbus");
        services.Configure<SqlServerMessageStoreOptions>(o => o.Schema = "dbo");

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [TestMethod]
    public void Options_resolution_rejects_a_schema_set_after_registration()
    {
        var services = NewServices();
        Register(services, "nimbus");
        services.Configure<SqlServerMessageStoreOptions>(o => o.Schema = "bad]");

        using var provider = services.BuildServiceProvider();

        var ex = Assert.ThrowsExactly<OptionsValidationException>(
            () => _ = provider.GetRequiredService<IOptions<SqlServerMessageStoreOptions>>().Value);
        AssertInvalidMessage(ex.Message);
    }

    [TestMethod]
    public void Options_resolution_rejects_a_blank_schema_set_after_registration()
    {
        var services = NewServices();
        Register(services, "nimbus");
        services.Configure<SqlServerMessageStoreOptions>(o => o.Schema = "  ");

        using var provider = services.BuildServiceProvider();

        var ex = Assert.ThrowsExactly<OptionsValidationException>(
            () => _ = provider.GetRequiredService<IOptions<SqlServerMessageStoreOptions>>().Value);
        StringAssert.Contains(ex.Message, RequiredMessage, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Resolving_the_store_rejects_a_schema_set_after_registration()
    {
        var services = NewServices();
        Register(services, "nimbus");
        services.Configure<SqlServerMessageStoreOptions>(o => o.Schema = "bad]");

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<Exception>(() => provider.GetRequiredService<INimBusMessageStore>());
        Assert.IsTrue(
            FindInner<OptionsValidationException>(ex) is not null,
            $"Expected an OptionsValidationException, got: {ex}");
    }

    [TestMethod]
    public async Task Host_start_rejects_a_configuration_bound_schema_before_any_hosted_service_starts()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Schema"] = "bad]",
        });
        var recorder = new RecordingHostedService();
        builder.Services.AddSingleton<IHostedService>(recorder);
        new NimBusBuilder(builder.Services).AddSqlServerMessageStore(o => o.ConnectionString = UnreachableConnectionString);
        builder.Services.Configure<SqlServerMessageStoreOptions>(builder.Configuration.GetSection("Store"));

        using var host = builder.Build();
        var stopwatch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<Exception>(() => host.StartAsync(CancellationToken.None));

        stopwatch.Stop();
        Assert.IsTrue(
            FindInner<OptionsValidationException>(ex) is not null,
            $"Expected an OptionsValidationException, got: {ex}");
        Assert.AreEqual(0, recorder.StartCount, "No hosted service may start.");
        Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Start took {stopwatch.Elapsed}; a SQL connection was attempted.");
    }

    [TestMethod]
    public void Configure_delegate_invocation_count()
    {
        var services = NewServices();
        var count = 0;

        new NimBusBuilder(services).AddSqlServerMessageStore(o =>
        {
            count++;
            o.ConnectionString = UnreachableConnectionString;
            o.Schema = "dbo";
        });
        Assert.AreEqual(1, count, "after registration");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SqlServerMessageStoreOptions>>();
        _ = options.Value;
        Assert.AreEqual(2, count, "after IOptions.Value");
        _ = options.Value;
        Assert.AreEqual(2, count, "after a second IOptions.Value");

        var validator = provider.GetRequiredService<IStartupValidator>();
        validator.Validate();
        Assert.AreEqual(3, count, "after IStartupValidator.Validate()");
        validator.Validate();
        Assert.AreEqual(3, count, "after a second IStartupValidator.Validate()");
    }

    [TestMethod]
    [DataRow("nimbus\n")]
    [DataRow("bad]")]
    [DataRow("bad-name")]
    public async Task Initializer_rejects_an_invalid_schema_without_connecting(string schema)
    {
        var initializer = new SqlServerSchemaInitializer(
            Options.Create(new SqlServerMessageStoreOptions
            {
                ConnectionString = UnreachableConnectionString,
                Schema = schema,
            }),
            NullLogger<SqlServerSchemaInitializer>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => initializer.StartAsync(CancellationToken.None));
        AssertInvalidMessage(ex.Message);
    }

    [TestMethod]
    [DataRow("dbo", true)]
    [DataRow("_x", true)]
    [DataRow("Nimbus_2", true)]
    [DataRow("nimbus", true)]
    [DataRow("nimbus\n", false)]
    [DataRow("nimbus\r\n", false)]
    [DataRow("", false)]
    [DataRow(" ", false)]
    [DataRow(null, false)]
    [DataRow("schéma", false)]
    [DataRow("İ", false)]
    [DataRow("a١", false)]
    public void Identifier_rule(string? value, bool expected)
        => Assert.AreEqual(expected, SqlIdentifier.IsValid(value));

    [TestMethod]
    public void Identifier_rule_length_limit()
    {
        Assert.IsTrue(SqlIdentifier.IsValid(Name128));
        Assert.IsFalse(SqlIdentifier.IsValid(Name129));
    }

    /// <summary>
    /// AC12: apart from the options-infrastructure descriptors that validation adds, a valid
    /// registration adds exactly the message-store registrations it added before S6.
    /// The expected list was captured from master at c6f50765.
    /// </summary>
    [TestMethod]
    public void Valid_registration_keeps_the_message_store_service_registrations()
    {
        var services = new ServiceCollection();
        new NimBusBuilder(services).AddSqlServerMessageStore(o =>
        {
            o.ConnectionString = UnreachableConnectionString;
            o.Schema = "dbo";
        });

        var infrastructure = services.Where(IsOptionsInfrastructure).ToList();
        var actual = services.Where(d => !IsOptionsInfrastructure(d)).Select(Describe).ToList();

        CollectionAssert.AreEqual(ExpectedRegistrations, actual, "Actual:\n" + string.Join("\n", actual));
        Assert.IsLessThanOrEqualTo(1, infrastructure.Count(d => d.ServiceType == typeof(IStartupValidator)));
        Assert.IsLessThanOrEqualTo(1, infrastructure.Count(IsStartupValidatorOptionsConfigure));
    }

    private static readonly string[] ExpectedRegistrations =
    [
        "IOptions`1|UnnamedOptionsManager`1|Singleton",
        "IOptionsSnapshot`1|OptionsManager`1|Scoped",
        "IOptionsMonitor`1|OptionsMonitor`1|Singleton",
        "IOptionsFactory`1|OptionsFactory`1|Transient",
        "IOptionsMonitorCache`1|OptionsCache`1|Singleton",
        "IConfigureOptions`1|factory|Transient",
        "IConfigureOptions`1|instance|Singleton",
        "SqlServerSchemaReadiness|SqlServerSchemaReadiness|Singleton",
        "RetentionPolicy|factory|Singleton",
        "INimBusMessageStore|SqlServerMessageStore|Singleton",
        "IMessageTrackingStore|factory|Singleton",
        "ISubscriptionStore|factory|Singleton",
        "IEndpointMetadataStore|factory|Singleton",
        "IMetricsStore|factory|Singleton",
        "IEventSchemaStore|factory|Singleton",
        "IAccessControlStore|factory|Singleton",
        "IServiceHealthStore|factory|Singleton",
        "IEndpointAcknowledgementStore|factory|Singleton",
        "IHeartbeatHistoryStore|factory|Singleton",
        "ISubscriptionNotificationStore|factory|Singleton",
        "IMonitorMetricsStore|factory|Singleton",
        "IDashboardTokenStore|factory|Singleton",
        "IOperatorOperationStore|factory|Singleton",
        "IAlertRuleStore|factory|Singleton",
        "IAlertSignalStore|factory|Singleton",
        "IApprovalRequestStore|factory|Singleton",
        "IStorageProviderRegistration|factory|Singleton",
        "IStorageProviderCapabilities|factory|Singleton",
        "SqlServerMessageStoreHealthCheck|SqlServerMessageStoreHealthCheck|Singleton",
        "IHostedService|SqlServerSchemaInitializer|Singleton",
    ];

    private static bool IsOptionsInfrastructure(ServiceDescriptor d)
        => d.ServiceType == typeof(IStartupValidator)
           || d.ServiceType == typeof(IValidateOptions<SqlServerMessageStoreOptions>)
           || IsStartupValidatorOptionsConfigure(d);

    private static bool IsStartupValidatorOptionsConfigure(ServiceDescriptor d)
        => d.ServiceType.IsGenericType
           && d.ServiceType.GetGenericTypeDefinition() == typeof(IConfigureOptions<>)
           && d.ServiceType.GetGenericArguments()[0].Name == "StartupValidatorOptions";

    private static string Describe(ServiceDescriptor d)
    {
        var kind = d.ImplementationType is not null ? d.ImplementationType.Name
            : d.ImplementationFactory is not null ? "factory"
            : d.ImplementationInstance is not null ? "instance"
            : "keyed";
        return $"{d.ServiceType.Name}|{kind}|{d.Lifetime}";
    }

    private static ServiceCollection NewServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        return services;
    }

    private static void Register(IServiceCollection services, string schema)
        => new NimBusBuilder(services).AddSqlServerMessageStore(o =>
        {
            o.ConnectionString = UnreachableConnectionString;
            o.Schema = schema;
        });

    private static void AssertInvalidMessage(string message)
    {
        StringAssert.Contains(message, "SqlServerMessageStoreOptions.Schema", StringComparison.Ordinal);
        StringAssert.Contains(message, "start with a letter or underscore", StringComparison.Ordinal);
        StringAssert.Contains(message, "letters, digits or underscores", StringComparison.Ordinal);
        StringAssert.Contains(message, "at most 128 characters", StringComparison.Ordinal);
    }

    private static void AssertNothingRegistered(IServiceCollection services, int before)
    {
        Assert.HasCount(before, services);
        Assert.IsFalse(services.Any(d =>
            d.ServiceType == typeof(INimBusMessageStore)
            || d.ServiceType == typeof(SqlServerMessageStoreHealthCheck)
            || d.ImplementationType == typeof(SqlServerSchemaInitializer)));
    }

    private static T? FindInner<T>(Exception? ex)
        where T : Exception
    {
        while (ex is not null)
        {
            if (ex is T match)
                return match;
            if (ex is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    var found = FindInner<T>(inner);
                    if (found is not null)
                        return found;
                }
                return null;
            }
            ex = ex.InnerException;
        }
        return null;
    }

    private sealed class RecordingHostedService : IHostedService
    {
        private int _startCount;

        public int StartCount => _startCount;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _startCount);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
