#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.Core;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Approvals;
using NimBus.WebApp.Services.Operations;
using CoreEndpoint = NimBus.Core.Endpoints.Endpoint;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// What the approval request tests share: an MCP host over the in-memory store with
/// an event class that has a text, a number, a boolean, a nested, a sensitive and a list field, a
/// clock the tests move, and helpers to seed a failed message, file a request and decide it.
/// </summary>
internal static class ApprovalTestHost
{
    public const string Crm = "CrmEndpoint";
    public const string EventType = nameof(CustomerCorrected);
    public const string Payload =
        """{"AccountId":"A-1","CountryCode":"XX","Employees":10,"CreditLimit":100.5,"IsActive":true,"SignedAt":"2026-01-02T03:04:05.1234567Z","Email":"jane@example.com","Address":{"City":"Aarhus","Zip":"8000"},"Tags":["a"]}""";

    public const string Delegated = "nimbus.observe nimbus.edit";
    public const string WorkloadRoles = "Nimbus.Workload.Observe Nimbus.Workload.RequestApproval";

    public static async Task<McpTestHost> StartAsync(
        McpTestHost.StubAccess? access = null,
        bool entra = false,
        Action<McpAccessSettings>? policy = null,
        Action<IServiceCollection>? configure = null,
        bool settings = true)
    {
        var store = new InMemoryMessageStore();
        if (policy is not null)
        {
            var saved = new McpAccessSettings { Revision = Guid.NewGuid().ToString() };
            policy(saved);
            Assert.IsTrue(await store.TrySetMcpAccessSettings(saved, null));
        }

        var platform = new Catalog();
        void Configure(IServiceCollection services)
        {
            services.AddSingleton(access ?? new McpTestHost.StubAccess { Contributor = true });
            services.AddSingleton(store);
            services.AddSingleton<IMessageTrackingStore>(store);
            services.AddSingleton<IEndpointMetadataStore>(store);
            services.AddSingleton<IOperatorOperationStore>(store);
            services.AddSingleton<IApprovalRequestStore>(store);
            services.AddSingleton<IPlatform>(platform);
            // The real masker, so sensitive values are found in the payload.
            services.AddSingleton<IEventJsonMasker>(new EventJsonMasker(platform));
            // A clock the tests move; it starts now, as the tokens are validated against the real one.
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
            services.AddSingleton(time);
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<RecordingNotifier>();
            services.AddSingleton<IApprovalNotifier>(sp => sp.GetRequiredService<RecordingNotifier>());
            configure?.Invoke(services);
        }

        var host = entra ? await McpTestHost.StartEntraAsync(Configure) : await McpTestHost.StartLocalDevelopmentAsync(Configure);
        if (settings)
            await SetSettingsAsync(host);
        return host;
    }

