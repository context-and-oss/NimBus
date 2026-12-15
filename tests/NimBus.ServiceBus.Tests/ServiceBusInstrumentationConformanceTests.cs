#pragma warning disable CA1707, CA2007
using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using NimBus.OpenTelemetry;
using NimBus.ServiceBusEmulator.Tests;
using NimBus.Testing.Conformance;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// Service Bus concrete subclass of the instrumentation conformance harness. Each publish is a
/// real broker round-trip: the message goes out through the production sender path
/// (<see cref="NimBusOpenTelemetryDecorators.InstrumentSender"/> over <see cref="Sender"/>),
/// is received back from the broker, and the trace context the base class checks is parsed
/// from the received message's <c>traceparent</c> / <c>tracestate</c> application properties,
/// so the suite proves the W3C header survived the broker.
/// The broker is the Service Bus namespace named by the <c>NIMBUS_SERVICEBUS_TEST_CONNECTION</c>
/// connection string when that environment variable is set, and otherwise the local NimBus
/// Service Bus emulator, launched for the publish and stopped afterwards.
/// </summary>
[TestClass]
[TestCategory("Emulator")]
public sealed class ServiceBusInstrumentationConformanceTests : InstrumentationConformanceTests
{
    private const string ConnectionStringEnvVar = "NIMBUS_SERVICEBUS_TEST_CONNECTION";
    private const string SubscriptionName = "conformance";
    private static readonly TimeSpan RoundTripTimeout = TimeSpan.FromSeconds(45);

    protected override string MessagingSystem => Core.Diagnostics.MessagingSystem.ServiceBus;

    protected override async Task<ActivityContext> PublishAsync(IMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var emulator = Environment.GetEnvironmentVariable(ConnectionStringEnvVar) is { Length: > 0 }
            ? null
            : await EmulatorProcess.StartAsync();
        try
        {
            var connectionString = emulator?.ConnectionString
                ?? Environment.GetEnvironmentVariable(ConnectionStringEnvVar)!;
            return await RoundTripAsync(connectionString, message);
        }
        finally
        {
            if (emulator is not null)
                await emulator.DisposeAsync();
        }
    }

    private static async Task<ActivityContext> RoundTripAsync(string connectionString, IMessage message)
    {
        using var timeout = new CancellationTokenSource(RoundTripTimeout);
        var topic = $"conformance-{Guid.NewGuid():N}";
        var admin = new ServiceBusAdministrationClient(connectionString);
        await admin.CreateTopicAsync(topic, timeout.Token);
        try
        {
            // The conformance message carries a session id, so it is read from a session subscription.
            await admin.CreateSubscriptionAsync(
                new CreateSubscriptionOptions(topic, SubscriptionName) { RequiresSession = true },
                timeout.Token);

            await using var client = new ServiceBusClient(connectionString);
            await using (var serviceBusSender = client.CreateSender(topic))
            {
                var sender = NimBusOpenTelemetryDecorators.InstrumentSender(
                    new Sender(serviceBusSender), Core.Diagnostics.MessagingSystem.ServiceBus);
                await sender.Send(message, cancellationToken: timeout.Token);
            }

            await using var receiver = await client.AcceptSessionAsync(
                topic, SubscriptionName, message.SessionId, cancellationToken: timeout.Token);
            var received = await receiver.ReceiveMessageAsync(RoundTripTimeout, timeout.Token)
                ?? throw new AssertFailedException($"The published message was not received back from '{topic}'.");
            await receiver.CompleteMessageAsync(received, timeout.Token);

            Assert.AreEqual(message.MessageId, received.MessageId, "The broker returned a different message.");
            return W3CMessagePropagator.TryParse(
                received.ApplicationProperties.TryGetValue(W3CMessagePropagator.TraceParentHeader, out var traceParent) ? traceParent as string : null,
                received.ApplicationProperties.TryGetValue(W3CMessagePropagator.TraceStateHeader, out var traceState) ? traceState as string : null);
        }
        finally
        {
            await admin.DeleteTopicAsync(topic, CancellationToken.None);
        }
    }
}
