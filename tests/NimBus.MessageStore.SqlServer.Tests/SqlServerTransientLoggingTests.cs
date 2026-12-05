#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Extensions;
using NimBus.MessageStore.Abstractions;
using static NimBus.MessageStore.SqlServer.Tests.SqlServerExceptionTranslationTests;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// Proves translated failures are logged on the store's real call path: a login rejected with
/// SQL error 18456 against the live server, once at connection open through a logger the store
/// received from dependency injection, and once inside a Dapper shim.
/// </summary>
[TestClass]
public sealed class SqlServerTransientLoggingTests
{
    private const string WrongPassword = "secret-password-not-valid-1!";

    [TestMethod]
    public async Task Store_from_DI_logs_a_login_failure_at_connection_open_without_secrets()
    {
        var connectionString = WithWrongPassword(SqlServerStoreTestHarness.GetConnectionString());
        var provider = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging(logging => logging.AddProvider(provider));
        new NimBusBuilder(services).AddSqlServerMessageStore(options =>
        {
            options.ConnectionString = connectionString;
            options.Schema = "dbo";
        });
        await using var serviceProvider = services.BuildServiceProvider();
        var store = serviceProvider.GetRequiredService<IEndpointMetadataStore>();

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => store.GetEndpointMetadata("endpoint-1"));

        Assert.IsNull(exception.InnerException);
        var entry = provider.Logger.Entries.Single(e => e.Message.Contains("SQL SERVER TRANSIENT", StringComparison.Ordinal));
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, 18456)), entry.Message);
        AssertNoConnectionDetails(entry, connectionString);
    }

    [TestMethod]
    public async Task Dapper_shim_logs_a_login_failure_through_the_connection_logger()
    {
        var connectionString = WithWrongPassword(SqlServerStoreTestHarness.GetConnectionString());
        var logger = new CapturingLogger();
        await using var connection = new SqlConnection(connectionString);
        SqlServerExceptionTranslation.AssociateLogger(connection, logger);

        // Dapper opens the closed connection inside the shim, so the rejected login is
        // translated by the shim rather than by the store's OpenAsync.
        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => connection.ExecuteAsync("SELECT 1"));

        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, 18456)), entry.Message);
        AssertNoConnectionDetails(entry, connectionString);
    }

    private static string WithWrongPassword(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrEmpty(builder.UserID))
        {
            Assert.Inconclusive("NIMBUS_SQL_TEST_CONNECTION does not use SQL authentication; a wrong password cannot be supplied.");
        }

        builder.Password = WrongPassword;
        builder.Pooling = false;
        builder.ConnectRetryCount = 0;
        return builder.ConnectionString;
    }

    private static void AssertNoConnectionDetails(CapturedEntry entry, string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var fragments = new[] { WrongPassword, builder.DataSource, builder.UserID };
        Assert.IsNull(entry.Exception, "The native exception must not be attached to the entry.");
        foreach (var fragment in fragments.Where(f => !string.IsNullOrEmpty(f)))
        {
            Assert.IsFalse(entry.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase), $"Entry leaks '{fragment}'.");
            Assert.IsFalse(
                entry.Values.Any(v => v.Value?.ToString()?.Contains(fragment, StringComparison.OrdinalIgnoreCase) == true),
                $"Entry values leak '{fragment}'.");
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public CapturingLogger Logger { get; } = new();

        public ILogger CreateLogger(string categoryName) => Logger;

        public void Dispose()
        {
        }
    }
}
