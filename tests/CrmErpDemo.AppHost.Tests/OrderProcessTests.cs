#pragma warning disable CA1707, CA2007
extern alias OrderProcessApp;

using CrmErpDemo.Contracts.Commands;
using CrmErpDemo.Contracts.Events;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.SDK;
using NimBus.SDK.EventHandlers;
using OrderProcessApp::OrderProcess.Workflow;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The order process manager, without a database or a bus: every message it consumes, the
/// state it leaves and the messages it sends, and what it does with a redelivery, a message
/// out of place and a concurrent writer.
/// </summary>
[TestClass]
public sealed class OrderProcessTests
{
    private static readonly Guid OrderId = Guid.Parse("0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61");
    private static readonly Guid AccountId = Guid.Parse("6f1c0a5e-4b2d-4e8a-9c3f-1a2b3c4d5e01");
    private static readonly Guid ErpCustomerId = Guid.Parse("0b9e0c56-2f7a-4c1e-9d3e-6a1b2c3d4e5f");
    private const string Order = "0b6f3d52-7c1e-4f0a-9a57-3e2d1c4b5a61";
    private const string Conversation = "conversation-1";

    private readonly InMemoryStore _store = new();
    private readonly RecordingPublisher _publisher = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 9, 21, 9, 30, 0, TimeSpan.Zero));
    private readonly OrderProcessManager _process;

    public OrderProcessTests()
    {
        _process = new OrderProcessManager(_store, _publisher, _time, NullLogger<OrderProcessManager>.Instance);
    }

    [TestMethod]
    public async Task A_placed_order_starts_a_workflow_and_asks_ERP_to_reserve_the_stock()
    {
        await Place();

        var workflow = _store.Saved(OrderId);
        Assert.AreEqual(OrderWorkflowStatus.AwaitingStock, workflow.Status);
        Assert.AreEqual(Conversation, workflow.CorrelationId);
        Assert.AreEqual("placed-1", workflow.OriginatingMessageId);

        var sent = _publisher.Sent.Single();
        Assert.AreEqual($"{Order}:reserve-stock:1", sent.MessageId);
        var command = (ReserveOrderStock)sent.Message;
        Assert.AreEqual(OrderId, command.OrderId);
        Assert.AreEqual("CHAIR-01", command.Sku);
        Assert.AreEqual(4, command.Quantity);
    }

    [TestMethod]
    public async Task Reserved_stock_asks_ERP_for_the_invoice_and_tells_CRM()
    {
        await Place();
        _publisher.Sent.Clear();

        await _process.AdvanceAsync(OrderId, Context("reserved-1"), (w, now) => w.StockReserved(new ErpStockReserved { OrderId = OrderId, Sku = "CHAIR-01", Quantity = 4 }, now), CancellationToken.None);

        Assert.AreEqual(OrderWorkflowStatus.AwaitingInvoice, _store.Saved(OrderId).Status);
        CollectionAssert.AreEqual(
            new[] { $"{Order}:issue-invoice:1", $"{Order}:status-reserved:1" },
            _publisher.Sent.Select(s => s.MessageId).ToArray());
        var command = (IssueOrderInvoice)_publisher.Sent[0].Message;
        Assert.AreEqual(AccountId, command.AccountId);
        // The customer CRM named when the order was placed: an account that began in ERP is
        // known there by its customer id only.
        Assert.AreEqual(ErpCustomerId, command.ErpCustomerId);
        Assert.AreEqual(1295.00m, command.UnitPrice);
        Assert.AreEqual(OrderStatus.Reserved, ((OrderStatusChanged)_publisher.Sent[1].Message).Status);
    }

    [TestMethod]
    public async Task Rejected_stock_ends_the_order_with_ERPs_reason_and_sends_ERP_nothing()
    {
        await Place();
        _publisher.Sent.Clear();

        await _process.AdvanceAsync(OrderId, Context("rejected-1"), (w, now) => w.StockRejected(new ErpStockRejected { OrderId = OrderId, Sku = "CHAIR-01", Reason = "Only 2 of CHAIR-01 on hand, 4 requested" }, now), CancellationToken.None);

        Assert.AreEqual(OrderWorkflowStatus.Rejected, _store.Saved(OrderId).Status);
        var status = (OrderStatusChanged)_publisher.Sent.Single().Message;
        Assert.AreEqual(OrderStatus.Rejected, status.Status);
        Assert.AreEqual("Only 2 of CHAIR-01 on hand, 4 requested", status.Reason);
    }

    [TestMethod]
    public async Task An_issued_invoice_completes_the_order_with_its_invoice_number()
    {
        await PlaceAndReserve();

        await _process.AdvanceAsync(OrderId, Context("invoiced-1"), (w, now) => w.InvoiceIssued(new ErpInvoiceIssued { OrderId = OrderId, InvoiceNumber = "INV-200031", Amount = 5180m }, now), CancellationToken.None);

        var workflow = _store.Saved(OrderId);
        Assert.AreEqual(OrderWorkflowStatus.Invoiced, workflow.Status);
        Assert.AreEqual("INV-200031", workflow.InvoiceNumber);
        var sent = _publisher.Sent.Single();
        Assert.AreEqual($"{Order}:status-invoiced:1", sent.MessageId);
        var status = (OrderStatusChanged)sent.Message;
        Assert.AreEqual(OrderStatus.Invoiced, status.Status);
        Assert.AreEqual("INV-200031", status.InvoiceNumber);
        Assert.AreEqual(_time.GetUtcNow(), status.ChangedAt);
    }

    [TestMethod]
    public async Task A_refused_invoice_releases_the_reserved_stock_before_the_order_is_cancelled()
    {
        await PlaceAndReserve();

        await _process.AdvanceAsync(OrderId, Context("refused-1"), (w, now) => w.InvoiceRefused(new ErpInvoiceRefused { OrderId = OrderId, Reason = "Customer C-100245 is on credit hold" }, now), CancellationToken.None);

        // Not cancelled yet: the stock is still held until ERP confirms the release.
        Assert.AreEqual(OrderWorkflowStatus.Releasing, _store.Saved(OrderId).Status);
        CollectionAssert.AreEqual(
            new[] { $"{Order}:release-stock:1", $"{Order}:status-cancelling:1" },
            _publisher.Sent.Select(s => s.MessageId).ToArray());
        Assert.AreEqual("Customer C-100245 is on credit hold", ((ReleaseOrderStock)_publisher.Sent[0].Message).Reason);
        _publisher.Sent.Clear();

        await _process.AdvanceAsync(OrderId, Context("released-1"), (w, now) => w.StockReleased(new ErpStockReleased { OrderId = OrderId, Sku = "CHAIR-01", Quantity = 4 }, now), CancellationToken.None);

        Assert.AreEqual(OrderWorkflowStatus.Cancelled, _store.Saved(OrderId).Status);
        var status = (OrderStatusChanged)_publisher.Sent.Single().Message;
        Assert.AreEqual(OrderStatus.Cancelled, status.Status);
        Assert.AreEqual("Customer C-100245 is on credit hold", status.Reason);
    }

    [TestMethod]
    public async Task A_message_delivered_twice_is_applied_once()
    {
        await Place();
        await Reserve("reserved-1");
        _publisher.Sent.Clear();
        var saves = _store.Saves;

        await Reserve("reserved-1");

        Assert.IsEmpty(_publisher.Sent, "A redelivery must not send the invoice command again.");
        Assert.AreEqual(saves, _store.Saves);
        Assert.AreEqual(OrderWorkflowStatus.AwaitingInvoice, _store.Saved(OrderId).Status);
    }

    [TestMethod]
    public async Task The_placed_order_delivered_twice_starts_one_workflow()
    {
        await Place();
        _publisher.Sent.Clear();

        await Place();

        Assert.IsEmpty(_publisher.Sent);
        Assert.AreEqual(OrderWorkflowStatus.AwaitingStock, _store.Saved(OrderId).Status);
    }

    [TestMethod]
    public async Task A_message_the_status_does_not_expect_fails_and_changes_nothing()
    {
        await Place();
        _publisher.Sent.Clear();
        var saves = _store.Saves;

        // An invoice for an order whose stock is not reserved yet.
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            _process.AdvanceAsync(OrderId, Context("invoiced-1"), (w, now) => w.InvoiceIssued(new ErpInvoiceIssued { OrderId = OrderId, InvoiceNumber = "INV-1" }, now), CancellationToken.None));

        StringAssert.Contains(failure.Message, "AwaitingStock", StringComparison.Ordinal);
        Assert.IsEmpty(_publisher.Sent);
        Assert.AreEqual(saves, _store.Saves);
        Assert.AreEqual(OrderWorkflowStatus.AwaitingStock, _store.Saved(OrderId).Status);
    }

    [TestMethod]
    public async Task A_second_order_placed_message_for_a_started_order_fails()
    {
        await Place();
        _publisher.Sent.Clear();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            _process.StartAsync(Placed(), Context("placed-2"), CancellationToken.None));

        Assert.IsEmpty(_publisher.Sent);
    }

    [TestMethod]
    public async Task An_answer_for_an_order_that_never_started_fails()
    {
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Reserve("reserved-1"));

        StringAssert.Contains(failure.Message, Order, StringComparison.Ordinal);
        Assert.IsEmpty(_publisher.Sent);
    }

    [TestMethod]
    public async Task A_concurrent_writer_makes_the_transition_start_over_from_the_new_state()
    {
        await Place();
        _publisher.Sent.Clear();
        // Between this transition's read and its save, another writer touches the row.
        _store.BeforeNextSave = () => _store.Touch(OrderId);
        var runs = _store.Runs;

        await Reserve("reserved-1");

        Assert.AreEqual(runs + 2, _store.Runs, "The transition reloads and runs again.");
        Assert.AreEqual(OrderWorkflowStatus.AwaitingInvoice, _store.Saved(OrderId).Status);
        // Nothing sent by the attempt that lost is left over: only the winner's messages.
        Assert.HasCount(2, _publisher.Sent);
    }

    [TestMethod]
    public async Task A_concurrent_writer_that_already_handled_the_message_leaves_nothing_to_do()
    {
        await Place();
        _publisher.Sent.Clear();
        // Another instance handles the same message between this one's read and its save.
        _store.BeforeNextSave = () => _store.ApplyElsewhere(OrderId, "reserved-1", w => w.Status = OrderWorkflowStatus.AwaitingInvoice);

        await Reserve("reserved-1");

        Assert.IsEmpty(_publisher.Sent, "The other instance sent the invoice command; a second one would invoice twice.");
        Assert.AreEqual(OrderWorkflowStatus.AwaitingInvoice, _store.Saved(OrderId).Status);
    }

    [TestMethod]
    public async Task Every_message_of_an_order_is_published_on_the_conversation_the_order_started()
    {
        await Place();
        _publisher.Sent.Clear();
        _publisher.Lineage.Clear();

        // An operator resubmitted the failed command, so ERP's answer arrives with the
        // resubmission's correlation id and no origin of its own.
        var answer = Context("reserved-1");
        answer.CorrelationId = "resubmitted-reserve-stock";
        await _process.AdvanceAsync(OrderId, answer, (w, now) => w.StockReserved(new ErpStockReserved { OrderId = OrderId, Sku = "CHAIR-01", Quantity = 4 }, now), CancellationToken.None);

        Assert.HasCount(2, _publisher.Lineage);
        foreach (var lineage in _publisher.Lineage)
        {
            Assert.AreEqual(Conversation, lineage.CorrelationId, "The conversation is the one stored when the order started.");
            Assert.AreEqual("placed-1", lineage.OriginatingMessageId, "The origin is the message that placed the order.");
            Assert.AreEqual("reserved-1", lineage.ParentMessageId, "The parent is the message that caused this one.");
            Assert.AreEqual(Order, lineage.SessionId);
        }
    }

    [TestMethod]
    public async Task A_transition_that_keeps_conflicting_gives_up_and_fails_the_message()
    {
        await Place();
        _store.AlwaysConflict = true;

        await Assert.ThrowsExactlyAsync<OrderWorkflowConflictException>(() => Reserve("reserved-1"));
    }

    [TestMethod]
    public void The_same_step_always_gets_the_same_message_id()
    {
        var workflow = new OrderWorkflow { Id = OrderId };

        Assert.AreEqual($"{Order}:reserve-stock:1", workflow.MessageIdFor("reserve-stock"));
        Assert.AreEqual(workflow.MessageIdFor("reserve-stock"), workflow.MessageIdFor("reserve-stock"));
    }

    private static CrmOrderPlaced Placed() => new()
    {
        OrderId = OrderId,
        AccountId = AccountId,
        ErpCustomerId = ErpCustomerId,
        Sku = "CHAIR-01",
        Quantity = 4,
        UnitPrice = 1295.00m,
    };

    private Task Place() => _process.StartAsync(Placed(), Context("placed-1"), CancellationToken.None);

    private Task Reserve(string messageId) =>
        _process.AdvanceAsync(OrderId, Context(messageId), (w, now) => w.StockReserved(new ErpStockReserved { OrderId = OrderId, Sku = "CHAIR-01", Quantity = 4 }, now), CancellationToken.None);

    private async Task PlaceAndReserve()
    {
        await Place();
        await Reserve("reserved-1");
        _publisher.Sent.Clear();
    }

    private static EventHandlerContext Context(string messageId) => new()
    {
        MessageId = messageId,
        EventId = messageId,
        EventType = "test",
        CorrelationId = Conversation,
        SessionId = Order,
    };

    /// <summary>
    /// The store in memory. A save fails with a conflict when the version it read is no longer
    /// the stored one, as the rowversion check does, and what a failed transaction published is
    /// rolled back with it.
    /// </summary>
    private sealed class InMemoryStore : IOrderWorkflowStore
    {
        private readonly Dictionary<Guid, (OrderWorkflow Workflow, int Version)> _rows = [];
        private readonly HashSet<(Guid, string)> _processed = [];

        public int Runs { get; private set; }
        public int Saves { get; private set; }
        public Action? BeforeNextSave { get; set; }
        public bool AlwaysConflict { get; set; }

        public OrderWorkflow Saved(Guid orderId) => _rows[orderId].Workflow;

        public void Touch(Guid orderId) => _rows[orderId] = (_rows[orderId].Workflow, _rows[orderId].Version + 1);

        public void ApplyElsewhere(Guid orderId, string messageId, Action<OrderWorkflow> change)
        {
            var copy = Copy(_rows[orderId].Workflow);
            change(copy);
            _rows[orderId] = (copy, _rows[orderId].Version + 1);
            _processed.Add((orderId, messageId));
        }

        public async Task RunAsync(Func<IOrderWorkflowTransaction, Task> work, CancellationToken cancellationToken)
        {
            Runs++;
            var transaction = new Transaction(this);
            await work(transaction);
            transaction.Commit();
        }

        private static OrderWorkflow Copy(OrderWorkflow source) => new()
        {
            Id = source.Id,
            Status = source.Status,
            CorrelationId = source.CorrelationId,
            OriginatingMessageId = source.OriginatingMessageId,
            AccountId = source.AccountId,
            ErpCustomerId = source.ErpCustomerId,
            Sku = source.Sku,
            Quantity = source.Quantity,
            UnitPrice = source.UnitPrice,
            InvoiceNumber = source.InvoiceNumber,
            Reason = source.Reason,
            CreatedAt = source.CreatedAt,
            UpdatedAt = source.UpdatedAt,
        };

        private sealed class Transaction(InMemoryStore store) : IOrderWorkflowTransaction
        {
            private int? _readVersion;
            private (OrderWorkflow Workflow, string MessageId)? _pending;

            public Task<OrderWorkflow?> FindAsync(Guid orderId, CancellationToken cancellationToken)
            {
                if (!store._rows.TryGetValue(orderId, out var row))
                    return Task.FromResult<OrderWorkflow?>(null);
                _readVersion = row.Version;
                return Task.FromResult<OrderWorkflow?>(Copy(row.Workflow));
            }

            public Task<bool> HasProcessedAsync(Guid orderId, string messageId, CancellationToken cancellationToken) =>
                Task.FromResult(store._processed.Contains((orderId, messageId)));

            public Task SaveAsync(OrderWorkflow workflow, string processedMessageId, DateTimeOffset processedAt, CancellationToken cancellationToken)
            {
                var hook = store.BeforeNextSave;
                store.BeforeNextSave = null;
                hook?.Invoke();

                var stored = store._rows.TryGetValue(workflow.Id, out var row) ? row.Version : (int?)null;
                if (store.AlwaysConflict || stored != _readVersion)
                    throw new OrderWorkflowConflictException();

                _pending = (workflow, processedMessageId);
                return Task.CompletedTask;
            }

            public void Commit()
            {
                if (_pending is not { } pending) return;
                store._rows[pending.Workflow.Id] = (pending.Workflow, (_readVersion ?? 0) + 1);
                store._processed.Add((pending.Workflow.Id, pending.MessageId));
                store.Saves++;
            }
        }
    }

    /// <summary>
    /// Records what is published from a handler context. It has no transaction to roll back, so
    /// the tests also hold the process manager to saving before it publishes: an attempt that
    /// loses a conflict must not have published anything.
    /// </summary>
    private sealed class RecordingPublisher : IPublisherClient
    {
        public List<(string MessageId, IEvent Message)> Sent { get; } = [];

        /// <summary>What each published message was given: the publisher parents it to the context's message.</summary>
        public List<(string? CorrelationId, string? OriginatingMessageId, string ParentMessageId, string? SessionId)> Lineage { get; } = [];

        public Task PublishFromContext(IEvent @event, IEventHandlerContext context, string messageId, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(Order, context.SessionId, "Every message of an order travels on the order's session.");
            Sent.Add((messageId, @event));
            Lineage.Add((context.CorrelationId, context.OriginatingMessageId, context.MessageId, context.SessionId));
            return Task.CompletedTask;
        }

        public Task Publish(IEvent @event) => throw new NotSupportedException("The process manager publishes from the inbound context only.");
        public Task Publish(IMessage message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(IEvent @event, string sessionId, string correlationId) => throw new NotSupportedException();
        public Task Publish(IEvent @event, string sessionId, string correlationId, string? messageId) => throw new NotSupportedException();
        public Task PublishBatch(IEnumerable<IEvent> events, string? correlationId = null) => throw new NotSupportedException();
        public IEnumerable<IEnumerable<IEvent>> GetBatches(List<IEvent> events) => throw new NotSupportedException();
    }
}
