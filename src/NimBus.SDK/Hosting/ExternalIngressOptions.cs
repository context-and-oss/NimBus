using NimBus.Core.Events;
using System;
using System.Collections.Generic;

namespace NimBus.SDK.Hosting;

/// <summary>
/// Restricts a receiver that reads a topic or subscription senders outside the platform can
/// write to, such as a partner ingress topic. Set on
/// <see cref="NimBusReceiverOptions.ExternalIngress"/>.
/// </summary>
/// <remarks>
/// <para>A receiver hands every message to the endpoint's subscriber pipeline, and that pipeline
/// trusts the application properties on the message: the event type picks the handler, the message
/// type selects operator commands such as resubmit and skip, and the retry and deferral properties
/// steer redelivery. On the endpoint's own subscription the provisioned rules decide what arrives.
/// A subscription on another topic has no such rules, so its senders decide.</para>
/// <para>With these options the receiver accepts a message only when all of the following hold,
/// and dead-letters it otherwise with the reason <c>ExternalIngressRejected</c>, before any
/// handler, pipeline behavior or session state is touched:</para>
/// <list type="bullet">
/// <item><description>it is an event: a CloudEvent, or a native message whose <c>MessageType</c>
/// is <c>EventRequest</c>;</description></item>
/// <item><description>its event type, as the pipeline resolves it, is in
/// <see cref="AllowedEventTypes"/>;</description></item>
/// <item><description>it carries no redelivery or operator state: <c>RetryCount</c> is absent or
/// zero, and no other NimBus control property is set;</description></item>
/// <item><description>it does not claim to come from the Manager or the Resolver.</description></item>
/// </list>
/// </remarks>
public sealed class ExternalIngressOptions
{
    /// <summary>
    /// The event type ids this receiver accepts, compared case-sensitively against the event type
    /// the pipeline dispatches on: the <c>EventTypeId</c> application property of a native message,
    /// or the mapped CloudEvents <c>type</c>. At least one is required.
    /// </summary>
    public ISet<string> AllowedEventTypes { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Accepts the event type <typeparamref name="TEvent"/> under its default event type id, the
    /// unqualified class name.
    /// </summary>
    /// <typeparam name="TEvent">The event type to accept.</typeparam>
    /// <returns>These options, for chaining.</returns>
    public ExternalIngressOptions Allow<TEvent>()
        where TEvent : IEvent
    {
        AllowedEventTypes.Add(new EventType(typeof(TEvent)).Id);
        return this;
    }

    /// <summary>
    /// Accepts the event type with the given id. Use this for handlers registered under an
    /// explicit event type id.
    /// </summary>
    /// <param name="eventTypeId">The event type id to accept.</param>
    /// <returns>These options, for chaining.</returns>
    public ExternalIngressOptions Allow(string eventTypeId)
    {
        if (string.IsNullOrWhiteSpace(eventTypeId))
            throw new ArgumentException("Event type id must not be null or empty.", nameof(eventTypeId));

        AllowedEventTypes.Add(eventTypeId);
        return this;
    }

    internal void Validate()
    {
        if (AllowedEventTypes.Count == 0)
        {
            throw new ArgumentException(
                "ExternalIngress.AllowedEventTypes must name at least one event type; a receiver that accepts none would dead-letter every message.");
        }

        foreach (var eventTypeId in AllowedEventTypes)
        {
            if (string.IsNullOrWhiteSpace(eventTypeId))
                throw new ArgumentException("ExternalIngress.AllowedEventTypes must not contain a null or empty event type id.");
        }
    }
}
