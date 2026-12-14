#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Extensions;
using NimBus.Extensions.Notifications;

namespace NimBus.Extensions.Notifications.Tests;

[TestClass]
public sealed class NotificationLifecycleObserverLoggingTests
{
    [TestMethod]
    public async Task OnMessageFailed_ChannelThrows_LogsWarningWithExceptionAndDoesNotThrow()
    {
        var logger = new CapturingLogger<NotificationLifecycleObserver>();
        var channelFailure = new HttpRequestException("webhook 502");
        var observer = new NotificationLifecycleObserver(
            [new ThrowingChannel(channelFailure)],
            new NotificationOptions { NotifyOnFailure = true },
            router: null,
            logger: logger);

        await observer.OnMessageFailed(
            new MessageLifecycleContext { EventId = "evt-1", EventTypeId = "OrderPlaced", MessageId = "msg-1" },
            new InvalidOperationException("handler error"));

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreSame(channelFailure, warning.Exception);
        StringAssert.Contains(warning.Message, nameof(ThrowingChannel), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task OnMessageFailed_RouterThrows_LogsWarningWithExceptionAndDoesNotThrow()
    {
        var logger = new CapturingLogger<NotificationLifecycleObserver>();
        var routerFailure = new InvalidOperationException("router failed");
        var observer = new NotificationLifecycleObserver(
            [],
            new NotificationOptions { NotifyOnFailure = true },
            router: new ThrowingRouter(routerFailure),
            logger: logger);

        await observer.OnMessageFailed(
            new MessageLifecycleContext { EventId = "evt-2", EventTypeId = "OrderPlaced", MessageId = "msg-2" },
            new InvalidOperationException("handler error"));

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreSame(routerFailure, warning.Exception);
        StringAssert.Contains(warning.Message, "evt-2", StringComparison.Ordinal);
    }

    private sealed class ThrowingChannel(Exception ex) : INotificationChannel
    {
        public Task SendAsync(Notification notification, CancellationToken cancellationToken = default) => throw ex;
    }

    private sealed class ThrowingRouter(Exception ex) : INotificationRouter
    {
        public Task RouteAsync(Notification notification, CancellationToken cancellationToken = default) => throw ex;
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
