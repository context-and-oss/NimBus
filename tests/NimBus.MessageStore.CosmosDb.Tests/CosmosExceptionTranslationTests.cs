#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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
                () => Task.FromException<int>(CreateCosmosException((HttpStatusCode)statusCode))));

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
                () => Task.FromException(CreateCosmosException((HttpStatusCode)statusCode))));
    }

    [TestMethod]
    public async Task Throttling_is_still_a_request_limit()
    {
        await Assert.ThrowsExactlyAsync<RequestLimitException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(CreateCosmosException(HttpStatusCode.TooManyRequests))));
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
                () => Task.FromException<int>(new AuthenticationFailedException(Secret)))));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException(new CredentialUnavailableException(Secret)))));
    }

    [TestMethod]
    public async Task TranslateAsync_translates_authentication_failure()
    {
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException<int>(new AuthenticationFailedException(Secret)))));
        AssertSanitized(await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateAsync(
                () => Task.FromException(new AuthenticationFailedException(Secret)))));
    }

    [TestMethod]
    public async Task Credential_rejection_is_logged_once_with_its_status_code_only()
    {
        var logger = new CapturingLogger();

        await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(
            () => CosmosExceptionTranslation.TranslateTransientAsync(
                () => Task.FromException<int>(CreateCosmosException(HttpStatusCode.Forbidden, Secret)), logger));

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
                () => Task.FromException(new AuthenticationFailedException(Secret)), logger: logger));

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
                () => Task.FromException<int>(CreateCosmosException(HttpStatusCode.BadRequest, Secret)), logger));

        Assert.AreEqual(0, logger.Entries.Count);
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
