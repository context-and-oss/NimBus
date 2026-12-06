using Azure.Messaging.ServiceBus;
using NimBus.Core.Messages;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.ServiceBus;

/// <summary>
/// Sends request/reply responses as raw session messages matching the
/// <see cref="ReplyConstants"/> wire contract. A reply is sent to the responder's own topic
/// (<see cref="ReplyMessage.ResponderEndpoint"/>, else the endpoint this dispatcher was
/// created for); that topic's <c>{ReplyTo}-reply</c> forwarder, provisioned by
/// <c>nb topology apply</c>, delivers it to the requester. A worker therefore needs Send on
/// its own topic only. Senders are cached per topic and disposed with the dispatcher.
/// </summary>
public sealed class ReplyDispatcher : IReplyDispatcher, IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly string? _responderEndpoint;
    private readonly ConcurrentDictionary<string, ServiceBusSender> _senders = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the dispatcher on an existing <see cref="ServiceBusClient"/>. A reply without a
    /// <see cref="ReplyMessage.ResponderEndpoint"/> is sent directly to the requester's topic,
    /// as before reply forwarding; prefer <see cref="ReplyDispatcher(ServiceBusClient, string?)"/>.
    /// </summary>
    /// <param name="client">The Service Bus client; not disposed by this dispatcher.</param>
    public ReplyDispatcher(ServiceBusClient client)
        : this(client, responderEndpoint: null)
    {
    }

    /// <summary>Creates the dispatcher for a responding endpoint.</summary>
    /// <param name="client">The Service Bus client; not disposed by this dispatcher.</param>
    /// <param name="responderEndpoint">
    /// The endpoint whose topic carries a reply that names no
    /// <see cref="ReplyMessage.ResponderEndpoint"/>; typically the subscriber endpoint.
    /// </param>
    public ReplyDispatcher(ServiceBusClient client, string? responderEndpoint)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _responderEndpoint = string.IsNullOrEmpty(responderEndpoint) ? null : responderEndpoint;
    }

    /// <inheritdoc />
    public async Task SendReplyAsync(ReplyMessage reply, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reply);

        // The responder's own topic; its {ReplyTo}-reply forwarder delivers the reply. The
        // requester's topic is the last resort, kept for callers that name no responder.
        var topicName = !string.IsNullOrEmpty(reply.ResponderEndpoint)
            ? reply.ResponderEndpoint
            : _responderEndpoint ?? reply.ReplyTo;
        var sender = _senders.GetOrAdd(topicName, topic => _client.CreateSender(topic));

        var message = new Azure.Messaging.ServiceBus.ServiceBusMessage(reply.PayloadJson ?? string.Empty)
        {
            SessionId = reply.ReplySessionId,
            CorrelationId = reply.CorrelationId,
            TimeToLive = ReplyConstants.ReplyTimeToLive,
        };

        // The reply's ONLY routable property: matches the responder topic's reply forwarder and
        // then the requester's reply subscription (user.To = '{endpoint}-reply'), and
        // deliberately no other rule on either topic.
        message.ApplicationProperties["To"] = ReplyConstants.ReplySubscriptionName(reply.ReplyTo);
        message.ApplicationProperties[ReplyConstants.ReplyStatusProperty] =
            reply.IsError ? ReplyConstants.StatusError : ReplyConstants.StatusSuccess;
        if (reply.IsError)
        {
            message.ApplicationProperties[ReplyConstants.ErrorTypeProperty] = reply.ErrorType ?? string.Empty;
            message.ApplicationProperties[ReplyConstants.ErrorTextProperty] = reply.ErrorText ?? string.Empty;
        }

        await sender.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var sender in _senders.Values)
        {
            await sender.DisposeAsync().ConfigureAwait(false);
        }

        _senders.Clear();
    }
}
