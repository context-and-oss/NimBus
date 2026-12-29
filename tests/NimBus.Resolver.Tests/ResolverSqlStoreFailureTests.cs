#pragma warning disable CA1707, CA1515, CA2007
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Azure.Cosmos;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.SqlServer;
using NimBus.Resolver.Services;
using static NimBus.Resolver.Tests.ResolverTestMessages;
using FakeCosmosDbClient = NimBus.Resolver.Tests.ResolverServiceTests.FakeCosmosDbClient;

namespace NimBus.Resolver.Tests;

/// <summary>
/// The Resolver is provider-neutral: it reschedules only failures a provider has translated.
/// These tests pass a native SQL failure through the SQL provider's real translation so a
/// login failure during a credential rotation is proven to reschedule end to end.
/// </summary>
[TestClass]
public sealed class ResolverSqlStoreFailureTests
{
    [TestMethod]
    public async Task Handle_SqlLoginFailure_IsRescheduledNotDeadLettered()
    {
        var translated = await CaptureTranslated(CreateSqlException(18456, "Login failed for user 'nimbus'."));
        var store = new FakeCosmosDbClient { StoreMessageException = translated };
        var message = CreateMessageContext(messageType: MessageType.EventRequest);

        await new ResolverService(store, new NoopMessageStateChangeNotifier()).Handle(message);

        Assert.AreEqual(1, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(TimeSpan.FromSeconds(5), message.LastScheduledDelay);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.CompletedCalls);
        Assert.AreEqual(0, message.AbandonCalls);
    }

    [TestMethod]
    public async Task Handle_UntranslatedSqlFailure_IsStillDeadLettered()
    {
        var store = new FakeCosmosDbClient { StoreMessageException = CreateSqlException(2627, "duplicate key") };
        var message = CreateMessageContext(messageType: MessageType.EventRequest);

        await new ResolverService(store, new NoopMessageStateChangeNotifier()).Handle(message);

        Assert.AreEqual(1, message.DeadLetterCalls);
        Assert.AreEqual(0, message.ScheduleRedeliveryCalls);
    }

    [TestMethod]
    public async Task Handle_UnreachableSqlStore_IsRescheduledNotDeadLettered()
    {
        var port = GetUnusedLoopbackPort();
        var store = new SqlServerMessageStore(Options.Create(new SqlServerMessageStoreOptions
        {
            ConnectionString = $"Server=tcp:127.0.0.1,{port};Database=master;User Id=sa;Password=secret-password;Connect Timeout=2;Encrypt=False;Pooling=False;",
        }));
        var message = CreateMessageContext(messageType: MessageType.EventRequest);

        await new ResolverService(store, new NoopMessageStateChangeNotifier()).Handle(message);

        Assert.AreEqual(1, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(TimeSpan.FromSeconds(5), message.LastScheduledDelay);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.CompletedCalls);
        Assert.AreEqual(0, message.AbandonCalls);
    }

    [TestMethod]
    public async Task Handle_UnreachableCosmosGatewayStore_IsRescheduledNotDeadLettered()
    {
        var port = GetUnusedLoopbackPort();
        using var cosmosClient = new CosmosClient(
            $"https://127.0.0.1:{port}",
            Convert.ToBase64String(new byte[64]),
            new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                LimitToEndpoint = true,
                RequestTimeout = TimeSpan.FromSeconds(3),
                MaxRetryAttemptsOnRateLimitedRequests = 0,
            });
        var store = new CosmosDbClient(cosmosClient);
        var message = CreateMessageContext(messageType: MessageType.EventRequest);

        await new ResolverService(store, new NoopMessageStateChangeNotifier()).Handle(message);

        Assert.AreEqual(1, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(TimeSpan.FromSeconds(5), message.LastScheduledDelay);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.CompletedCalls);
        Assert.AreEqual(0, message.AbandonCalls);
    }

    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<Exception> CaptureTranslated(SqlException native)
    {
        try
        {
            await SqlServerExceptionTranslation.TranslateAsync(() => Task.FromException(native));
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new AssertFailedException("The translation did not throw.");
    }

    private static SqlException CreateSqlException(int number, string message)
    {
        var error = (SqlError)Activator.CreateInstance(
            typeof(SqlError),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { number, (byte)0, (byte)0, "server", message, "procedure", 0, 0, null },
            culture: null)!;
        var errors = (SqlErrorCollection)Activator.CreateInstance(
            typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection)
            .GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(errors, new object[] { error });

        return (SqlException)Activator.CreateInstance(
            typeof(SqlException),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { message, errors, null, Guid.NewGuid() },
            culture: null)!;
    }
}
