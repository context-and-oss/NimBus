#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.WebApp.Controllers;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The event details of a dead-lettered message show the broker's reason and description.
/// When the broker gave neither, the mapper fills in a hint that tells the operator what to
/// upgrade, in the product's own terms.
/// </summary>
[TestClass]
public class DeadLetteredErrorContentMappingTests
{
    [TestMethod]
    public void Falls_back_to_the_contracts_package_hint_when_the_broker_gave_no_reason()
    {
        var content = Mapper.MessageErrorContentFromErroryContent(
            new MessageEntity { MessageType = MessageType.EventRequest });

        Assert.AreEqual("Deadlettered Event", content.ErrorText);
        Assert.AreEqual(
            "Mismatching nuget versions. Subscriber does not have the event created from the Publisher",
            content.ExceptionSource);
        Assert.AreEqual(
            "In order to fix this issue: upgrade the event contracts NuGet package to the same version as the Publisher",
            content.ExceptionStackTrace);
    }

    [TestMethod]
    public void Keeps_the_reason_and_description_the_broker_gave()
    {
        var content = Mapper.MessageErrorContentFromErroryContent(new MessageEntity
        {
            MessageType = MessageType.EventRequest,
            DeadLetterReason = "MaxDeliveryCountExceeded",
            DeadLetterErrorDescription = "Message could not be consumed after 10 delivery attempts.",
        });

        Assert.AreEqual("Message could not be consumed after 10 delivery attempts.", content.ExceptionSource);
        Assert.AreEqual("MaxDeliveryCountExceeded", content.ExceptionStackTrace);
    }
}
