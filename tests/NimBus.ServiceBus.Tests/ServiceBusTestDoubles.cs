using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using NimBus.Core.Events;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.ServiceBus.Tests;

internal static class ServiceBusTestDoubles
{
    public static ServiceBusMessageActions CreateMessageActions() =>
        (ServiceBusMessageActions)RuntimeHelpers.GetUninitializedObject(typeof(ServiceBusMessageActions));

    public static ServiceBusSessionMessageActions CreateSessionActions() =>
        (ServiceBusSessionMessageActions)RuntimeHelpers.GetUninitializedObject(typeof(ServiceBusSessionMessageActions));
}

/// <summary>
/// Session actions that support session-state reads and writes (empty state, writes ignored),
/// unlike the uninitialized object from <see cref="ServiceBusTestDoubles.CreateSessionActions"/>.
/// </summary>
internal sealed class StateCapableSessionActions : ServiceBusSessionMessageActions
{
    public override Task<BinaryData> GetSessionStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(BinaryData.Empty);

    public override Task SetSessionStateAsync(BinaryData sessionState, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>
/// Message actions that record what was completed and dead-lettered, or fail every settlement with
/// <see cref="SettlementException"/>.
/// </summary>
internal sealed class SettlementRecordingMessageActions : ServiceBusMessageActions
{
    public List<ServiceBusReceivedMessage> Completed { get; } = [];

    public List<ServiceBusReceivedMessage> DeadLettered { get; } = [];

    public Exception? SettlementException { get; init; }

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        Completed.Add(message);
        return SettlementException is null ? Task.CompletedTask : Task.FromException(SettlementException);
    }

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, Dictionary<string, object>? propertiesToModify = null, string? deadLetterReason = null, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
    {
        DeadLettered.Add(message);
        return SettlementException is null ? Task.CompletedTask : Task.FromException(SettlementException);
    }
}

internal sealed class RecordingServiceBusClient : ServiceBusClient
{
    public RecordingServiceBusSessionReceiver SessionReceiver { get; } = new();
    public RecordingServiceBusSender Sender { get; } = new();
    public Exception? CreateSenderException { get; set; }
    public Exception? AcceptSessionException { get; set; }

    public string? LastSenderEntityPath { get; private set; }
    public string? LastQueueName { get; private set; }
    public string? LastTopicName { get; private set; }
    public string? LastSubscriptionName { get; private set; }
    public string? LastSessionId { get; private set; }

    /// <summary>How many times <see cref="CreateSender(string)"/> was called.</summary>
    public int CreateSenderCount { get; private set; }

    /// <summary>How many times the client itself was disposed.</summary>
    public int DisposeCount { get; private set; }

    public override ServiceBusSender CreateSender(string queueOrTopicName)
    {
        LastSenderEntityPath = queueOrTopicName;
        CreateSenderCount++;
        if (CreateSenderException != null)
        {
            throw CreateSenderException;
        }

        return Sender;
    }

    public override ServiceBusSender CreateSender(string queueOrTopicName, ServiceBusSenderOptions options)
    {
        LastSenderEntityPath = queueOrTopicName;
        if (CreateSenderException != null)
        {
            throw CreateSenderException;
        }

        return Sender;
    }

    public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(string queueName, string sessionId, ServiceBusSessionReceiverOptions options, CancellationToken cancellationToken)
    {
        LastQueueName = queueName;
        LastSessionId = sessionId;
        LastTopicName = null;
        LastSubscriptionName = null;
        if (AcceptSessionException != null)
            throw AcceptSessionException;
        return Task.FromResult<ServiceBusSessionReceiver>(SessionReceiver);
    }

