using System;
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
            throw Translated(ex, logger);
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
            throw Translated(ex, logger);
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslatedExceptionType(ex, logger);
        }
    }

    /// <summary>
    /// Translates transient failures from <c>SqlConnection.OpenAsync</c>. In addition to the
    /// query-path rules, translates a pool-exhaustion <see cref="InvalidOperationException"/>
    /// (which SqlClient throws with no non-localized code) only when the open waited at least
    /// the connection's connect timeout minus a small margin and no ambient transaction is active.
    /// Immediate configuration or programming errors stay untranslated.
    /// </summary>
    public static async Task TranslateOpenAsync(
        Func<Task> action,
        int connectionTimeoutSeconds,
        ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (SqlException ex) when (IsTransient(ex))
        {
            throw Translated(ex, logger);
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslatedExceptionType(ex, logger);
        }
        catch (InvalidOperationException ex) when (IsPoolTimeoutCandidate(connectionTimeoutSeconds, clock.GetElapsedTime(started)))
        {
            throw TranslatedExceptionType(ex, logger);
        }
    }

    internal static bool IsTransient(SqlException exception) =>
        exception.Number switch
        {
            -2 or      // Command timeout.
            2 or       // Named Pipes file not found / SNI connection terminated.
            20 or      // The instance does not support encryption (seen during failover).
            35 or      // SNI internal transport/connect exception.
            40 or      // SNI could not open a connection to SQL Server.
            53 or      // Network path was not found.
            64 or      // Connection was terminated (network name no longer available).
            121 or     // Semaphore timeout on the transport.
            233 or     // Connection initialization failure.
            258 or     // SNI wait timeout (refused port or unresponsive host).
            1105 or    // Filegroup full.
            1205 or    // Deadlock victim.
            4060 or    // Cannot open database (failover, restore, or missing permission).
            18456 or   // Login failed (rotated credential or removed principal).
            10928 or 10929 or
            40197 or 40501 or 40613 or
            40540 or 40544 or 40549 or 40550 or
            49918 or 49919 or 49920 or
            10053 or 10054 or 10060 or 10061 or
            11001 => true, // Host not found (DNS resolution failure).
            // Client-side SNI/transport errors with no native error code use 0 or -1 at
            // fatal severity (Class 20); user cancellation and command errors use Class 11.
            0 or -1 => exception.Class >= FatalConnectionErrorClass,
            _ => false,
        };

    private static bool IsPoolTimeoutCandidate(int connectionTimeoutSeconds, TimeSpan elapsed)
    {
        if (connectionTimeoutSeconds <= 0 || Transaction.Current is not null)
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
