using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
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
            throw Translated(ex, logger);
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
            throw Translated(ex, logger);
        }
    }

    internal static bool IsTransient(SqlException exception) =>
        exception.Number is
            -2 or      // Command timeout.
            20 or      // The instance does not support encryption (seen during failover).
            64 or      // Connection was terminated (network name no longer available).
            121 or     // Semaphore timeout on the transport.
            233 or     // Connection initialization failure.
            1105 or    // Filegroup full.
            1205 or    // Deadlock victim.
            4060 or    // Cannot open database (failover, restore, or missing permission).
            18456 or   // Login failed (rotated credential or removed principal).
            10928 or 10929 or
            40197 or 40501 or 40613 or
            40540 or 40544 or 40549 or 40550 or
            49918 or 49919 or 49920 or
            10053 or 10054 or 10060 or 10061;

    // Log only the error number or the exception type: native messages carry server names,
    // logins, and Azure.Identity authority hosts and tenant ids, so the exception is never attached.
    private static StorageProviderTransientException Translated(SqlException exception, ILogger? logger)
    {
        LogSqlTransientFailure(logger ?? NullLogger.Instance, exception.Number);
        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    private static StorageProviderTransientException Translated(AuthenticationFailedException exception, ILogger? logger)
    {
        LogSqlAuthenticationFailure(logger ?? NullLogger.Instance, exception.GetType().Name);
        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQL SERVER TRANSIENT: ErrorNumber: {ErrorNumber}")]
    private static partial void LogSqlTransientFailure(ILogger logger, int errorNumber);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQL SERVER TRANSIENT: ExceptionType: {ExceptionType}")]
    private static partial void LogSqlAuthenticationFailure(ILogger logger, string exceptionType);
}
