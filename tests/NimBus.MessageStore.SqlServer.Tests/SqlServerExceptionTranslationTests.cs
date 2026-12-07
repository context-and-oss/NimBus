#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.SqlServer;

namespace NimBus.MessageStore.SqlServer.Tests;

[TestClass]
public sealed class SqlServerExceptionTranslationTests
{
    [TestMethod]
    public async Task TranslateAsync_wraps_deadlock_as_provider_neutral_transient_without_details()
    {
        var sqlException = CreateSqlException(1205, "server=secret-host;password=secret-password");

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(() => Task.FromException(sqlException)));

        Assert.IsNull(exception.RetryAfter);
        Assert.IsFalse(exception.Message.Contains("secret-host", StringComparison.Ordinal));
        Assert.IsFalse(exception.Message.Contains("secret-password", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TranslateAsync_does_not_reclassify_non_transient_sql_error()
    {
        var sqlException = CreateSqlException(2627, "duplicate key");

        var exception = await Assert.ThrowsExactlyAsync<SqlException>(
            () => SqlServerExceptionTranslation.TranslateAsync(() => Task.FromException(sqlException)));

        Assert.AreSame(sqlException, exception);
    }

    [TestMethod]
    public async Task TranslateAsync_of_T_wraps_timeout_during_deferred_result_consumption()
    {
        var sqlException = CreateSqlException(-2, "server=secret-host;command timeout");

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(sqlException)));

        Assert.IsNull(exception.RetryAfter);
        Assert.IsFalse(exception.Message.Contains("secret-host", StringComparison.Ordinal));
    }

    private const string Secret = "server=secret-host;password=secret-password";

    [TestMethod]
    [DataRow(4060)]
    [DataRow(40540)]
    [DataRow(40544)]
    [DataRow(40549)]
    [DataRow(40550)]
    [DataRow(1105)]
    [DataRow(20)]
    [DataRow(64)]
    [DataRow(121)]
    [DataRow(10061)]
    [DataRow(18456)]
    public void IsTransient_classifies_failover_login_and_resource_errors_as_transient(int number)
    {
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(CreateSqlException(number, "failure")));
    }

    [TestMethod]
    [DataRow(-2)]
    [DataRow(233)]
    [DataRow(1205)]
    [DataRow(10928)]
    [DataRow(10929)]
    [DataRow(40197)]
    [DataRow(40501)]
    [DataRow(40613)]
    [DataRow(49918)]
    [DataRow(49919)]
    [DataRow(49920)]
    [DataRow(10053)]
    [DataRow(10054)]
    [DataRow(10060)]
    public void IsTransient_keeps_previously_listed_errors_transient(int number)
    {
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(CreateSqlException(number, "failure")));
    }

    [TestMethod]
    [DataRow(2627)]
    [DataRow(547)]
    public void IsTransient_does_not_classify_unlisted_errors(int number)
    {
        Assert.IsFalse(SqlServerExceptionTranslation.IsTransient(CreateSqlException(number, "failure")));
    }

    [TestMethod]
    public async Task TranslateAsync_translates_authentication_failure_without_details()
    {
        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException(new AuthenticationFailedException(Secret))));

        AssertSanitized(exception);
    }

    [TestMethod]
    public async Task TranslateAsync_of_T_translates_credential_unavailable_without_details()
    {
        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new CredentialUnavailableException(Secret))));

        AssertSanitized(exception);
    }

    [TestMethod]
    public async Task TranslateAsync_logs_translated_sql_error_once_with_its_number_only()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException(CreateSqlException(18456, Secret)), logger));

        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, 18456)), "The entry should carry the SQL error number.");
        Assert.IsTrue(entry.Message.Contains("18456", StringComparison.Ordinal));
        AssertNoSecret(entry);
    }

    [TestMethod]
    public async Task TranslateAsync_logs_authentication_failure_once_with_its_type_name_only()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new AuthenticationFailedException(Secret)), logger));

        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Message.Contains(nameof(AuthenticationFailedException), StringComparison.Ordinal));
        AssertNoSecret(entry);
    }

    [TestMethod]
    public async Task TranslateAsync_does_not_log_untranslated_failures()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<SqlException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException(CreateSqlException(2627, Secret)), logger));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => SqlServerExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new InvalidOperationException(Secret)), logger));

        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    public void LoggerFor_returns_the_logger_associated_with_a_connection()
    {
        var logger = new CapturingLogger();
        using var connection = new SqlConnection();
        using var other = new SqlConnection();

        SqlServerExceptionTranslation.AssociateLogger(connection, logger);

        Assert.AreSame(logger, SqlServerExceptionTranslation.LoggerFor(connection));
        Assert.AreSame(
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            SqlServerExceptionTranslation.LoggerFor(other));
    }

    private static void AssertSanitized(StorageProviderTransientException exception)
    {
        Assert.AreEqual("SQL Server message store is temporarily unavailable.", exception.Message);
        Assert.IsNull(exception.RetryAfter);
        Assert.IsNull(exception.InnerException);
        Assert.IsFalse(exception.ToString().Contains("secret", StringComparison.Ordinal));
    }

    private static void AssertNoSecret(CapturedEntry entry)
    {
        Assert.IsNull(entry.Exception, "The native exception must not be attached to the entry.");
        Assert.IsFalse(entry.Message.Contains("secret", StringComparison.Ordinal));
        Assert.IsFalse(entry.Values.Any(v => v.Value?.ToString()?.Contains("secret", StringComparison.Ordinal) == true));
    }

    internal sealed record CapturedEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyList<KeyValuePair<string, object?>> Values);

    internal sealed class CapturingLogger : ILogger
    {
        public List<CapturedEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new CapturedEntry(
                logLevel,
                formatter(state, exception),
                exception,
                state as IReadOnlyList<KeyValuePair<string, object?>> ?? Array.Empty<KeyValuePair<string, object?>>()));
    }

    internal static SqlException CreateSqlException(int number, string message)
    {
        var error = (SqlError)Activator.CreateInstance(
            typeof(SqlError),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { number, (byte)0, (byte)0, "server", message, "procedure", 0, 0, null },
            culture: null)!;
        var errors = (SqlErrorCollection)Activator.CreateInstance(
            typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection)
            .GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(errors, new object[] { error });

        return (SqlException)Activator.CreateInstance(
            typeof(SqlException),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { message, errors, null, Guid.NewGuid() },
            culture: null)!;
    }
}
