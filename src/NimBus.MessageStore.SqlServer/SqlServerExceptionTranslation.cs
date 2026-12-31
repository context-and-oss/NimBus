using System;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Transactions;
using Azure.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore.SqlServer;

/// <summary>
/// Translates retryable SQL Server failures at the provider boundary so callers
/// can apply provider-neutral retry policy without receiving database details.
/// </summary>
internal static partial class SqlServerExceptionTranslation
{
    private const string TransientFailureMessage = "SQL Server message store is temporarily unavailable.";
    private const byte FatalConnectionErrorClass = 20;
    private static readonly TimeSpan PoolTimeoutMargin = TimeSpan.FromSeconds(1);

    // The Dapper shims receive only the connection, so the store attaches its logger to each
    // connection it opens. Weak keys: an entry goes away with its connection.
    private static readonly ConditionalWeakTable<SqlConnection, ILogger> ConnectionLoggers = new();

    /// <summary>Attaches the logger that translations of failures on <paramref name="connection"/> write to.</summary>
    internal static void AssociateLogger(SqlConnection connection, ILogger logger) =>
        ConnectionLoggers.AddOrUpdate(connection, logger);

    /// <summary>Returns the logger attached to <paramref name="connection"/>, or a null logger.</summary>
    internal static ILogger LoggerFor(SqlConnection connection) =>
        ConnectionLoggers.TryGetValue(connection, out var logger) ? logger : NullLogger.Instance;

    public static async Task<T> TranslateAsync<T>(Func<Task<T>> action, ILogger? logger = null)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (SqlException ex) when (IsTransient(ex))
        {
            throw Translated(UnwrapReconnectWrapper(ex), logger);
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslatedExceptionType(ex, logger);
        }
    }

    public static async Task TranslateAsync(Func<Task> action, ILogger? logger = null)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (SqlException ex) when (IsTransient(ex))
        {
            throw Translated(UnwrapReconnectWrapper(ex), logger);
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslatedExceptionType(ex, logger);
        }
    }

    /// <summary>
    /// Translates transient failures from <c>SqlConnection.OpenAsync</c>. Any fatal-connection
    /// <see cref="SqlException"/> (Class 20+), <see cref="TimeoutException"/>, and a pool-exhaustion
    /// <see cref="InvalidOperationException"/> (only when pooling is enabled, the open waited at
    /// least the connect timeout minus a small margin, and no ambient transaction is active)
    /// translate to <see cref="StorageProviderTransientException"/>.
    /// </summary>
    public static async Task TranslateOpenAsync(
        Func<Task> action,
        int connectionTimeoutSeconds,
        bool poolingEnabled = true,
        ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (SqlException ex) when (IsTransientOnOpen(ex))
        {
            throw Translated(UnwrapReconnectWrapper(ex), logger);
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslatedExceptionType(ex, logger);
        }
        catch (TimeoutException ex)
        {
            throw TranslatedExceptionType(ex, logger);
        }
        catch (InvalidOperationException ex) when (IsPoolTimeoutCandidate(connectionTimeoutSeconds, poolingEnabled, clock.GetElapsedTime(started)))
        {
            throw TranslatedExceptionType(ex, logger);
        }
    }

    // Classification rule: distinguish store unavailability from bad messages or statements.
    // Failures that affect every message alike (network, DNS, TLS/certificate, proxy, sign-in,
    // wrong server or port, connection-pool exhaustion) translate so callers reschedule and raise
    // store-unavailable signals. Failures tied to a specific message or statement (such as 2627,
    // 547, or SQL statement errors 258/11001 below Class 20) remain untranslated.
    internal static bool IsTransient(SqlException exception) =>
        IsTransientStatementCore(UnwrapReconnectWrapper(exception));

    internal static bool IsTransientOnOpen(SqlException exception)
    {
        var effective = UnwrapReconnectWrapper(exception);
        return effective.Class >= FatalConnectionErrorClass || IsTransientStatementCore(effective);
    }

    private static bool IsTransientStatementCore(SqlException exception)
    {
        if (exception.Number is
            -2 or      // Command timeout (Class 11).
            20 or      // The instance does not support encryption (seen during failover).
            64 or      // Connection was terminated (network name no longer available).
            121 or     // Semaphore timeout on the transport.
            233 or     // Connection initialization failure.
            1105 or    // Filegroup full.
            1205 or    // Deadlock victim (Class 13).
            4060 or    // Cannot open database (failover, restore, or missing permission).
            18456 or   // Login failed (rotated credential or removed principal).
            10928 or 10929 or
            40197 or 40501 or 40613 or
            40540 or 40544 or 40549 or 40550 or
            49918 or 49919 or 49920 or
            10053 or 10054 or 10060 or 10061)
        {
            return true;
        }

        if (exception.Class < FatalConnectionErrorClass)
        {
            return false;
        }

        // Fatal connection severity (Class 20+): SNI/OS connection codes (SQL Server reuses
        // 258 at Class 15 and 11001 at Class 16 for statement errors, and Number 0 Class 11
        // for user cancellation) or an underlying transport exception (covers Linux errno
        // values such as 111 ECONNREFUSED or 104 ECONNRESET).
        return exception.Number is -1 or 0 or 2 or 35 or 40 or 53 or 258 or 11001
            || HasTransportInnerException(exception);
    }

    private static SqlException UnwrapReconnectWrapper(SqlException exception)
    {
        // After exhausted reconnects, SqlClient wraps the underlying SqlException in a
        // Number 0, Class 11 outer SqlException; classify and log based on the inner cause.
        var current = exception;
        while (current.Number == 0 && current.Class == 11 && current.InnerException is SqlException inner)
        {
            current = inner;
        }

        return current;
    }

    private static bool HasTransportInnerException(SqlException exception) =>
        exception.InnerException is SocketException or Win32Exception
            or IOException { InnerException: SocketException or Win32Exception };

    private static bool IsPoolTimeoutCandidate(int connectionTimeoutSeconds, bool poolingEnabled, TimeSpan elapsed)
    {
        if (!poolingEnabled || connectionTimeoutSeconds <= 0 || Transaction.Current is not null)
        {
            return false;
        }

        var timeout = TimeSpan.FromSeconds(connectionTimeoutSeconds);
        var threshold = timeout > PoolTimeoutMargin
            ? timeout - PoolTimeoutMargin
            : TimeSpan.FromMilliseconds(timeout.TotalMilliseconds / 2.0);
        return elapsed >= threshold;
    }

    // Log only the error number or the exception type: native messages carry server names,
    // logins, and Azure.Identity authority hosts and tenant ids, so the exception is never attached.
    private static StorageProviderTransientException Translated(SqlException exception, ILogger? logger)
    {
        LogSqlTransientFailure(logger ?? NullLogger.Instance, exception.Number);
        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    private static StorageProviderTransientException TranslatedExceptionType(Exception exception, ILogger? logger)
    {
        LogSqlTransientExceptionType(logger ?? NullLogger.Instance, exception.GetType().Name);
        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQL SERVER TRANSIENT: ErrorNumber: {ErrorNumber}")]
    private static partial void LogSqlTransientFailure(ILogger logger, int errorNumber);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQL SERVER TRANSIENT: ExceptionType: {ExceptionType}")]
    private static partial void LogSqlTransientExceptionType(ILogger logger, string exceptionType);
}
