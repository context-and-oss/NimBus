using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore;

/// <summary>
/// Internal helpers that translate Cosmos-specific exceptions into provider-neutral
/// equivalents at the message store boundary. Consumers see only the abstractions
/// surface — they should never need to <c>using Microsoft.Azure.Cosmos;</c>.
/// </summary>
internal static partial class CosmosExceptionTranslation
{
    private const string TransientFailureMessage = "Cosmos DB message store is temporarily unavailable.";

    // Classification rule: distinguish store unavailability from bad messages or requests.
    // Failures that affect every message alike (network, DNS, TLS/certificate, proxy, sign-in,
    // wrong host or port, client timeouts) translate so callers reschedule and raise
    // store-unavailable signals. Failures tied to a specific request or document (400, 404, 409,
    // 412, 413, etc.) remain untranslated.
    internal static bool IsTransient(CosmosException exception) =>
        IsTransientStatusCode(exception.StatusCode);

    internal static bool IsTransient(HttpRequestException exception)
    {
        if (exception.HttpRequestError == HttpRequestError.ProxyTunnelError)
        {
            return true;
        }

        if (exception.StatusCode is { } statusCode)
        {
            return IsTransientStatusCode(statusCode);
        }

        return exception.HttpRequestError is not (
            HttpRequestError.ConfigurationLimitExceeded or
            HttpRequestError.ExtendedConnectNotSupported or
            HttpRequestError.VersionNegotiationError);
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) => statusCode switch
    {
        // A rotated key, an expired token or a removed role assignment: retry under the
        // caller's attempt budget rather than dead-letter on the first delivery.
        HttpStatusCode.Unauthorized => true,
        HttpStatusCode.Forbidden => true,
        HttpStatusCode.RequestTimeout => true,
        HttpStatusCode.Gone => true,
        HttpStatusCode.TooManyRequests => true,
        HttpStatusCode.InternalServerError => true,
        HttpStatusCode.BadGateway => true,
        HttpStatusCode.ServiceUnavailable => true,
        HttpStatusCode.GatewayTimeout => true,
        (HttpStatusCode)449 => true, // Cosmos-specific Retry With response.
        _ => false,
    };

    internal static void ThrowIfTransient(
        CosmosException exception,
        ILogger? logger = null,
        [CallerMemberName] string operation = "")
    {
        logger ??= NullLogger.Instance;
        if (!IsTransient(exception))
        {
            return;
        }

        var retryAfter = exception.RetryAfter > TimeSpan.Zero
            ? exception.RetryAfter
            : null;

        // Log only deliberately selected diagnostic fields while the native
        // exception is still available. Cosmos exception messages and metadata
        // can contain account hosts, database names, activity IDs, or payload
        // details and therefore must not be attached to this warning.
        LogCosmosTransientOperation(logger, operation, (int)exception.StatusCode, retryAfter);

        if (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new RequestLimitException(TransientFailureMessage, retryAfter);
        }

        // Do not attach the native exception: provider messages can contain
        // account, host, or database details that must not cross this boundary.
        throw new StorageProviderTransientException(TransientFailureMessage, retryAfter);
    }

