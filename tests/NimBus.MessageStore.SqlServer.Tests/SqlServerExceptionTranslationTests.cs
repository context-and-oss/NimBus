#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using System.Transactions;
using Azure.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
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
    [DataRow(258)]
    [DataRow(11001)]
    [DataRow(53)]
    [DataRow(40)]
    [DataRow(35)]
    [DataRow(2)]
    public void IsTransient_classifies_connection_errors_as_transient(int number)
    {
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(CreateSqlException(number, "failure", errorClass: 20)));
    }

    [TestMethod]
    [DataRow(258, (byte)15)]
    [DataRow(11001, (byte)16)]
    [DataRow(53, (byte)16)]
    [DataRow(40, (byte)16)]
    [DataRow(35, (byte)16)]
    [DataRow(2, (byte)16)]
    public void IsTransient_does_not_classify_new_connection_numbers_below_class_20(int number, byte errorClass)
    {
        Assert.IsFalse(SqlServerExceptionTranslation.IsTransient(CreateSqlException(number, "failure", errorClass)));
    }

    [TestMethod]
    public void IsTransient_classifies_statement_class_20_with_socket_or_win32_inner_exception()
    {
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(
            CreateSqlException(111, Secret, errorClass: 20, innerException: new SocketException(111))));
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(
            CreateSqlException(111, Secret, errorClass: 20, innerException: new Win32Exception(111))));
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(
            CreateSqlException(104, Secret, errorClass: 20, innerException: new IOException("reset", new SocketException(104)))));
        Assert.IsFalse(SqlServerExceptionTranslation.IsTransient(
            CreateSqlException(111, Secret, errorClass: 16, innerException: new SocketException(111))));
        Assert.IsFalse(SqlServerExceptionTranslation.IsTransient(
            CreateSqlException(99999, Secret, errorClass: 20, innerException: null)));
    }

    [TestMethod]
    public async Task TranslateOpenAsync_classifies_any_class_20_sql_exception_as_transient()
    {
        var logger = new CapturingLogger();
        var linuxSocketError = CreateSqlException(111, Secret, errorClass: 20);

        var translated = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () => Task.FromException(linuxSocketError),
                connectionTimeoutSeconds: 15,
                poolingEnabled: true,
                logger));

        AssertSanitized(translated);
        var entry = logger.Entries.Single();
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, 111)));
        AssertNoSecret(entry);

        var nonFatal = CreateSqlException(2627, Secret, errorClass: 14);
        var thrown = await Assert.ThrowsExactlyAsync<SqlException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () => Task.FromException(nonFatal),
                connectionTimeoutSeconds: 15,
                poolingEnabled: true,
                logger));
        Assert.AreSame(nonFatal, thrown);
    }

    [TestMethod]
    public async Task Reconnect_wrapper_number_0_class_11_inherits_inner_sql_exception_classification()
    {
        var transientInner = CreateSqlException(64, Secret, errorClass: 20);
        var transientWrapper = CreateSqlException(0, Secret, errorClass: 11, innerException: transientInner);
        Assert.IsTrue(SqlServerExceptionTranslation.IsTransient(transientWrapper));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateAsync(() => Task.FromException(transientWrapper))));

        var openOnlyInner = CreateSqlException(111, Secret, errorClass: 20);
        var openWrapper = CreateSqlException(0, Secret, errorClass: 11, innerException: openOnlyInner);
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () => Task.FromException(openWrapper),
                connectionTimeoutSeconds: 15)));

        var nonTransientInner = CreateSqlException(2627, Secret, errorClass: 14);
        var nonTransientWrapper = CreateSqlException(0, Secret, errorClass: 11, innerException: nonTransientInner);
        Assert.IsFalse(SqlServerExceptionTranslation.IsTransient(nonTransientWrapper));
        var plainCancel = CreateSqlException(0, Secret, errorClass: 11);
        Assert.IsFalse(SqlServerExceptionTranslation.IsTransient(plainCancel));
    }

    [TestMethod]
    public async Task TranslateOpenAsync_translates_timeout_exception_without_details()
    {
        var logger = new CapturingLogger();

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () => Task.FromException(new TimeoutException(Secret)),
                connectionTimeoutSeconds: 15,
                poolingEnabled: true,
                logger));

        AssertSanitized(exception);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Message.Contains(nameof(TimeoutException), StringComparison.Ordinal));
        AssertNoSecret(entry);

        var queryTimeout = new TimeoutException(Secret);
        var thrown = await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => SqlServerExceptionTranslation.TranslateAsync(() => Task.FromException(queryTimeout), logger));
        Assert.AreSame(queryTimeout, thrown);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    [DataRow(0, (byte)20, true)]
    [DataRow(-1, (byte)20, true)]
    [DataRow(0, (byte)11, false)]
    [DataRow(0, (byte)16, false)]
    [DataRow(-1, (byte)11, false)]
    public void IsTransient_classifies_zero_and_minus_one_only_for_fatal_connection_class(int number, byte errorClass, bool expected)
    {
        Assert.AreEqual(expected, SqlServerExceptionTranslation.IsTransient(CreateSqlException(number, "failure", errorClass)));
    }

    [TestMethod]
    public async Task StoreMessage_refused_port_translates_to_storage_provider_transient()
    {
        var store = new SqlServerMessageStore(Options.Create(new SqlServerMessageStoreOptions
        {
            ConnectionString = "Server=tcp:127.0.0.1,1;Database=master;User Id=sa;Password=secret-password;Connect Timeout=2;Encrypt=False;Pooling=False;",
        }));

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => store.StoreMessage(CreateMessageEntity()));

        AssertSanitized(exception);
        Assert.IsFalse(exception.ToString().Contains("127.0.0.1", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TranslateOpenAsync_unknown_host_translates_to_storage_provider_transient()
    {
        var logger = new CapturingLogger();
        var dnsFailure = CreateSqlException(
            11001,
            "No such host is known (nimbus-unreachable.invalid).",
            errorClass: 20,
            innerException: new SocketException((int)SocketError.HostNotFound));

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () => Task.FromException(dnsFailure),
                connectionTimeoutSeconds: 15,
                poolingEnabled: true,
                logger));

        AssertSanitized(exception);
        Assert.IsFalse(exception.ToString().Contains("nimbus-unreachable.invalid", StringComparison.Ordinal));
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsFalse(entry.Message.Contains("nimbus-unreachable.invalid", StringComparison.Ordinal));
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
    public async Task TranslateOpenAsync_translates_slow_invalid_operation_as_pool_exhaustion_without_details()
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger();

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () =>
                {
                    clock.Advance(TimeSpan.FromSeconds(15));
                    return Task.FromException(new InvalidOperationException(Secret));
                },
                connectionTimeoutSeconds: 15,
                poolingEnabled: true,
                logger,
                clock));

        AssertSanitized(exception);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        AssertNoSecret(entry);
    }

    [TestMethod]
    [DataRow(15, 0, true)]
    [DataRow(15, 13000, true)]
    [DataRow(1, 0, true)]
    [DataRow(0, 15000, true)]
    [DataRow(15, 15000, false)]
    public async Task TranslateOpenAsync_does_not_translate_immediate_unbounded_or_unpooled_invalid_operation(
        int connectionTimeoutSeconds,
        int elapsedMs,
        bool poolingEnabled)
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var failure = new InvalidOperationException(Secret);

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(elapsedMs));
                    return Task.FromException(failure);
                },
                connectionTimeoutSeconds,
                poolingEnabled,
                logger,
                clock));

        Assert.AreSame(failure, thrown);
        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    [DataRow("Server=tcp:127.0.0.1,1;Database=master;", true)]
    [DataRow("Server=tcp:127.0.0.1,1;Database=master;Pooling=True;", true)]
    [DataRow("Server=tcp:127.0.0.1,1;Database=master;Pooling=False;", false)]
    [DataRow("", false)]
    public void ParsePoolingEnabled_reads_pooling_setting_from_connection_string(string connectionString, bool expected)
    {
        Assert.AreEqual(expected, SqlServerMessageStore.ParsePoolingEnabled(connectionString));
    }

    [TestMethod]
    public async Task TranslateOpenAsync_does_not_translate_invalid_operation_inside_ambient_transaction()
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var failure = new InvalidOperationException(Secret);

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => SqlServerExceptionTranslation.TranslateOpenAsync(
                () =>
                {
                    clock.Advance(TimeSpan.FromSeconds(15));
                    return Task.FromException(failure);
                },
                connectionTimeoutSeconds: 15,
                poolingEnabled: true,
                logger,
                clock));

        Assert.AreSame(failure, thrown);
        Assert.AreEqual(0, logger.Entries.Count);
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

    private static MessageEntity CreateMessageEntity() => new()
    {
        EventId = "evt-1",
        MessageId = "msg-1",
        EndpointId = "endpoint-1",
        SessionId = "session-1",
        EventTypeId = "OrderCreated",
        MessageType = MessageType.EventRequest,
        From = "producer",
        To = "endpoint-1",
        EnqueuedTimeUtc = DateTime.UtcNow,
        MessageContent = new MessageContent(),
    };

    internal static SqlException CreateSqlException(int number, string message, byte errorClass = 0, Exception? innerException = null)
    {
        var error = (SqlError)Activator.CreateInstance(
            typeof(SqlError),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { number, (byte)0, errorClass, "server", message, "procedure", 0, 0, null },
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
            args: new object?[] { message, errors, innerException, Guid.NewGuid() },
            culture: null)!;
    }
}
