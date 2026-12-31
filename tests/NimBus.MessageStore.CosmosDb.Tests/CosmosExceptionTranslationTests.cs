#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore.CosmosDb.Tests;

[TestClass]
public sealed class CosmosExceptionTranslationTests
{
    private const string Secret = "server=secret-host;password=secret-password";
    private const string FixedMessage = "Cosmos DB message store is temporarily unavailable.";

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(408)]
    [DataRow(410)]
    [DataRow(429)]
    [DataRow(449)]
    [DataRow(500)]
    [DataRow(502)]
    [DataRow(503)]
    [DataRow(504)]
    public void IsTransient_classifies_listed_status_codes_as_transient(int statusCode)
    {
        Assert.IsTrue(CosmosExceptionTranslation.IsTransient(CreateCosmosException((HttpStatusCode)statusCode)));
    }

    [TestMethod]
    [DataRow(400)]
    [DataRow(404)]
    [DataRow(409)]
    [DataRow(412)]
    public void IsTransient_does_not_classify_unlisted_status_codes(int statusCode)
    {
        Assert.IsFalse(CosmosExceptionTranslation.IsTransient(CreateCosmosException((HttpStatusCode)statusCode)));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task Credential_rejections_surface_as_storage_transient_not_request_limit(int statusCode)
    {
        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(CreateCosmosException((HttpStatusCode)statusCode)),
                CancellationToken.None));

        Assert.AreEqual(FixedMessage, exception.Message);
        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task TranslateAsync_translates_credential_rejections(int statusCode)
    {
        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException(CreateCosmosException((HttpStatusCode)statusCode)),
                CancellationToken.None));
    }

    [TestMethod]
    public async Task Throttling_is_still_a_request_limit()
    {
        await Assert.ThrowsExactlyAsync<RequestLimitException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(CreateCosmosException(HttpStatusCode.TooManyRequests)),
                CancellationToken.None));
    }

    [TestMethod]
    public void TranslateTransient_translates_authentication_failure()
    {
        var exception = Assert.ThrowsExactly<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransient<int>(
                () => throw new AuthenticationFailedException(Secret)));

        AssertSanitized(exception);
    }

    [TestMethod]
    public async Task TranslateTransientAsync_translates_authentication_failure()
    {
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(new AuthenticationFailedException(Secret)),
                CancellationToken.None)));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException(new CredentialUnavailableException(Secret)),
                CancellationToken.None)));
    }

    [TestMethod]
    public async Task TranslateAsync_translates_authentication_failure()
    {
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new AuthenticationFailedException(Secret)),
                CancellationToken.None)));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException(new AuthenticationFailedException(Secret)),
                CancellationToken.None)));
    }

    [TestMethod]
    public async Task Credential_rejection_is_logged_once_with_its_status_code_only()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(CreateCosmosException(HttpStatusCode.Forbidden, Secret)),
                CancellationToken.None,
                logger));

        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, 403)), "The entry should carry the HTTP status code.");
        AssertNoSecret(entry);
    }

    [TestMethod]
    public async Task Authentication_failure_is_logged_once_with_its_type_name_only()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException(new AuthenticationFailedException(Secret)),
                CancellationToken.None,
                logger: logger));

        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsTrue(entry.Message.Contains(nameof(AuthenticationFailedException), StringComparison.Ordinal));
        AssertNoSecret(entry);
    }

    [TestMethod]
    public async Task Untranslated_failure_is_not_logged()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<CosmosException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(CreateCosmosException(HttpStatusCode.BadRequest, Secret)),
                CancellationToken.None,
                logger));

        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    [DataRow(HttpRequestError.Unknown)]
    [DataRow(HttpRequestError.NameResolutionError)]
    [DataRow(HttpRequestError.ConnectionError)]
    [DataRow(HttpRequestError.SecureConnectionError)]
    [DataRow(HttpRequestError.ResponseEnded)]
    public async Task TranslateTransientAsync_translates_http_request_exception_transport_failure(HttpRequestError error)
    {
        var logger = new CapturingLogger();
        var ex = new HttpRequestException(error, Secret, inner: null, statusCode: null);

        var translated = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(ex),
                CancellationToken.None,
                logger));

        AssertSanitized(translated);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        AssertNoSecret(entry);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(408)]
    [DataRow(410)]
    [DataRow(429)]
    [DataRow(449)]
    [DataRow(500)]
    [DataRow(502)]
    [DataRow(503)]
    [DataRow(504)]
    public void IsTransient_classifies_transient_http_request_status_codes(int statusCode)
    {
        var ex = new HttpRequestException(Secret, inner: null, statusCode: (HttpStatusCode)statusCode);
        Assert.IsTrue(CosmosExceptionTranslation.IsTransient(ex));
    }

    [TestMethod]
    [DataRow(400)]
    [DataRow(404)]
    [DataRow(405)]
    [DataRow(409)]
    [DataRow(412)]
    [DataRow(413)]
    [DataRow(415)]
    [DataRow(422)]
    public async Task TranslateTransientAsync_does_not_translate_non_transient_http_status_codes(int statusCode)
    {
        var logger = new CapturingLogger();
        var ex = new HttpRequestException(Secret, inner: null, statusCode: (HttpStatusCode)statusCode);

        var thrown = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(ex),
                CancellationToken.None,
                logger));

        Assert.AreSame(ex, thrown);
        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ProxyAuthenticationRequired)]
    [DataRow(HttpStatusCode.BadRequest)]
    [DataRow(HttpStatusCode.Forbidden)]
    public async Task TranslateTransientAsync_translates_proxy_tunnel_error_regardless_of_http_status(HttpStatusCode statusCode)
    {
        var logger = new CapturingLogger();
        var ex = new HttpRequestException(HttpRequestError.ProxyTunnelError, Secret, inner: null, statusCode: statusCode);

        var translated = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(ex),
                CancellationToken.None,
                logger));

        AssertSanitized(translated);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        AssertNoSecret(entry);
    }

    [TestMethod]
    [DataRow(HttpRequestError.ConfigurationLimitExceeded)]
    [DataRow(HttpRequestError.ExtendedConnectNotSupported)]
    [DataRow(HttpRequestError.VersionNegotiationError)]
    public async Task TranslateTransientAsync_does_not_translate_client_limit_http_errors(HttpRequestError error)
    {
        var logger = new CapturingLogger();
        var ex = new HttpRequestException(error, Secret, inner: null, statusCode: null);

        var thrown = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(ex),
                CancellationToken.None,
                logger));

        Assert.AreSame(ex, thrown);
        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    public async Task TranslateTransientAsync_translates_client_timeout_and_non_caller_cancellation()
    {
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(new TimeoutException(Secret)),
                CancellationToken.None)));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(new TaskCanceledException(Secret)),
                CancellationToken.None)));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException(new TaskCanceledException(Secret)),
                CancellationToken.None)));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new TaskCanceledException(Secret)),
                CancellationToken.None)));
    }

    [TestMethod]
    public async Task TranslateTransientAsync_and_TranslateAsync_preserve_caller_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(new TaskCanceledException(Secret, null, cts.Token)),
                cts.Token,
                logger));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException(new OperationCanceledException(cts.Token)),
                cts.Token,
                logger));
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new TaskCanceledException(Secret, null, cts.Token)),
                cts.Token,
                logger: logger));

        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    public async Task Wrap_iterator_translates_non_caller_cancellation_and_preserves_caller_cancellation()
    {
        var logger = new CapturingLogger();
        using var nonCallerIterator = CosmosExceptionTranslation.Wrap(
            new ThrowingFeedIterator<int>(() => new TaskCanceledException(Secret)),
            logger);
        var translated = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => nonCallerIterator.ReadNextAsync(CancellationToken.None));
        AssertSanitized(translated);
        Assert.AreEqual(1, logger.Entries.Count);
        AssertNoSecret(logger.Entries[0]);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var callerIterator = CosmosExceptionTranslation.Wrap(
            new ThrowingFeedIterator<int>(() => new OperationCanceledException(cts.Token)),
            logger);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => callerIterator.ReadNextAsync(cts.Token));
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task AggregateException_translates_only_when_non_empty_and_every_inner_is_transient()
    {
        var logger = new CapturingLogger();
        var allTransient = new AggregateException(
            Secret,
            new HttpRequestException(HttpRequestError.ConnectionError, Secret, inner: null, statusCode: null),
            new AggregateException(Secret, new TimeoutException(Secret)));

        var translated = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(allTransient),
                CancellationToken.None,
                logger));

        AssertSanitized(translated);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        AssertNoSecret(entry);

        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException(new AggregateException(Secret, new TaskCanceledException(Secret))),
                CancellationToken.None)));

        var empty = new AggregateException(Secret);
        var thrownEmpty = await Assert.ThrowsExactlyAsync<AggregateException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(empty),
                CancellationToken.None,
                logger));
        Assert.AreSame(empty, thrownEmpty);

        var mixed = new AggregateException(
            Secret,
            new HttpRequestException(HttpRequestError.ConnectionError, Secret, inner: null, statusCode: null),
            CreateCosmosException(HttpStatusCode.BadRequest, Secret));
        var thrownMixed = await Assert.ThrowsExactlyAsync<AggregateException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(mixed),
                CancellationToken.None,
                logger));
        Assert.AreSame(mixed, thrownMixed);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var innerCancel = new TaskCanceledException(Secret, null, cts.Token);
        var callerCancelled = new AggregateException(Secret, innerCancel);
        var thrownCancel = await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(callerCancelled),
                cts.Token,
                logger));
        Assert.AreSame(innerCancel, thrownCancel);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task StoreMessage_gateway_refused_port_translates_to_storage_provider_transient()
    {
        using var cosmosClient = CreateUnreachableGatewayClient("https://127.0.0.1:1");
        var store = new CosmosDbClient(cosmosClient);

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => store.StoreMessage(CreateMessageEntity()));

        AssertSanitized(exception);
        Assert.IsFalse(exception.ToString().Contains("127.0.0.1", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task StoreMessage_gateway_unknown_host_translates_to_storage_provider_transient()
    {
        var logger = new CapturingLogger();
        var dnsFailure = new HttpRequestException(
            HttpRequestError.NameResolutionError,
            "No such host is known (nimbus-unreachable.invalid:443)",
            new SocketException((int)SocketError.HostNotFound),
            statusCode: null);

        var exception = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(dnsFailure),
                CancellationToken.None,
                logger));

        AssertSanitized(exception);
        Assert.IsFalse(exception.ToString().Contains("nimbus-unreachable.invalid", StringComparison.Ordinal));
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsFalse(entry.Message.Contains("nimbus-unreachable.invalid", StringComparison.Ordinal));
    }

    private static CosmosClient CreateUnreachableGatewayClient(string endpoint) => new(
        endpoint,
        Convert.ToBase64String(new byte[64]),
        new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            RequestTimeout = TimeSpan.FromSeconds(3),
            MaxRetryAttemptsOnRateLimitedRequests = 0,
        });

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

    private sealed class ThrowingFeedIterator<T>(Func<Exception> exceptionFactory) : FeedIterator<T>
    {
        public override bool HasMoreResults => true;

        public override Task<FeedResponse<T>> ReadNextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<FeedResponse<T>>(exceptionFactory());
    }

    private static CosmosException CreateCosmosException(HttpStatusCode statusCode, string message = "failure") =>
        new(message, statusCode, 0, "activity-1", 0);

    private static void AssertSanitized(StorageProviderTransientException exception)
    {
        Assert.AreEqual(FixedMessage, exception.Message);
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

    private sealed record CapturedEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyList<KeyValuePair<string, object?>> Values);

    private sealed class CapturingLogger : ILogger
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
}