    internal static T TranslateTransient<T>(
        Func<T> action,
        ILogger? logger = null,
        [CallerMemberName] string operation = "")
    {
        try
        {
            return action();
        }
        catch (CosmosException ex)
        {
            ThrowIfTransient(ex, logger, operation);
            throw;
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (HttpRequestException ex) when (IsTransient(ex))
        {
            throw TranslateHttpFailure(ex, logger, operation);
        }
        catch (TimeoutException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (AggregateException ex) when (IsTransientAggregate(ex, includeNonCallerCancellation: false, CancellationToken.None))
        {
            throw TranslateAggregateFailure(ex, logger, operation);
        }
    }

    public static async Task<T> TranslateTransientAsync<T>(
        Func<Task<T>> action,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        [CallerMemberName] string operation = "")
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (CosmosException ex)
        {
            ThrowIfTransient(ex, logger, operation);
            throw;
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (HttpRequestException ex) when (IsTransient(ex))
        {
            throw TranslateHttpFailure(ex, logger, operation);
        }
        catch (TimeoutException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (AggregateException ex) when (TryGetCallerCancellation(ex, cancellationToken, out var callerCancellation))
        {
            ExceptionDispatchInfo.Capture(callerCancellation).Throw();
            throw;
        }
        catch (AggregateException ex) when (IsTransientAggregate(ex, includeNonCallerCancellation: true, cancellationToken))
        {
            throw TranslateAggregateFailure(ex, logger, operation);
        }
    }

    public static async Task TranslateTransientAsync(
        Func<Task> action,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        [CallerMemberName] string operation = "")
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (CosmosException ex)
        {
            ThrowIfTransient(ex, logger, operation);
            throw;
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (HttpRequestException ex) when (IsTransient(ex))
        {
            throw TranslateHttpFailure(ex, logger, operation);
        }
        catch (TimeoutException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (AggregateException ex) when (TryGetCallerCancellation(ex, cancellationToken, out var callerCancellation))
        {
            ExceptionDispatchInfo.Capture(callerCancellation).Throw();
            throw;
        }
        catch (AggregateException ex) when (IsTransientAggregate(ex, includeNonCallerCancellation: true, cancellationToken))
        {
            throw TranslateAggregateFailure(ex, logger, operation);
        }
    }

    internal static FeedIterator<T> Wrap<T>(
        FeedIterator<T> iterator,
        ILogger? logger = null,
        [CallerMemberName] string operation = "") =>
        new TransientTranslatingFeedIterator<T>(iterator, logger, operation);

    private sealed class TransientTranslatingFeedIterator<T> : FeedIterator<T>
    {
        private readonly FeedIterator<T> _inner;
        private readonly ILogger? _logger;
        private readonly string _operation;

        public TransientTranslatingFeedIterator(FeedIterator<T> inner, ILogger? logger, string operation)
        {
            _inner = inner;
            _logger = logger;
            _operation = operation;
        }

        public override bool HasMoreResults => _inner.HasMoreResults;

        public override Task<FeedResponse<T>> ReadNextAsync(CancellationToken cancellationToken = default) =>
            TranslateTransientAsync(() => _inner.ReadNextAsync(cancellationToken), cancellationToken, _logger, _operation);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    public static async Task<T> TranslateAsync<T>(
        Func<Task<T>> action,
        CancellationToken cancellationToken,
        string? endpointId = null,
        ILogger? logger = null,
        [CallerMemberName] string operation = "")
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new EndpointNotFoundException(endpointId ?? "(unknown)", ex);
        }
        catch (CosmosException ex) when (IsTransient(ex))
        {
            ThrowIfTransient(ex, logger, operation);
            throw;
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (HttpRequestException ex) when (IsTransient(ex))
        {
            throw TranslateHttpFailure(ex, logger, operation);
        }
        catch (TimeoutException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (AggregateException ex) when (TryGetCallerCancellation(ex, cancellationToken, out var callerCancellation))
        {
            ExceptionDispatchInfo.Capture(callerCancellation).Throw();
            throw;
        }
        catch (AggregateException ex) when (IsTransientAggregate(ex, includeNonCallerCancellation: true, cancellationToken))
        {
            throw TranslateAggregateFailure(ex, logger, operation);
        }
    }

    public static async Task TranslateAsync(
        Func<Task> action,
        CancellationToken cancellationToken,
        string? endpointId = null,
        ILogger? logger = null,
        [CallerMemberName] string operation = "")
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new EndpointNotFoundException(endpointId ?? "(unknown)", ex);
        }
        catch (CosmosException ex) when (IsTransient(ex))
        {
            ThrowIfTransient(ex, logger, operation);
            throw;
        }
        catch (AuthenticationFailedException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (HttpRequestException ex) when (IsTransient(ex))
        {
            throw TranslateHttpFailure(ex, logger, operation);
        }
        catch (TimeoutException ex)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TranslateClientFailure(ex, logger, operation);
        }
        catch (AggregateException ex) when (TryGetCallerCancellation(ex, cancellationToken, out var callerCancellation))
        {
            ExceptionDispatchInfo.Capture(callerCancellation).Throw();
            throw;
        }
        catch (AggregateException ex) when (IsTransientAggregate(ex, includeNonCallerCancellation: true, cancellationToken))
        {
            throw TranslateAggregateFailure(ex, logger, operation);
        }
    }

    private static bool TryGetCallerCancellation(
        AggregateException exception,
        CancellationToken cancellationToken,
        [NotNullWhen(true)] out OperationCanceledException? callerCancellation)
    {
        callerCancellation = null;
        if (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        foreach (var inner in exception.Flatten().InnerExceptions)
        {
            if (inner is OperationCanceledException oce)
            {
                callerCancellation = oce;
                return true;
            }
        }

        return false;
    }

    private static bool IsTransientAggregate(
        AggregateException exception,
        bool includeNonCallerCancellation,
        CancellationToken cancellationToken)
    {
        var innerExceptions = exception.Flatten().InnerExceptions;
        if (innerExceptions.Count == 0)
        {
            return false;
        }

        foreach (var inner in innerExceptions)
        {
            if (!IsTransientInner(inner, includeNonCallerCancellation, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTransientInner(
        Exception exception,
        bool includeNonCallerCancellation,
        CancellationToken cancellationToken) => exception switch
    {
        CosmosException cosmos => IsTransient(cosmos),
        AuthenticationFailedException => true,
        HttpRequestException http => IsTransient(http),
        TimeoutException => true,
        OperationCanceledException => includeNonCallerCancellation && !cancellationToken.IsCancellationRequested,
        _ => false,
    };

    // Native exception messages can carry account hosts, authority URLs, or tenant ids, so only
    // safe classification fields are logged and the native exception is never attached.
    private static StorageProviderTransientException TranslateClientFailure(
        Exception exception,
        ILogger? logger,
        string operation)
    {
        LogCosmosTransientExceptionType(logger ?? NullLogger.Instance, operation, exception.GetType().Name);
        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    private static StorageProviderTransientException TranslateAggregateFailure(
        AggregateException exception,
        ILogger? logger,
        string operation)
    {
        var innerCount = exception.Flatten().InnerExceptions.Count;
        LogCosmosAggregateFailure(logger ?? NullLogger.Instance, operation, exception.GetType().Name, innerCount);
        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    private static StorageProviderTransientException TranslateHttpFailure(
        HttpRequestException exception,
        ILogger? logger,
        string operation)
    {
        var effectiveLogger = logger ?? NullLogger.Instance;
        if (exception.StatusCode is { } statusCode)
        {
            LogCosmosHttpStatusFailure(effectiveLogger, operation, exception.GetType().Name, (int)statusCode);
        }
        else
        {
            LogCosmosHttpTransportFailure(effectiveLogger, operation, exception.GetType().Name, exception.HttpRequestError);
        }

        return new StorageProviderTransientException(TransientFailureMessage, retryAfter: null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "COSMOS TRANSIENT: Operation: {Operation}, ExceptionType: {ExceptionType}")]
    private static partial void LogCosmosTransientExceptionType(ILogger logger, string operation, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "COSMOS TRANSIENT: Operation: {Operation}, ExceptionType: {ExceptionType}, InnerCount: {InnerCount}")]
    private static partial void LogCosmosAggregateFailure(ILogger logger, string operation, string exceptionType, int innerCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "COSMOS TRANSIENT: Operation: {Operation}, ExceptionType: {ExceptionType}, HttpStatusCode: {StatusCode}")]
    private static partial void LogCosmosHttpStatusFailure(ILogger logger, string operation, string exceptionType, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "COSMOS TRANSIENT: Operation: {Operation}, ExceptionType: {ExceptionType}, HttpRequestError: {HttpRequestError}")]
    private static partial void LogCosmosHttpTransportFailure(ILogger logger, string operation, string exceptionType, HttpRequestError httpRequestError);

    [LoggerMessage(Level = LogLevel.Warning, Message = "COSMOS TRANSIENT: Operation: {Operation}, HttpStatusCode: {StatusCode}, RetryAfter: {RetryAfter}")]
    private static partial void LogCosmosTransientOperation(ILogger logger, string operation, int statusCode, TimeSpan? retryAfter);
}