    public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(string topicName, string subscriptionName, string sessionId, ServiceBusSessionReceiverOptions options, CancellationToken cancellationToken)
    {
        LastTopicName = topicName;
        LastSubscriptionName = subscriptionName;
        LastSessionId = sessionId;
        LastQueueName = null;
        if (AcceptSessionException != null)
            throw AcceptSessionException;
        return Task.FromResult<ServiceBusSessionReceiver>(SessionReceiver);
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    public override ValueTask DisposeAsync()
    {
        DisposeCount++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A client that hands out a new <see cref="RecordingServiceBusSender"/> per
/// <see cref="CreateSender(string)"/> call and counts the calls per entity, for sender-cache tests.
/// </summary>
internal sealed class CountingServiceBusClient : ServiceBusClient
{
    private int _createSenderCount;

    public System.Collections.Concurrent.ConcurrentQueue<(string Entity, RecordingServiceBusSender Sender)> Created { get; } = new();

    private Exception? _failNextCreate;

    /// <summary>Thrown by the next <see cref="CreateSender(string)"/> call only.</summary>
    public Exception? FailNextCreate
    {
        get => Volatile.Read(ref _failNextCreate);
        set => Volatile.Write(ref _failNextCreate, value);
    }

    /// <summary>
    /// When set, <see cref="CreateSender(string)"/> signals <see cref="CreateEntered"/> and then
    /// waits for this gate, so a concurrency test can hold the first creation open until all of
    /// its callers have started.
    /// </summary>
    public ManualResetEventSlim? CreateGate { get; set; }

    /// <summary>Set once a <see cref="CreateSender(string)"/> call has entered.</summary>
    public ManualResetEventSlim CreateEntered { get; } = new();

    public int CreateSenderCount => Volatile.Read(ref _createSenderCount);

    public int DisposeCount { get; private set; }

    public int CreateSenderCountFor(string entity) => Created.Count(c => c.Entity == entity);

    public override ServiceBusSender CreateSender(string queueOrTopicName)
    {
        Interlocked.Increment(ref _createSenderCount);
        if (CreateGate is { } gate)
        {
            CreateEntered.Set();
            if (!gate.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not open the CreateSender gate.");
        }

        var failure = Interlocked.Exchange(ref _failNextCreate, null);
        if (failure is not null)
            throw failure;

        var sender = new RecordingServiceBusSender();
        Created.Enqueue((queueOrTopicName, sender));
        return sender;
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    public override ValueTask DisposeAsync()
    {
        DisposeCount++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class CreateSenderProbeException : Exception
{
    public CreateSenderProbeException(string message) : base(message) { }
}

[SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
internal sealed class RecordingServiceBusSender : ServiceBusSender
{
    public List<Azure.Messaging.ServiceBus.ServiceBusMessage> SentMessages { get; } = new();
    public List<(Azure.Messaging.ServiceBus.ServiceBusMessage Message, DateTimeOffset ScheduledEnqueueTime)> ScheduledMessages { get; } = new();

    /// <summary>
    /// Test hook invoked after a message is recorded as sent. Useful for triggering
    /// side effects (e.g. cancelling a CancellationTokenSource) mid-stream.
    /// </summary>
    public Action<Azure.Messaging.ServiceBus.ServiceBusMessage>? OnSent { get; set; }

    public override Task SendMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, CancellationToken cancellationToken = default)
    {
        SentMessages.Add(message);
        OnSent?.Invoke(message);
        return Task.CompletedTask;
    }

    public override Task SendMessagesAsync(IEnumerable<Azure.Messaging.ServiceBus.ServiceBusMessage> messages, CancellationToken cancellationToken = default)
    {
        SentMessages.AddRange(messages);
        return Task.CompletedTask;
    }

    /// <summary>The most messages a batch from <see cref="CreateMessageBatchAsync(CancellationToken)"/> accepts.</summary>
    public int BatchCapacity { get; set; } = int.MaxValue;

    /// <summary>The batches sent with <see cref="SendMessagesAsync(ServiceBusMessageBatch, CancellationToken)"/>, in order.</summary>
    public List<List<Azure.Messaging.ServiceBus.ServiceBusMessage>> SentBatches { get; } = new();

    private readonly Dictionary<ServiceBusMessageBatch, List<Azure.Messaging.ServiceBus.ServiceBusMessage>> _batchStores = new();

    public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CancellationToken cancellationToken = default)
    {
        var store = new List<Azure.Messaging.ServiceBus.ServiceBusMessage>();
        var capacity = BatchCapacity;
        var batch = ServiceBusModelFactory.ServiceBusMessageBatch(0, store, tryAddCallback: _ => store.Count < capacity);
        _batchStores[batch] = store;
        return ValueTask.FromResult(batch);
    }

    public override Task SendMessagesAsync(ServiceBusMessageBatch messageBatch, CancellationToken cancellationToken = default)
    {
        SentBatches.Add(_batchStores[messageBatch].ToList());
        return Task.CompletedTask;
    }

    /// <summary>When set, <see cref="ScheduleMessageAsync"/> throws this instead of recording the message.</summary>
    public Exception? ScheduleFailure { get; set; }

    public override Task<long> ScheduleMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
    {
        if (ScheduleFailure is not null)
            return Task.FromException<long>(ScheduleFailure);
        ScheduledMessages.Add((message, scheduledEnqueueTime));
        return Task.FromResult(1L);
    }

    public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    private int _disposeCount;

    /// <summary>How many times the sender was disposed.</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>When set, <see cref="DisposeAsync"/> counts the call and then throws this.</summary>
    public Exception? DisposeFailure { get; set; }

    public override ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        return DisposeFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(DisposeFailure);
    }
}

[SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
internal sealed class RecordingServiceBusSessionReceiver : ServiceBusSessionReceiver
{
    public IReadOnlyList<ServiceBusReceivedMessage> DeferredMessagesToReturn { get; set; } = Array.Empty<ServiceBusReceivedMessage>();
    public IReadOnlyList<long> LastDeferredSequenceNumbers { get; private set; } = Array.Empty<long>();

    // Batch-receive support for DeferredMessageProcessor tests
    public List<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveBatches { get; set; } = new();
    private int _receiveBatchIndex;

    /// <summary>
    /// Messages that become receivable while a test runs, such as a replay the endpoint
    /// parks again mid-drain. Once the configured batches are used up, a receive returns
    /// what is available, like Service Bus does.
    /// </summary>
    public List<ServiceBusReceivedMessage> Available { get; } = new();
    public List<ServiceBusReceivedMessage> CompletedMessages { get; } = new();
    public List<ServiceBusReceivedMessage> AbandonedMessages { get; } = new();
    public Exception? ReceiveMessagesException { get; set; }

    /// <summary>
    /// The subscription's lock duration: what the session is locked for when it is accepted
    /// and after each renewal.
    /// </summary>
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Simulated time each completion takes. The session lock runs down by this much per
    /// completion, and once it has run out, receives and settlements fail with
    /// <see cref="ServiceBusFailureReason.SessionLockLost"/>, like they do on Service Bus.
    /// </summary>
    public TimeSpan ElapsedPerCompletion { get; set; } = TimeSpan.Zero;

    public int SessionLockRenewals { get; private set; }

    private TimeSpan? _lockRemaining;

    private TimeSpan LockRemaining => _lockRemaining ?? LockDuration;

    public override DateTimeOffset SessionLockedUntil => DateTimeOffset.UtcNow + LockRemaining;

    public override Task RenewSessionLockAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfSessionLockLost();
        _lockRemaining = LockDuration;
        SessionLockRenewals++;
        return Task.CompletedTask;
    }

    private void ThrowIfSessionLockLost()
    {
        if (LockRemaining <= TimeSpan.Zero)
            throw new ServiceBusException("The session lock was lost.", ServiceBusFailureReason.SessionLockLost);
    }

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveDeferredMessagesAsync(IEnumerable<long> sequenceNumbers, CancellationToken cancellationToken = default)
    {
        LastDeferredSequenceNumbers = sequenceNumbers.ToArray();
        return Task.FromResult(DeferredMessagesToReturn);
    }

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(int maxMessages, TimeSpan? maxWaitTime, CancellationToken cancellationToken = default)
    {
        ThrowIfSessionLockLost();
        if (_receiveBatchIndex >= ReceiveBatches.Count && ReceiveMessagesException != null)
            throw ReceiveMessagesException;
        if (_receiveBatchIndex < ReceiveBatches.Count)
            return Task.FromResult(ReceiveBatches[_receiveBatchIndex++]);
        if (Available.Count > 0)
        {
            var batch = Available.Take(maxMessages).ToList();
            Available.RemoveRange(0, batch.Count);
            return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(batch);
        }
        return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(Array.Empty<ServiceBusReceivedMessage>());
    }

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        _lockRemaining = LockRemaining - ElapsedPerCompletion;
        ThrowIfSessionLockLost();
        CompletedMessages.Add(message);
        return Task.CompletedTask;
    }

    public override Task AbandonMessageAsync(
        ServiceBusReceivedMessage message,
        IDictionary<string, object>? propertiesToModify = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfSessionLockLost();
        AbandonedMessages.Add(message);
        return Task.CompletedTask;
    }

    public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class TestEvent : Event
{
    public string SessionIdValue { get; set; } = "session-1";
    public string Payload { get; set; } = "payload";

    public override string GetSessionId() => SessionIdValue;
}
