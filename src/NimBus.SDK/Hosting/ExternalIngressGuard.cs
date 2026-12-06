using Azure.Messaging.ServiceBus;
using NimBus.Core;
using NimBus.Core.CloudEvents;
using NimBus.Core.Messages;
using NimBus.ServiceBus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NimBus.SDK.Hosting;

/// <summary>
/// Decides whether a message from an external ingress subscription may enter the subscriber
/// pipeline. See <see cref="ExternalIngressOptions"/> for the rules.
/// </summary>
internal sealed class ExternalIngressGuard
{
    /// <summary>The dead-letter reason of a message the guard turned away.</summary>
    public const string DeadLetterReason = "ExternalIngressRejected";

    // Redelivery state the Resolver's ScheduleRedelivery writes. Not part of UserPropertyName.
    private const string ThrottleRetryCountProperty = "ThrottleRetryCount";

    private const int MaxQuotedValueLength = 100;

    // The application properties a freshly published event carries (MessageHelper), which an
    // external sender may therefore set. From and RetryCount are checked by value below.
    private static readonly HashSet<string> EventProperties = new(StringComparer.Ordinal)
    {
        nameof(UserPropertyName.To),
        nameof(UserPropertyName.MessageType),
        nameof(UserPropertyName.EventId),
        nameof(UserPropertyName.EventTypeId),
        nameof(UserPropertyName.OriginatingMessageId),
        nameof(UserPropertyName.ParentMessageId),
        nameof(UserPropertyName.OriginatingFrom),
        nameof(UserPropertyName.RoutingKey),
        nameof(UserPropertyName.From),
        nameof(UserPropertyName.RetryCount),
    };

    // Every other NimBus property is state the platform writes while it redelivers, defers, hands
    // off or tracks a message. Derived from the enum, so a property added later is refused here
    // until someone decides an external sender may set it.
    private static readonly string[] ControlProperties = Enum.GetNames<UserPropertyName>()
        .Where(name => !EventProperties.Contains(name))
        .Append(ThrottleRetryCountProperty)
        .ToArray();

    private readonly HashSet<string> _allowedEventTypes;
    private readonly CloudEventReadOptions? _cloudEventReadOptions;

    public ExternalIngressGuard(ExternalIngressOptions options, CloudEventReadOptions? cloudEventReadOptions)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _allowedEventTypes = new HashSet<string>(options.AllowedEventTypes, StringComparer.Ordinal);
        _cloudEventReadOptions = cloudEventReadOptions;
    }

    /// <summary>
    /// Returns <c>null</c> when the message may enter the pipeline, or the reason it may not.
    /// </summary>
    /// <remarks>
    /// The message is read through a <see cref="MessageContext"/> built the way
    /// <see cref="ServiceBusAdapter"/> builds the pipeline's own, with the subscriber's CloudEvents
    /// options, so the message type, event type and sender checked here are the ones the pipeline
    /// would act on.
    /// </remarks>
    public string? Evaluate(ProcessSessionMessageEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var message = args.Message;

        foreach (var property in ControlProperties)
        {
            if (ReadProperty(message, property) is not null)
                return $"it sets the NimBus control property '{property}'";
        }

        var retryCount = ReadProperty(message, nameof(UserPropertyName.RetryCount));
        if (retryCount is not null && !string.Equals(retryCount, "0", StringComparison.Ordinal))
            return "it sets a RetryCount other than 0";

        var context = new MessageContext(
            new NimBus.ServiceBus.ServiceBusMessage(message),
            new ServiceBusSession(args),
            isDeferred: false,
            _cloudEventReadOptions);

        MessageType messageType;
        string? eventTypeId;
        string? from;
        try
        {
            messageType = context.MessageType;
            eventTypeId = context.EventTypeId;
            from = ReadFrom(context);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An unreadable message type, event type or body: nothing proves it is an allowed event.
            return $"it cannot be read as an event ({exception.GetType().Name})";
        }

        if (messageType != MessageType.EventRequest)
            return $"its message type is '{messageType}'; only events are accepted";

        if (string.IsNullOrEmpty(eventTypeId) || !_allowedEventTypes.Contains(eventTypeId))
            return $"its event type '{Quote(eventTypeId)}' is not accepted on this receiver";

        if (IsPlatformIdentity(from))
            return $"it claims the platform identity '{Quote(from)}' as its sender";

        return null;
    }

    private static string? ReadFrom(MessageContext context)
    {
        try
        {
            return context.From;
        }
        catch (NimBus.Core.Messages.Exceptions.InvalidMessageException)
        {
            // A native event names no sender until a forward rule stamps one; that is fine.
            return null;
        }
    }

    private static bool IsPlatformIdentity(string? identity) =>
        identity is not null
        && (identity.Trim().Equals(Constants.ManagerId, StringComparison.OrdinalIgnoreCase)
            || identity.Trim().Equals(Constants.ResolverId, StringComparison.OrdinalIgnoreCase));

    // The same read ServiceBusMessage.GetUserProperty performs, so a property the pipeline would
    // see as absent (missing, or present with a null value) is absent here too.
    private static string? ReadProperty(ServiceBusReceivedMessage message, string name) =>
        message.ApplicationProperties.TryGetValue(name, out var value) && value is not null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
            : null;

    private static string Quote(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Length <= MaxQuotedValueLength
            ? value
            : string.Concat(value.AsSpan(0, MaxQuotedValueLength), "...");
    }
}
