#pragma warning disable CA1707, CA2007
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Resolver;

namespace NimBus.Resolver.Tests;

[TestClass]
public class HttpEndpointStateChangeNotifierTests
{
    private static readonly Uri WebAppBase = new("http://webapp.local/");

    [TestMethod]
    public async Task Notify_PostsToStorageHookRoute_WithEscapedEndpointId()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        await notifier.NotifyEndpointStateChangedAsync("Crm Endpoint");

        Assert.AreEqual(HttpMethod.Post, handler.Method);
        // AbsoluteUri preserves the wire-form escaping (ToString() decodes it for display).
        Assert.AreEqual(
            "http://webapp.local/api/v1/storagehook/cosmos/Crm%20Endpoint",
            handler.RequestUri!.AbsoluteUri);
    }

    [TestMethod]
    public async Task Notify_SendsWebhookKeyHeader_WhenConfigured()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: "s3cret");

        await notifier.NotifyEndpointStateChangedAsync("BillingEndpoint");

        Assert.AreEqual("s3cret", handler.WebhookKey);
    }

    [TestMethod]
    public async Task Notify_OmitsWebhookKeyHeader_WhenNotConfigured()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: "");

        await notifier.NotifyEndpointStateChangedAsync("BillingEndpoint");

        Assert.IsNull(handler.WebhookKey);
    }

    [TestMethod]
    public async Task Notify_SwallowsTransportFailures()
    {
        var handler = new ThrowingHandler();
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        // Must not throw — realtime push is best-effort.
        await notifier.NotifyEndpointStateChangedAsync("BillingEndpoint");
    }

    [TestMethod]
    public async Task Notify_DoesNotPost_ForEmptyEndpointId()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        await notifier.NotifyEndpointStateChangedAsync("");

        Assert.IsFalse(handler.Sent, "No request should be sent for an empty endpoint id.");
    }

    [TestMethod]
    public async Task NotifyHeartbeat_PostsToHeartbeatRoute_WithEscapedEndpointId()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: "s3cret");

        await notifier.NotifyHeartbeatChangedAsync("Crm Endpoint");

        Assert.AreEqual(HttpMethod.Post, handler.Method);
        Assert.AreEqual(
            "http://webapp.local/api/v1/storagehook/heartbeat/Crm%20Endpoint",
            handler.RequestUri!.AbsoluteUri);
        Assert.AreEqual("s3cret", handler.WebhookKey);
    }

    [TestMethod]
    public async Task NotifyServiceHealth_PostsToServiceHealthRoute()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: "s3cret");

        await notifier.NotifyServiceHealthChangedAsync("Resolver");

        Assert.AreEqual(HttpMethod.Post, handler.Method);
        Assert.AreEqual(
            "http://webapp.local/api/v1/storagehook/servicehealth/Resolver",
            handler.RequestUri!.AbsoluteUri);
        Assert.AreEqual("s3cret", handler.WebhookKey);
    }

    [TestMethod]
    public async Task NotifyHeartbeatAndServiceHealth_SwallowTransportFailures()
    {
        var handler = new ThrowingHandler();
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        // Must not throw — the heartbeat push is best-effort, and a failed push must
        // never stop the Resolver from settling the message it just recorded.
        await notifier.NotifyHeartbeatChangedAsync("BillingEndpoint");
        await notifier.NotifyServiceHealthChangedAsync("Resolver");
    }

    [TestMethod]
    public async Task NotifyHeartbeatAndServiceHealth_DoNotPost_ForEmptyIds()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        await notifier.NotifyHeartbeatChangedAsync("");
        await notifier.NotifyServiceHealthChangedAsync("");

        Assert.IsFalse(handler.Sent, "No request should be sent for an empty id.");
    }

    [TestMethod]
    public async Task Notify_NonSuccessStatus_IsSwallowed()
    {
        // A 401/500 from the WebApp is logged, never thrown: the pages reconcile via polling.
        var handler = new CapturingHandler(HttpStatusCode.InternalServerError);
        using var client = new HttpClient(handler) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        await notifier.NotifyEndpointStateChangedAsync("BillingEndpoint");

        Assert.IsTrue(handler.Sent);
    }

    [TestMethod]
    public async Task Notify_CallerCancellation_Propagates()
    {
        // Host shutdown must reach the Resolver, which leaves the message unsettled.
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var client = new HttpClient(new CancellingHandler()) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => notifier.NotifyEndpointStateChangedAsync("BillingEndpoint", cancellation.Token));
    }

    [TestMethod]
    public async Task Notify_ClientTimeout_IsSwallowed()
    {
        // HttpClient.Timeout surfaces as a TaskCanceledException the caller did not ask for.
        using var client = new HttpClient(new CancellingHandler()) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        await notifier.NotifyEndpointStateChangedAsync("BillingEndpoint");
    }

    [TestMethod]
    public void Dispose_DisposesTheOwnedHttpClient()
    {
        var client = new HttpClient(new CapturingHandler(HttpStatusCode.OK)) { BaseAddress = WebAppBase };
        var notifier = new HttpEndpointStateChangeNotifier(client, webhookKey: null);

        notifier.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => client.CancelPendingRequests());
    }

    private sealed class CancellingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new TaskCanceledException("timed out");
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;

        public CapturingHandler(HttpStatusCode status) => _status = status;

        public bool Sent { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? WebhookKey { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = true;
            Method = request.Method;
            RequestUri = request.RequestUri;
            WebhookKey = request.Headers.TryGetValues("X-Webhook-Key", out var values)
                ? string.Join(",", values)
                : null;
            return Task.FromResult(new HttpResponseMessage(_status));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("connection refused");
    }
}
