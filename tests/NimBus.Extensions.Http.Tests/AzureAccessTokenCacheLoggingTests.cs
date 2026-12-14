#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Extensions.Http;

namespace NimBus.Extensions.Http.Tests;

[TestClass]
public sealed class AzureAccessTokenCacheLoggingTests
{
    [TestMethod]
    public async Task GetTokenAsync_LogsDebugOnRefreshWithoutLeakingTokenValue()
    {
        const string secretToken = "eyJ-super-secret-bearer-token";
        var logger = new CapturingLogger<AzureAccessTokenCache>();
        var cache = new AzureAccessTokenCache(
            new StaticCredential(secretToken, DateTimeOffset.UtcNow.AddHours(1)),
            TimeProvider.System,
            logger,
            "https://contoso.crm.dynamics.com/.default");

        var first = await cache.GetTokenAsync();
        var second = await cache.GetTokenAsync();

        Assert.AreEqual(secretToken, first);
        Assert.AreEqual(secretToken, second);
        var debug = logger.Entries.Single(e => e.Level == LogLevel.Debug);
        StringAssert.Contains(debug.Message, "1 scope(s)", StringComparison.Ordinal);
        Assert.IsFalse(debug.Message.Contains(secretToken, StringComparison.Ordinal), "Bearer token value must never be logged.");
    }

    private sealed class StaticCredential(string token, DateTimeOffset expiresOn) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(token, expiresOn);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AccessToken(token, expiresOn));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