    /// <summary>The Owner's correction settings: three plain fields, one of them with an evidence source.</summary>
    public static Task SetSettingsAsync(McpTestHost host, int? expiryHours = null, params CorrectionSetting[] extra)
        => host.Get<InMemoryMessageStore>().SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = Crm,
            RecordBindings = [new RecordBinding { EventTypeId = EventType, PayloadPath = "$.AccountId", Entity = "customer" }],
            CorrectionSettings =
            [
                new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.CountryCode", EvidenceRecordPath = "$.AccountId", EvidenceField = "country" },
                new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.Employees" },
                new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.IsActive" },
                new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.Address.City" },
                .. extra,
            ],
            ApprovalExpiryHours = expiryHours,
        });

    /// <summary>A failed attempt as the Resolver stores it, with the payload a resubmit replays.</summary>
    public static async Task SeedFailureAsync(McpTestHost host, string eventId = "evt-1", string? attempt = null,
        ResolutionStatus status = ResolutionStatus.Failed, string payload = Payload)
    {
        var store = host.Get<InMemoryMessageStore>();
        attempt ??= "err-" + eventId;
        await store.StoreMessage(new MessageEntity
        {
            EventId = eventId,
            MessageId = attempt,
            EndpointId = Crm,
            SessionId = "sess-" + eventId,
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = DateTime.UtcNow,
            EventTypeId = EventType,
            From = Crm,
            To = "Resolver",
            OriginatingMessageId = "req-" + eventId,
            MessageContent = new MessageContent { EventContent = new EventContent { EventJson = payload, EventTypeId = EventType } },
        });
        var row = await OperatorCommandTestRows.SeedFailedRowAsync(store, Crm, eventId, "sess-" + eventId, attempt, status);
        row.EventTypeId = EventType;
        row.MessageContent = new MessageContent { ErrorContent = new ErrorContent { ErrorText = "Country 'XX' is not an ISO code.", ErrorType = "ValidationException" } };
        if (status == ResolutionStatus.Failed)
            await store.UploadFailedMessage(eventId, row.SessionId!, Crm, row);
    }

    public static Dictionary<string, object?> Field(string path, string reason = "It breaks the rule.", string? evidence = null, string? readAtUtc = null)
    {
        var field = new Dictionary<string, object?> { ["path"] = path, ["reason"] = reason };
        if (evidence is not null)
            field["evidence"] = new Dictionary<string, object?> { ["value"] = evidence, ["readAtUtc"] = readAtUtc ?? DateTime.UtcNow.AddMinutes(-1).ToString("o") };
        return field;
    }

    public static Dictionary<string, object?> Request(string? key = null, string eventId = "evt-1", string? messageId = null,
        string summary = "The country code is not an ISO code.", params Dictionary<string, object?>[] fields) => new()
    {
        ["endpointId"] = Crm,
        ["eventId"] = eventId,
        ["messageId"] = messageId ?? "err-" + eventId,
        ["fields"] = fields.Length == 0 ? new object[] { Field("$.CountryCode") } : fields,
        ["summary"] = summary,
        ["idempotencyKey"] = key ?? Guid.NewGuid().ToString(),
    };

    public static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.IsFalse(result.IsError == true, ErrorText(result));
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    public static async Task<string> ErrorAsync(McpClient client, string tool, Dictionary<string, object?> arguments, string code)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.IsTrue(result.IsError == true, "Expected an error result.");
        var text = ErrorText(result);
        StringAssert.Contains(text, $"[{code}]", StringComparison.Ordinal);
        return text;
    }

    public static string ErrorText(CallToolResult result)
        => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    public static async Task<string> FileAsync(McpClient client, string? key = null, string eventId = "evt-1", params Dictionary<string, object?>[] fields)
        => (await CallAsync(client, "nimbus_request_approval", Request(key, eventId, fields: fields))).GetProperty("requestId").GetString()!;

    public static async Task<IReadOnlyList<ApprovalRequest>> StoredAsync(McpTestHost host)
        => await host.Get<InMemoryMessageStore>().ListApprovalRequests(new ApprovalRequestQuery { Limit = 1000 });

    /// <summary>
    /// Runs <paramref name="act"/> as a person signed in to the Web UI: a scope with a request
    /// principal of that name, and the REST implementation the inbox calls.
    /// </summary>
    /// <param name="runtime">The MCP deployment the inbox sees; the host's own when null.</param>
    public static async Task<T> AsPersonAsync<T>(
        McpTestHost host,
        Func<ApprovalsImplementation, ApprovalRequestService, Task<T>> act,
        string name = "Reviewer Rita",
        NimBus.WebApp.Mcp.McpOperatorRuntime? runtime = null)
    {
        using var scope = host.Get<IServiceScopeFactory>().CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var previous = accessor.HttpContext;
        accessor.HttpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", name)], "Cookies")),
        };
        try
        {
            var approvals = scope.ServiceProvider.GetRequiredService<ApprovalRequestService>();
            var api = new ApprovalsImplementation(
                approvals,
                scope.ServiceProvider.GetRequiredService<IEndpointAuthorizationService>(),
                scope.ServiceProvider.GetRequiredService<IAuditLogService>(),
                accessor,
                runtime ?? scope.ServiceProvider.GetRequiredService<NimBus.WebApp.Mcp.McpOperatorRuntime>(),
                runtime is { Mode: NimBus.WebApp.Mcp.McpAuthenticationMode.Disabled }
                    ? []
                    : scope.ServiceProvider.GetServices<NimBus.WebApp.Mcp.Access.IMcpAccessPolicyProvider>());
            return await act(api, approvals);
        }
        finally
        {
            accessor.HttpContext = previous;
        }
    }

    public static NimBus.WebApp.ManagementApi.ApprovalDecision Decision(string? note = null, params (string Path, string Value)[] values) => new()
    {
        Note = note,
        Values = values.Select(v => new NimBus.WebApp.ManagementApi.ApprovalValue { Path = v.Path, Value = v.Value }).ToList(),
    };

    /// <summary>The background task's pass, as the hosted service runs it.</summary>
    public static Task<int> RunWorkerAsync(McpTestHost host, bool checkMessages = true, bool removeOrphans = false)
        => host.Get<ApprovalRequestWorker>().RunOnceAsync(checkMessages, removeOrphans);

    public static void Advance(McpTestHost host, TimeSpan by) => host.Get<FakeTimeProvider>().Advance(by);

    /// <summary>Records who would have been told, and can fail.</summary>
    public sealed class RecordingNotifier : IApprovalNotifier
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _told = new();

        public IReadOnlyList<string> Told => _told.ToList();

        public bool Fail { get; set; }

        public Task NotifyAsync(ApprovalRequest request, HttpRequest? origin, System.Threading.CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new InvalidOperationException("The channel is down.");
            _told.Enqueue(request.RequestId);
            return Task.CompletedTask;
        }
    }

    /// <summary>Puts a switch in front of the real coordinator that makes the next call of one method throw, as a process that stops there would.</summary>
    public static void UseInterruptibleCommands(IServiceCollection services, InterruptSwitch interrupt)
    {
        services.AddSingleton(interrupt);
        services.AddScoped<OperatorCommandCoordinator>();
        services.RemoveAll<IOperatorCommands>();
        services.AddScoped<IOperatorCommands>(sp => new SwitchedCommands(sp.GetRequiredService<OperatorCommandCoordinator>(), sp.GetRequiredService<InterruptSwitch>()));
    }

    /// <summary>The switch tests set to stop a command; shared by every scope of a host.</summary>
    public sealed class InterruptSwitch
    {
        private readonly object _lock = new();
        private string? _stopAt;
        private int _after;

        public void StopAt(string method, int after = 0)
        {
            lock (_lock)
            {
                _stopAt = method;
                _after = after;
            }
        }

        public void MaybeStop(string method)
        {
            lock (_lock)
            {
                if (!string.Equals(_stopAt, method, StringComparison.Ordinal))
                    return;
                if (_after-- > 0)
                    return;
                _stopAt = null;
            }

            throw new InvalidOperationException($"The process stopped in {method}.");
        }
    }

    private sealed class SwitchedCommands(OperatorCommandCoordinator inner, InterruptSwitch interrupt) : IOperatorCommands
    {
        public Task<OperatorTargetLookup> FindByMessageAsync(string eventId, string messageId) => inner.FindByMessageAsync(eventId, messageId);

        public Task<OperatorTargetLookup> FindCurrentAsync(string endpointId, string eventId)
        {
            interrupt.MaybeStop(nameof(FindCurrentAsync));
            return inner.FindCurrentAsync(endpointId, eventId);
        }

        public Task<string> ResolveEventTypeIdAsync(OperatorCommandTarget target) => inner.ResolveEventTypeIdAsync(target);

        public Task<OperatorCommandResult> ResubmitAsync(OperatorCommandTarget target, OperatorCommandContext context) => inner.ResubmitAsync(target, context);

        public Task<OperatorCommandResult> ResubmitWithChangesAsync(OperatorCommandTarget target, string eventTypeId, string eventJson, string auditData, OperatorCommandContext context)
        {
            interrupt.MaybeStop(nameof(ResubmitWithChangesAsync));
            return inner.ResubmitWithChangesAsync(target, eventTypeId, eventJson, auditData, context);
        }

        public Task<OperatorCommandResult> SkipAsync(OperatorCommandTarget target, OperatorCommandContext context) => inner.SkipAsync(target, context);

        public Task<OperatorCommandResult> SetReportedAsync(string endpointId, string eventId, bool reported, string? ticketId, OperatorCommandContext context)
            => inner.SetReportedAsync(endpointId, eventId, reported, ticketId, context);
    }

    public sealed class Catalog : Platform
    {
        public Catalog()
        {
            AddEndpoint(new CrmEndpoint());
            AddEndpoint(new ErpEndpoint());
        }
    }

    public sealed class CustomerCorrected : Event
    {
        public string? AccountId { get; set; }

        public string? CountryCode { get; set; }

        public int Employees { get; set; }

        public decimal? CreditLimit { get; set; }

        public bool IsActive { get; set; }

        public DateTime SignedAt { get; set; }

        [Sensitive]
        public string? Email { get; set; }

        public PostalAddress? Address { get; set; }

        public List<string>? Tags { get; set; }

        public Dictionary<string, ContactPerson>? Contacts { get; set; }
    }

    public sealed class ContactPerson
    {
        [Sensitive]
        public string? Name { get; set; }

        public string? Role { get; set; }
    }

    public sealed class PostalAddress
    {
        public string? City { get; set; }

        public string? Zip { get; set; }
    }

    private sealed class CrmEndpoint : CoreEndpoint
    {
        public CrmEndpoint() => Consumes<CustomerCorrected>();
    }

    private sealed class ErpEndpoint : CoreEndpoint
    {
        public ErpEndpoint() => Produces<CustomerCorrected>();
    }
}
