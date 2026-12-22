#pragma warning disable CA1707, CA2007
using System;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Core.Messages;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// NimBus 5.x writes a <c>DeferredSequenceNumbers</c> member into every session state it stores:
/// usually an empty list, and the sequence numbers of messages parked with the Service Bus defer
/// API where a session still has any. Subscribers upgrade at their own pace, so that state must
/// keep reading, survive a rewrite, count, and be accepted as an operator's edit.
/// </summary>
[TestClass]
public class SessionStateLegacyDeferralTests
{
    private const string Member = "DeferredSequenceNumbers";

    [TestMethod]
    public void FromBinaryData_CountsTheLegacySequenceNumbers()
    {
        var state = Read("[101,102]");

        Assert.AreEqual("evt-1", state.BlockedByEventId);
        Assert.IsTrue(state.HasDeferredMessages());

        state.ClearBlock();
        Assert.IsFalse(state.IsEmpty(), "The legacy sequence numbers alone keep the state from being empty.");
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("null")]
    public void FromBinaryData_WithoutLegacySequenceNumbers_HasNothingDeferred(string sequenceNumbers)
    {
        var state = Read(sequenceNumbers);

        Assert.AreEqual("evt-1", state.BlockedByEventId);
        Assert.IsFalse(state.HasDeferredMessages());

        state.ClearBlock();
        Assert.IsTrue(state.IsEmpty());
        Assert.AreEqual(0, state.ToBinaryData().ToMemory().Length);
    }

    [TestMethod]
    public void FromBinaryData_StateWithoutTheMember_ReadsAsAnEmptyList()
    {
        var state = SessionState.FromBinaryData(BinaryData.FromString("{\"BlockedByEventId\":\"evt-1\"}"));

        Assert.IsFalse(state.HasDeferredMessages());
        AssertSequenceNumbers("[]", state.ToBinaryData());
    }

    [TestMethod]
    public void ToBinaryData_KeepsTheLegacySequenceNumbers()
    {
        var state = Read("[101,102]");
        state.ClearBlock();
        state.DeferredCount = 1;

        var written = state.ToBinaryData();

        AssertSequenceNumbers("[101,102]", written);
        Assert.IsTrue(SessionState.FromBinaryData(written).HasDeferredMessages());
    }

    [TestMethod]
    public void ToBinaryData_WritesTheMemberA5xSubscriberReads()
    {
        AssertSequenceNumbers("[]", new SessionState { BlockedByEventId = "evt-1" }.ToBinaryData());
    }

    // 2^53 + 1 is the first integer a double cannot hold, so a detour through one changes the digits.
    [TestMethod]
    public void ToBinaryData_KeepsTheDigitsOfASequenceNumberAbove2To53()
    {
        AssertSequenceNumbers("[101,9007199254740993]", Read("[101,9007199254740993]").ToBinaryData());
    }

    // Both literals are the output of the 5.x SessionState.ToBinaryData.
    [TestMethod]
    [DataRow("{\"DeferredSequenceNumbers\":[],\"BlockedByEventId\":\"evt-1\",\"BlockedByMessageId\":\"msg-1\"," +
        "\"DeferredCount\":0,\"NextDeferralSequence\":0,\"ReplayedThroughSequence\":null," +
        "\"DrainRequestedForSequence\":null,\"DrainRequestedAtUtc\":null}")]
    [DataRow("{\"DeferredSequenceNumbers\":[101,102],\"BlockedByEventId\":\"evt-1\",\"BlockedByMessageId\":\"msg-1\"," +
        "\"DeferredCount\":2,\"NextDeferralSequence\":5,\"ReplayedThroughSequence\":2," +
        "\"DrainRequestedForSequence\":3,\"DrainRequestedAtUtc\":\"2026-12-22T14:05:06.1234567Z\"}")]
    public void ToBinaryData_StateStoredBy5x_ComesBackByteForByte(string stored)
    {
        var bytes = Encoding.UTF8.GetBytes(stored);

        var written = SessionState.FromBinaryData(new BinaryData(bytes)).ToBinaryData();

        CollectionAssert.AreEqual(bytes, written.ToArray(), written.ToString());
    }

    [TestMethod]
    public void ClearForReprocess_DropsTheLegacySequenceNumbers()
    {
        var state = Read("[101,102]");

        state.ClearForReprocess();

        Assert.IsFalse(state.HasDeferredMessages());
        Assert.IsTrue(state.IsEmpty());
    }

    [TestMethod]
    [DataRow("[101,102]", "[101,102]", true)]
    [DataRow("[]", "[]", false)]
    [DataRow("null", "[]", false)]
    public void TryParseJson_AcceptsTheLegacyMember(string sequenceNumbers, string written, bool hasDeferred)
    {
        Assert.IsTrue(SessionState.TryParseJson(StoredBy5x(sequenceNumbers), out var state, out var errors), string.Join("; ", errors));

        Assert.AreEqual("evt-1", state!.BlockedByEventId);
        Assert.AreEqual(hasDeferred, state.HasDeferredMessages());
        AssertSequenceNumbers(written, state.ToBinaryData());
    }

    [TestMethod]
    public void TryParseJson_RejectsALegacyMemberThatIsNotAListOfNumbers()
    {
        Assert.IsFalse(SessionState.TryParseJson(StoredBy5x("\"many\""), out _, out var errors));

        StringAssert.Contains(string.Join("; ", errors), Member, StringComparison.Ordinal);
    }

    // The JSON a 5.x subscriber stores for a session blocked by evt-1.
    private static string StoredBy5x(string sequenceNumbers) =>
        "{\"" + Member + "\":" + sequenceNumbers + ",\"BlockedByEventId\":\"evt-1\",\"BlockedByMessageId\":null," +
        "\"DeferredCount\":0,\"NextDeferralSequence\":0,\"ReplayedThroughSequence\":null," +
        "\"DrainRequestedForSequence\":null,\"DrainRequestedAtUtc\":null}";

    private static SessionState Read(string sequenceNumbers) =>
        SessionState.FromBinaryData(BinaryData.FromString(StoredBy5x(sequenceNumbers)));

    private static void AssertSequenceNumbers(string expected, BinaryData written) =>
        Assert.AreEqual(expected, JObject.Parse(written.ToString())[Member]?.ToString(Newtonsoft.Json.Formatting.None));
}
