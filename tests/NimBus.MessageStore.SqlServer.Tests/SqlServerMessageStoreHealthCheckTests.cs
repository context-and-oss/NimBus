#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Extensions;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// The SQL Server health check opened a connection and ran a query on every <c>/health</c> and
/// <c>/ready</c> hit. It now caches the result, healthy or not, like the Cosmos DB check, and a
/// check that runs past the timeout reports Unhealthy.
/// </summary>
[TestClass]
public sealed class SqlServerMessageStoreHealthCheckTests
{
    [TestMethod]
    public async Task Result_is_cached_within_the_cache_duration_and_refreshed_after_it()
    {
        var time = new FakeTimeProvider();
        var probe = new CountingProbe();
        var check = CreateCheck(time, probe, cacheSeconds: 30);

        var first = await check.CheckHealthAsync(new HealthCheckContext());
        time.Advance(TimeSpan.FromSeconds(29));
        await check.CheckHealthAsync(new HealthCheckContext());
        Assert.AreEqual(1, probe.Calls, "A check inside the cache duration reuses the result.");

        time.Advance(TimeSpan.FromSeconds(1));
        await check.CheckHealthAsync(new HealthCheckContext());
        Assert.AreEqual(2, probe.Calls, "A check after the cache duration connects again.");
        Assert.AreEqual(HealthStatus.Healthy, first.Status);
    }

    [TestMethod]
    public async Task Unhealthy_result_is_cached_too()
    {
        var time = new FakeTimeProvider();
        var probe = new CountingProbe { Failure = new InvalidOperationException("login failed") };
        var check = CreateCheck(time, probe, cacheSeconds: 30);

        var first = await check.CheckHealthAsync(new HealthCheckContext());
        var second = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Unhealthy, first.Status);
        Assert.AreEqual("SQL Server message store unreachable.", first.Description);
        Assert.AreSame(probe.Failure, first.Exception);
        Assert.AreEqual(HealthStatus.Unhealthy, second.Status);
        Assert.AreEqual(1, probe.Calls);
    }

    [TestMethod]
    public async Task Check_that_does_not_respond_within_the_timeout_is_unhealthy()
    {
        var time = new FakeTimeProvider();
        var probe = new CountingProbe { Hang = true };
        var check = CreateCheck(time, probe, cacheSeconds: 30, timeoutSeconds: 5);

        var pending = check.CheckHealthAsync(new HealthCheckContext());
        Assert.IsFalse(pending.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(5));
        var result = await pending;

        Assert.AreEqual(HealthStatus.Unhealthy, result.Status);
        StringAssert.Contains(result.Description, "did not respond within 5 s", StringComparison.Ordinal);
        Assert.IsTrue(probe.LastToken.IsCancellationRequested, "The connection attempt is cancelled at the timeout.");
    }

    [TestMethod]
    public async Task Zero_cache_duration_checks_every_time()
    {
        var time = new FakeTimeProvider();
        var probe = new CountingProbe();
        var check = CreateCheck(time, probe, cacheSeconds: 0);

        await check.CheckHealthAsync(new HealthCheckContext());
        await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(2, probe.Calls);
    }

    [TestMethod]
    public void Defaults_are_a_30_second_cache_and_a_5_second_timeout()
    {
        var options = new SqlServerMessageStoreOptions();

        Assert.AreEqual(TimeSpan.FromSeconds(30), options.HealthCheckCacheDuration);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.HealthCheckTimeout);
    }

    [TestMethod]
    public void Cache_duration_and_timeout_bind_from_NimBus_SqlServer()
    {
        var options = Resolve(new Dictionary<string, string?>
        {
            ["NimBus:SqlServer:HealthCheckCacheDuration"] = "00:00:10",
            ["NimBus:SqlServer:HealthCheckTimeout"] = "00:00:02",
        });

        Assert.AreEqual(TimeSpan.FromSeconds(10), options.Value.HealthCheckCacheDuration);
        Assert.AreEqual(TimeSpan.FromSeconds(2), options.Value.HealthCheckTimeout);
    }

    [TestMethod]
    [DataRow("NimBus:SqlServer:HealthCheckCacheDuration", "-00:00:01", "HealthCheckCacheDuration")]
    [DataRow("NimBus:SqlServer:HealthCheckTimeout", "00:00:00", "HealthCheckTimeout")]
    public void Invalid_values_are_refused(string key, string value, string property)
    {
        var options = Resolve(new Dictionary<string, string?> { [key] = value });

        var error = Assert.ThrowsExactly<OptionsValidationException>(() => options.Value);
        StringAssert.Contains(error.Message, property, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Registered_check_is_a_singleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        new NimBusBuilder(services).AddSqlServerMessageStore(o => o.ConnectionString = "Server=localhost;Database=NimBus;Integrated Security=true");
        using var provider = services.BuildServiceProvider();

        Assert.AreSame(
            provider.GetRequiredService<SqlServerMessageStoreHealthCheck>(),
            provider.GetRequiredService<SqlServerMessageStoreHealthCheck>());
    }

    private static SqlServerMessageStoreHealthCheck CreateCheck(TimeProvider time, CountingProbe probe, int cacheSeconds, int timeoutSeconds = 5) =>
        new(
            new SqlServerMessageStoreOptions
            {
                HealthCheckCacheDuration = TimeSpan.FromSeconds(cacheSeconds),
                HealthCheckTimeout = TimeSpan.FromSeconds(timeoutSeconds),
            },
            time,
            probe.RunAsync);

    private static IOptions<SqlServerMessageStoreOptions> Resolve(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        new NimBusBuilder(services).AddSqlServerMessageStore(o => o.ConnectionString = "Server=localhost;Database=NimBus;Integrated Security=true");
        return services.BuildServiceProvider().GetRequiredService<IOptions<SqlServerMessageStoreOptions>>();
    }

    private sealed class CountingProbe
    {
        public int Calls { get; private set; }

        public Exception? Failure { get; init; }

        public bool Hang { get; init; }

        public CancellationToken LastToken { get; private set; }

        public async Task<HealthCheckResult> RunAsync(CancellationToken cancellationToken)
        {
            Calls++;
            LastToken = cancellationToken;
            if (Hang)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Failure is not null)
            {
                throw Failure;
            }

            return HealthCheckResult.Healthy("reachable");
        }
    }
}
