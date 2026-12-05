#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Azure.Messaging.ServiceBus;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.CloudEvents;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

/// <summary>
/// The allow-list of an external ingress receiver. A receiver on a topic outside the platform's
/// provisioned rules runs the endpoint's whole pipeline, so before the guard a sender on that
/// topic could run any registered handler by naming its event type, and issue resubmit or skip
/// commands by claiming to be the Manager.
/// </summary>
[TestClass]
public class ExternalIngressGuardTests
{
    private const string AllowedEventType = "PartnerLeadSubmitted";

    [TestMethod]
    public void A_native_event_of_an_allowed_type_is_accepted()
    {
        Assert.IsNull(Guard().Evaluate(Args(NativeEvent())));
    }

    [TestMethod]
    public void A_CloudEvent_of_an_allowed_type_is_accepted()
    {
        Assert.IsNull(Guard(new CloudEventReadOptions()).Evaluate(Args(PartnerCloudEvent())));
    }

    [TestMethod]
    public void A_CloudEvent_typed_as_another_registered_handler_is_refused()
    {
        // The attack from the review: the partner may send PartnerLeadSubmitted, and names the
        // ERP delete event instead. The default mapping takes the last segment of `type`.
        var rejection = Guard(new CloudEventReadOptions())
            .Evaluate(Args(PartnerCloudEvent(type: "x.ErpCustomerDeleted")));

        StringAssert.Contains(rejection, "'ErpCustomerDeleted' is not accepted", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_native_event_of_another_type_is_refused()
    {
        var rejection = Guard().Evaluate(Args(NativeEvent(eventTypeId: "ErpCustomerDeleted")));

        StringAssert.Contains(rejection, "'ErpCustomerDeleted' is not accepted", StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_event_type_is_compared_case_sensitively()
    {
        Assert.IsNotNull(Guard().Evaluate(Args(NativeEvent(eventTypeId: "partnerleadsubmitted"))));
    }

    [TestMethod]
    [DataRow(MessageType.ResubmissionRequest)]
    [DataRow(MessageType.SkipRequest)]
    [DataRow(MessageType.RetryRequest)]
    [DataRow(MessageType.ContinuationRequest)]
    [DataRow(MessageType.HandoffCompletedRequest)]
    [DataRow(MessageType.HandoffFailedRequest)]
    [DataRow(MessageType.ErrorResponse)]
    public void A_message_claiming_to_be_a_Manager_command_or_a_response_is_refused(MessageType messageType)
    {
        var properties = NativeEvent();
        properties["MessageType"] = messageType.ToString();
        properties["From"] = "Manager";

        var rejection = Guard().Evaluate(Args(properties));

        StringAssert.Contains(rejection, $"its message type is '{messageType}'", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_CloudEvent_that_also_sets_a_native_command_type_is_refused()
    {
        // A raw application property wins over the value derived from the CloudEvent.
        var properties = PartnerCloudEvent();
        properties["MessageType"] = MessageType.SkipRequest.ToString();
        properties["From"] = "Manager";

        Assert.IsNotNull(Guard(new CloudEventReadOptions()).Evaluate(Args(properties)));
    }

    [TestMethod]
    [DataRow("Manager")]
    [DataRow("manager")]
    [DataRow("Resolver")]
    public void An_event_claiming_a_platform_identity_as_sender_is_refused(string sender)
    {
        var properties = NativeEvent();
        properties["From"] = sender;

        StringAssert.Contains(Guard().Evaluate(Args(properties)), "claims the platform identity", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_CloudEvent_whose_source_is_a_platform_identity_is_refused()
    {
        var rejection = Guard(new CloudEventReadOptions())
            .Evaluate(Args(PartnerCloudEvent(source: "Manager")));

        StringAssert.Contains(rejection, "claims the platform identity", StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_event_naming_an_ordinary_sender_is_accepted()
    {
        var properties = NativeEvent();
        properties["From"] = "PartnerPortal";

        Assert.IsNull(Guard().Evaluate(Args(properties)));
    }

    [TestMethod]
    [DataRow(-2147483648)]
    [DataRow(-1)]
    [DataRow(1)]
    public void An_event_that_sets_a_retry_count_is_refused(int retryCount)
    {
        // A negative count never reaches MaxRetries, so the consumer would retry without end.
        var properties = NativeEvent();
        properties["RetryCount"] = retryCount;

        StringAssert.Contains(Guard().Evaluate(Args(properties)), "RetryCount", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(" 0")]
    [DataRow("-0")]
    [DataRow("00")]
    public void A_retry_count_that_is_not_exactly_zero_is_refused(string retryCount)
    {
        var properties = NativeEvent();
        properties["RetryCount"] = retryCount;

        Assert.IsNotNull(Guard().Evaluate(Args(properties)));
    }

    [TestMethod]
    public void A_zero_retry_count_is_accepted_as_a_number_or_as_text()
    {
        var asText = NativeEvent();
        asText["RetryCount"] = "0";
        var asLong = NativeEvent();
        asLong["RetryCount"] = 0L;

        Assert.IsNull(Guard().Evaluate(Args(asText)));
        Assert.IsNull(Guard().Evaluate(Args(asLong)));
    }

    [TestMethod]
    [DataRow("DeferralSequence")]
    [DataRow("OriginalSessionId")]
    [DataRow("InboxMessageId")]
    [DataRow("NimBusSource")]
    [DataRow("DeadLetterReason")]
    [DataRow("HandoffReason")]
    [DataRow("RetryLimit")]
    [DataRow("ThrottleRetryCount")]
    public void An_event_that_sets_redelivery_or_operator_state_is_refused(string property)
    {
        var properties = NativeEvent();
        properties[property] = "1";

        StringAssert.Contains(Guard().Evaluate(Args(properties)), $"control property '{property}'", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Every_NimBus_property_is_refused_unless_a_published_event_carries_it()
    {
        // Guards the rule for properties added to the enum later: refused until allowed here.
        var carriedByAnEvent = new HashSet<string>(StringComparer.Ordinal)
        {
            "To", "MessageType", "EventId", "EventTypeId", "OriginatingMessageId",
            "ParentMessageId", "OriginatingFrom", "RoutingKey", "From", "RetryCount",
        };

        foreach (var property in Enum.GetNames<UserPropertyName>().Where(name => !carriedByAnEvent.Contains(name)))
        {
            var properties = NativeEvent();
            properties[property] = "x";

            Assert.IsNotNull(Guard().Evaluate(Args(properties)), $"{property} must be refused");
        }
    }

    [TestMethod]
    public void A_control_property_with_a_null_value_counts_as_absent()
    {
        // The pipeline reads a null-valued property as absent, so it changes nothing there either.
        var properties = NativeEvent();
        properties["DeferralSequence"] = null!;

        Assert.IsNull(Guard().Evaluate(Args(properties)));
    }

    [TestMethod]
    public void A_message_with_no_message_type_is_refused()
    {
        var properties = NativeEvent();
        properties.Remove("MessageType");

        StringAssert.Contains(Guard().Evaluate(Args(properties)), "cannot be read as an event", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_CloudEvent_is_refused_when_the_subscriber_does_not_consume_CloudEvents()
    {
        // Without CloudEvents options the pipeline would not read it as an event either.
        Assert.IsNotNull(Guard(cloudEvents: null).Evaluate(Args(PartnerCloudEvent())));
    }

    [TestMethod]
    public void A_custom_type_mapping_decides_the_event_type_that_is_checked()
    {
        var cloudEvents = new CloudEventReadOptions { TypeToEventTypeId = type => type.ToUpperInvariant() };
        var guard = new ExternalIngressGuard(new ExternalIngressOptions().Allow("LEAD"), cloudEvents);

        Assert.IsNull(guard.Evaluate(Args(PartnerCloudEvent(type: "lead"))));
        Assert.IsNotNull(guard.Evaluate(Args(PartnerCloudEvent(type: "com.partnerportal.crm.PartnerLeadSubmitted"))));
    }

    [TestMethod]
    public void A_long_event_type_is_shortened_in_the_reason()
    {
        var rejection = Guard().Evaluate(Args(NativeEvent(eventTypeId: new string('A', 5000))));

        Assert.IsNotNull(rejection);
        Assert.IsTrue(rejection.Length < 300, $"Reason was {rejection.Length} characters");
    }

    [TestMethod]
    public void Allow_by_type_uses_the_unqualified_class_name()
    {
        var options = new ExternalIngressOptions().Allow<PartnerLeadSubmitted>();

        CollectionAssert.AreEqual(new[] { "PartnerLeadSubmitted" }, options.AllowedEventTypes.ToArray());
    }

    [TestMethod]
    public void An_empty_allow_list_is_rejected()
    {
        Assert.ThrowsExactly<ArgumentException>(
            () => new ExternalIngressGuard(new ExternalIngressOptions(), cloudEventReadOptions: null));
    }

    [TestMethod]
    public void A_blank_event_type_id_is_rejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new ExternalIngressOptions().Allow(" "));
    }

    private static ExternalIngressGuard Guard(CloudEventReadOptions? cloudEvents = null) =>
        new(new ExternalIngressOptions().Allow(AllowedEventType), cloudEvents);

    internal static ProcessSessionMessageEventArgs Args(
        IDictionary<string, object> properties,
        ServiceBusSessionReceiver? receiver = null) =>
        new(
            ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: BinaryData.FromString("{}"),
                messageId: "message-1",
                sessionId: "session-1",
                properties: properties),
            receiver!,
            CancellationToken.None);

    internal static Dictionary<string, object> NativeEvent(string eventTypeId = AllowedEventType) => new()
    {
        ["To"] = "CrmEndpoint",
        ["MessageType"] = MessageType.EventRequest.ToString(),
        ["EventId"] = "event-1",
        ["OriginatingMessageId"] = "self",
        ["ParentMessageId"] = "self",
        ["RetryCount"] = 0,
        ["OriginatingFrom"] = "self",
        ["EventTypeId"] = eventTypeId,
    };

    internal static Dictionary<string, object> PartnerCloudEvent(
        string type = "com.partnerportal.crm.PartnerLeadSubmitted",
        string source = "urn:partnerportal") => new()
    {
        ["ce-specversion"] = "1.0",
        ["ce-id"] = "cloudevent-1",
        ["ce-source"] = source,
        ["ce-type"] = type,
    };

    private sealed class PartnerLeadSubmitted : Event
    {
    }
}
