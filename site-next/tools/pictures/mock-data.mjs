// Single source of truth for the neutral CRM/ERP demo dataset (v5.15.1).
// Every endpoint, event type, producer, and consumer matches
// samples/CrmErpDemo/CrmErpDemo.Contracts/Endpoints/*.cs at tag v5.15.1.
// Every route, failure, status count, histogram, metric, and monitor figure
// is derived from one CONTRACTS + TRAFFIC + FAILURES specification and verified
// by assertConsistency() so every view agrees by construction.

export const FROZEN_NOW_ISO = "2026-09-21T02:14:30.000Z";
export const RECOVERED_NOW_ISO = "2026-09-21T02:19:15.000Z";

export const PRIMARY_EVENT_ID = "7a9c4e12-1042-4c8b-9f31-8b2d4e6f1a01";
export const PRIMARY_SESSION_ID = "account-1042";
export const PRIMARY_ENDPOINT_ID = "ErpEndpoint";
export const PRIMARY_PUBLISHER_ID = "CrmEndpoint";

const BLOCKED_1_EVENT_ID = "7a9c4e12-1042-4c8b-9f31-8b2d4e6f1a02";
const BLOCKED_2_EVENT_ID = "7a9c4e12-1042-4c8b-9f31-8b2d4e6f1a03";

const ORDER_FAIL_1_EVENT_ID = "9c31b204-2081-4a7d-8e12-3f9a1c4b7d11";
const ORDER_FAIL_2_EVENT_ID = "9c31b204-2081-4a7d-8e12-3f9a1c4b7d12";
const UNROUTED_DLQ_EVENT_ID = "4e82d910-3094-4f1c-a723-6d1e8b5c2a09";

const PRIMARY_PAYLOAD = JSON.stringify({
  AccountId: PRIMARY_SESSION_ID,
  LegalName: "Northwind Traders",
  // PartialReveal(4) as masked by EventJsonMasker for callers without PII Reader.
  TaxId: "******5678",
  CountryCode: "DK",
  CreatedAt: "2026-09-21T02:10:04Z",
});

const BLOCKED_1_PAYLOAD = JSON.stringify({
  AccountId: PRIMARY_SESSION_ID,
  ErpCustomerId: null,
  LegalName: "Northwind Traders Ltd.",
  TaxId: "******5678",
  CountryCode: "DK",
  UpdatedAt: "2026-09-21T02:11:12Z",
});

const BLOCKED_2_PAYLOAD = JSON.stringify({
  AccountId: PRIMARY_SESSION_ID,
  ErpCustomerId: null,
  LegalName: "Northwind Traders Ltd.",
  TaxId: "******4321",
  CountryCode: "DK",
  UpdatedAt: "2026-09-21T02:12:05Z",
});

// ---------------------------------------------------------------------------
// 1. Canonical contract table (verbatim from CrmErpDemo.Contracts/Endpoints/*.cs)
// ---------------------------------------------------------------------------

export const CONTRACTS = {
  endpoints: [
    "CrmEndpoint",
    "DataPlatformEndpoint",
    "ErpEndpoint",
    "OrderProcessEndpoint",
    "UnroutedHubEndpoint",
  ],
  eventTypes: [
    {
      id: "CrmAccountCreated",
      namespace: "CrmErpDemo.Contracts.Events",
      description: "Published by CRM when an Account is created.",
      producers: ["CrmEndpoint"],
      consumers: ["ErpEndpoint", "UnroutedHubEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: "CountryCode",
      examplePayload: PRIMARY_PAYLOAD,
      properties: [
        { name: "AccountId", type: "string", isRequired: true },
        { name: "LegalName", type: "string", isRequired: true },
        { name: "TaxId", type: "string", isRequired: false },
        { name: "CountryCode", type: "string", isRequired: true },
        { name: "CreatedAt", type: "string", isRequired: false },
      ],
    },
    {
      id: "CrmAccountUpdated",
      namespace: "CrmErpDemo.Contracts.Events",
      description: "Published by CRM when an Account is updated.",
      producers: ["CrmEndpoint"],
      consumers: ["ErpEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: "CountryCode",
      examplePayload: BLOCKED_1_PAYLOAD,
      properties: [
        { name: "AccountId", type: "string", isRequired: true },
        { name: "LegalName", type: "string", isRequired: true },
        { name: "TaxId", type: "string", isRequired: false },
        { name: "CountryCode", type: "string", isRequired: true },
        { name: "UpdatedAt", type: "string", isRequired: false },
      ],
    },
    {
      id: "ErpCustomerCreated",
      namespace: "CrmErpDemo.Contracts.Events",
      description: "Published by ERP after creating a customer record.",
      producers: ["ErpEndpoint"],
      consumers: ["CrmEndpoint", "DataPlatformEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: null,
      examplePayload: null,
      properties: [
        { name: "AccountId", type: "string", isRequired: true },
        { name: "ErpCustomerId", type: "string", isRequired: true },
      ],
    },
    {
      id: "ErpStockReserved",
      namespace: "CrmErpDemo.Contracts.Events",
      description: "Published by ERP after reserving stock for a sales order.",
      producers: ["ErpEndpoint"],
      consumers: ["OrderProcessEndpoint"],
      sessionKeyProperty: "OrderId",
      routingKeyProperty: null,
      examplePayload: null,
      properties: [
        { name: "OrderId", type: "string", isRequired: true },
        { name: "AccountId", type: "string", isRequired: true },
      ],
    },
    {
      id: "IssueOrderInvoice",
      namespace: "CrmErpDemo.Contracts.Commands",
      description: "Command from OrderProcessEndpoint to ErpEndpoint to issue an order invoice.",
      producers: ["OrderProcessEndpoint"],
      consumers: ["ErpEndpoint"],
      sessionKeyProperty: "OrderId",
      routingKeyProperty: null,
      examplePayload: null,
      properties: [
        { name: "OrderId", type: "string", isRequired: true },
        { name: "AccountId", type: "string", isRequired: true },
      ],
    },
    {
      id: "OrderStatusChanged",
      namespace: "CrmErpDemo.Contracts.Events",
      description: "Published by OrderProcessEndpoint when a sales order advances state.",
      producers: ["OrderProcessEndpoint"],
      consumers: ["CrmEndpoint"],
      sessionKeyProperty: "OrderId",
      routingKeyProperty: null,
      examplePayload: null,
      properties: [
        { name: "OrderId", type: "string", isRequired: true },
        { name: "Status", type: "string", isRequired: true },
      ],
    },
  ],
};

// ---------------------------------------------------------------------------
// 2. Errors (aligned to the real consuming handlers)
// ---------------------------------------------------------------------------

const ERP_TIMEOUT_ERROR = {
  errorType: "TimeoutException",
  errorText:
    "System.TimeoutException: The ERP API did not answer within 30 s (POST /api/customers timed out).",
  exceptionStackTrace: [
    "System.TimeoutException: The ERP API did not answer within 30 s (POST /api/customers timed out).",
    "   at Erp.Adapter.Clients.ErpApiClient.CreateCustomerAsync(CreateCustomerRequest request, CancellationToken ct) in /src/Erp.Adapter/Clients/ErpApiClient.cs:line 84",
    "   at Erp.Adapter.Handlers.CrmAccountCreatedHandler.Handle(CrmAccountCreated message, IEventHandlerContext context, CancellationToken ct) in /src/Erp.Adapter/Handlers/CrmAccountCreatedHandler.cs:line 41",
    "   at NimBus.Core.Messages.StrictMessageHandler.HandleMessageAsync(IMessageContext messageContext, CancellationToken ct)",
  ].join("\n"),
  exceptionSource: "Erp.Adapter",
};

const ORDER_STORE_503_ERROR = {
  errorType: "HttpRequestException",
  errorText:
    "System.Net.Http.HttpRequestException: Order workflow store returned HTTP 503 Service Unavailable (PUT /api/orders/state).",
  exceptionStackTrace:
    "System.Net.Http.HttpRequestException: Response status code does not indicate success: 503 (Service Unavailable).\n   at OrderProcess.Adapter.Handlers.ErpStockReservedHandler.Handle(ErpStockReserved message, IEventHandlerContext context, CancellationToken ct)",
  exceptionSource: "OrderProcess.Adapter",
};

const UNROUTED_KEY_ERROR = {
  errorType: "RoutingKeyRejectedException",
  errorText:
    "CrmErpDemo.RegionalHub.RoutingKeyRejectedException: No regional hub claims routing key 'JP'.",
  exceptionStackTrace: "",
  exceptionSource: "RegionalHub.Adapter",
};

function buildMinuteSeries(nowMs, minutes, failedAtMinuteOffset) {
  const points = [];
  const base = Math.floor(nowMs / 60_000) * 60_000;
  for (let i = minutes - 1; i >= 0; i--) {
    const t = new Date(base - i * 60_000);
    const ts = t.toISOString().slice(0, 16);
    const wave = Math.round(18 + 6 * Math.sin(i * 0.35) + (i % 4));
    const failed = failedAtMinuteOffset[i] ?? 0;
    points.push({
      timestamp: ts,
      published: wave,
      handled: Math.max(0, wave - failed),
      failed,
    });
  }
  return points;
}

function buildHourlySeries(nowMs, hours, failedByHourAgo) {
  const points = [];
  const base = Math.floor(nowMs / 3_600_000) * 3_600_000;
  for (let i = hours - 1; i >= 0; i--) {
    const t = new Date(base - i * 3_600_000);
    const ts = t.toISOString().slice(0, 13);
    const published = Math.round(52 + 18 * Math.sin((i + 3) * 0.45) + (i % 7));
    const failed = failedByHourAgo[i] ?? 0;
    points.push({
      timestamp: ts,
      published,
      handled: Math.max(0, published - failed),
      failed,
    });
  }
  return points;
}

export function createMockData(mode = "incident") {
  const recovered = mode === "recovered";
  const nowIso = recovered ? RECOVERED_NOW_ISO : FROZEN_NOW_ISO;
  const nowMs = Date.parse(nowIso);

  const eventTypeById = Object.fromEntries(CONTRACTS.eventTypes.map((e) => [e.id, e]));

  // Primary event: CrmEndpoint -> ErpEndpoint (CrmAccountCreated, account-1042 Northwind Traders).
  const primaryFailedEvent = {
    updatedAt: "2026-09-21T02:10:34.618Z",
    enqueuedTimeUtc: "2026-09-21T02:10:04.120Z",
    eventId: PRIMARY_EVENT_ID,
    sessionId: PRIMARY_SESSION_ID,
    correlationId: "corr-1042-001",
    resolutionStatus: "Failed",
    endpointRole: "Subscriber",
    endpointId: PRIMARY_ENDPOINT_ID,
    retryCount: 3,
    retryLimit: 3,
    queueTimeMs: 42,
    processingTimeMs: 30456,
    messageType: "errorResponse",
    lastMessageId: "3d81f6a4-90e2-47c1-b512-4c9e0a1b2c02",
    originatingMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
    parentMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
    originatingFrom: PRIMARY_PUBLISHER_ID,
    eventTypeId: "CrmAccountCreated",
    to: "Resolver",
    from: PRIMARY_ENDPOINT_ID,
    pendingSubStatus: null,
    handoffReason: null,
    externalJobId: null,
    expectedBy: null,
    resubmitCount: 0,
    isReported: false,
    reportedBy: null,
    reportedAtUtc: null,
    ticketId: null,
    messageContent: {
      eventContent: {
        eventTypeId: "CrmAccountCreated",
        eventJson: PRIMARY_PAYLOAD,
      },
      errorContent: ERP_TIMEOUT_ERROR,
    },
  };

  const primaryRecoveredEvent = {
    ...primaryFailedEvent,
    updatedAt: "2026-09-21T02:18:10.420Z",
    resolutionStatus: "Completed",
    queueTimeMs: 38,
    processingTimeMs: 382,
    messageType: "resolutionResponse",
    lastMessageId: "5f92a7b6-b204-49e3-d734-6e0a2c3d4e04",
    parentMessageId: "4e8396a5-a1f3-48d2-c623-5d9f1b2c3d03",
    resubmitCount: 1,
    messageContent: {
      eventContent: {
        eventTypeId: "CrmAccountCreated",
        eventJson: PRIMARY_PAYLOAD,
      },
    },
  };

  const primaryEvent = recovered ? primaryRecoveredEvent : primaryFailedEvent;

  const primaryHistoryIncident = [
    {
      eventId: PRIMARY_EVENT_ID,
      messageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
      originatingMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
      from: PRIMARY_PUBLISHER_ID,
      to: PRIMARY_ENDPOINT_ID,
      originatingFrom: PRIMARY_PUBLISHER_ID,
      sessionId: PRIMARY_SESSION_ID,
      correlationId: "corr-1042-001",
      enqueuedTimeUtc: "2026-09-21T02:10:04.120Z",
      messageType: "eventRequest",
      endpointRole: "subscriber",
      endpointId: PRIMARY_ENDPOINT_ID,
      eventTypeId: "CrmAccountCreated",
      eventContent: PRIMARY_PAYLOAD,
    },
    {
      eventId: PRIMARY_EVENT_ID,
      messageId: "3d81f6a4-90e2-47c1-b512-4c9e0a1b2c02",
      originatingMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
      parentMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
      from: PRIMARY_ENDPOINT_ID,
      to: "Resolver",
      originatingFrom: PRIMARY_PUBLISHER_ID,
      sessionId: PRIMARY_SESSION_ID,
      correlationId: "corr-1042-001",
      enqueuedTimeUtc: "2026-09-21T02:10:34.618Z",
      messageType: "errorResponse",
      endpointRole: "subscriber",
      endpointId: PRIMARY_ENDPOINT_ID,
      eventTypeId: "CrmAccountCreated",
      errorContent: ERP_TIMEOUT_ERROR,
    },
  ];

  const primaryHistoryRecovered = [
    ...primaryHistoryIncident,
    {
      eventId: PRIMARY_EVENT_ID,
      messageId: "4e8396a5-a1f3-48d2-c623-5d9f1b2c3d03",
      originatingMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
      parentMessageId: "3d81f6a4-90e2-47c1-b512-4c9e0a1b2c02",
      from: "Manager",
      to: PRIMARY_ENDPOINT_ID,
      originatingFrom: PRIMARY_PUBLISHER_ID,
      sessionId: PRIMARY_SESSION_ID,
      correlationId: "corr-1042-001",
      enqueuedTimeUtc: "2026-09-21T02:18:10.000Z",
      messageType: "resubmissionRequest",
      endpointRole: "subscriber",
      endpointId: PRIMARY_ENDPOINT_ID,
      eventTypeId: "CrmAccountCreated",
      eventContent: PRIMARY_PAYLOAD,
    },
    {
      eventId: PRIMARY_EVENT_ID,
      messageId: "5f92a7b6-b204-49e3-d734-6e0a2c3d4e04",
      originatingMessageId: "2b70e5f3-89d1-46b0-a401-3b8d9f0a1b01",
      parentMessageId: "4e8396a5-a1f3-48d2-c623-5d9f1b2c3d03",
      from: PRIMARY_ENDPOINT_ID,
      to: "Resolver",
      originatingFrom: PRIMARY_PUBLISHER_ID,
      sessionId: PRIMARY_SESSION_ID,
      correlationId: "corr-1042-001",
      enqueuedTimeUtc: "2026-09-21T02:18:10.420Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: PRIMARY_ENDPOINT_ID,
      eventTypeId: "CrmAccountCreated",
    },
  ];

  const primaryAuditsIncident = [];
  const primaryAuditsRecovered = [
    {
      auditorName: "Alex Wilber",
      auditTimestamp: "2026-09-21T02:17:42.000Z",
      auditType: "comment",
      comment: "ERP connection pool recovered; resubmitting account #1042.",
    },
    {
      auditorName: "Alex Wilber",
      auditTimestamp: "2026-09-21T02:18:10.000Z",
      auditType: "resubmit",
      comment: "Resubmitted after ERP API timeout cleared.",
    },
  ];

  const primaryAuditSearchEntries = recovered
    ? [
        {
          eventId: PRIMARY_EVENT_ID,
          endpointId: PRIMARY_ENDPOINT_ID,
          eventTypeId: "CrmAccountCreated",
          auditorName: "Alex Wilber",
          auditTimestamp: "2026-09-21T02:18:10.000Z",
          auditType: "resubmit",
          comment: "Resubmitted after ERP API timeout cleared.",
          accessDenied: false,
          data: null,
          createdAt: "2026-09-21T02:18:10.000Z",
        },
        {
          eventId: PRIMARY_EVENT_ID,
          endpointId: PRIMARY_ENDPOINT_ID,
          eventTypeId: "CrmAccountCreated",
          auditorName: "Alex Wilber",
          auditTimestamp: "2026-09-21T02:17:42.000Z",
          auditType: "comment",
          comment: "ERP connection pool recovered; resubmitting account #1042.",
          accessDenied: false,
          data: null,
          createdAt: "2026-09-21T02:17:42.000Z",
        },
      ]
    : [];

  // Two deferred siblings on ErpEndpoint waiting behind account-1042.
  const blockedMessagesByKey = {
    [`${BLOCKED_1_EVENT_ID}/6a10c8d2-1042-41e0-9a11-111111111101`]: {
      eventId: BLOCKED_1_EVENT_ID,
      messageId: "6a10c8d2-1042-41e0-9a11-111111111101",
      originatingMessageId: "6a10c8d2-1042-41e0-9a11-111111111101",
      from: PRIMARY_PUBLISHER_ID,
      to: PRIMARY_ENDPOINT_ID,
      originatingFrom: PRIMARY_PUBLISHER_ID,
      sessionId: PRIMARY_SESSION_ID,
      enqueuedTimeUtc: "2026-09-21T02:11:12.340Z",
      messageType: "deferralResponse",
      endpointRole: "subscriber",
      endpointId: PRIMARY_ENDPOINT_ID,
      eventTypeId: "CrmAccountUpdated",
      eventContent: BLOCKED_1_PAYLOAD,
      errorContent: {
        errorText: `Session ${PRIMARY_SESSION_ID} is blocked by ${PRIMARY_EVENT_ID}`,
      },
    },
    [`${BLOCKED_2_EVENT_ID}/6a10c8d2-1042-41e0-9a11-111111111102`]: {
      eventId: BLOCKED_2_EVENT_ID,
      messageId: "6a10c8d2-1042-41e0-9a11-111111111102",
      originatingMessageId: "6a10c8d2-1042-41e0-9a11-111111111102",
      from: PRIMARY_PUBLISHER_ID,
      to: PRIMARY_ENDPOINT_ID,
      originatingFrom: PRIMARY_PUBLISHER_ID,
      sessionId: PRIMARY_SESSION_ID,
      enqueuedTimeUtc: "2026-09-21T02:12:05.810Z",
      messageType: "deferralResponse",
      endpointRole: "subscriber",
      endpointId: PRIMARY_ENDPOINT_ID,
      eventTypeId: "CrmAccountUpdated",
      eventContent: BLOCKED_2_PAYLOAD,
      errorContent: {
        errorText: `Session ${PRIMARY_SESSION_ID} is blocked by ${PRIMARY_EVENT_ID}`,
      },
    },
  };

  const blockedPage = recovered
    ? { items: [], total: 0 }
    : {
        items: [
          {
            eventId: BLOCKED_1_EVENT_ID,
            originatingId: "6a10c8d2-1042-41e0-9a11-111111111101",
            status: "Deferred",
          },
          {
            eventId: BLOCKED_2_EVENT_ID,
            originatingId: "6a10c8d2-1042-41e0-9a11-111111111102",
            status: "Deferred",
          },
        ],
        total: 2,
      };

  // OrderProcessEndpoint consumes ErpStockReserved (produced by ErpEndpoint).
  const orderFail1 = {
    updatedAt: "2026-09-21T01:48:19.205Z",
    enqueuedTimeUtc: "2026-09-21T01:48:17.100Z",
    eventId: ORDER_FAIL_1_EVENT_ID,
    sessionId: "order-8821",
    correlationId: "corr-ord-8821",
    resolutionStatus: "Failed",
    endpointRole: "Subscriber",
    endpointId: "OrderProcessEndpoint",
    retryCount: 3,
    retryLimit: 3,
    queueTimeMs: 31,
    processingTimeMs: 2074,
    messageType: "errorResponse",
    lastMessageId: "a12b34c5-2081-4001-8111-100000000001",
    originatingMessageId: "a12b34c5-2081-4001-8111-100000000001",
    originatingFrom: "ErpEndpoint",
    eventTypeId: "ErpStockReserved",
    to: "Resolver",
    from: "OrderProcessEndpoint",
    resubmitCount: 1,
    isReported: true,
    reportedBy: "Megan Bowen",
    reportedAtUtc: "2026-09-21T01:55:00.000Z",
    ticketId: "OPS-418",
    messageContent: {
      eventContent: {
        eventTypeId: "ErpStockReserved",
        eventJson: JSON.stringify({ OrderId: "order-8821", AccountId: "account-1045", Customer: "Contoso Ltd." }),
      },
      errorContent: ORDER_STORE_503_ERROR,
    },
  };

  const orderFail2 = {
    updatedAt: "2026-09-21T01:52:04.880Z",
    enqueuedTimeUtc: "2026-09-21T01:52:02.710Z",
    eventId: ORDER_FAIL_2_EVENT_ID,
    sessionId: "order-8824",
    correlationId: "corr-ord-8824",
    resolutionStatus: "Failed",
    endpointRole: "Subscriber",
    endpointId: "OrderProcessEndpoint",
    retryCount: 3,
    retryLimit: 3,
    queueTimeMs: 28,
    processingTimeMs: 2142,
    messageType: "errorResponse",
    lastMessageId: "a12b34c5-2081-4002-8111-100000000002",
    originatingMessageId: "a12b34c5-2081-4002-8111-100000000002",
    originatingFrom: "ErpEndpoint",
    eventTypeId: "ErpStockReserved",
    to: "Resolver",
    from: "OrderProcessEndpoint",
    resubmitCount: 0,
    isReported: true,
    reportedBy: "Megan Bowen",
    reportedAtUtc: "2026-09-21T01:55:00.000Z",
    ticketId: "OPS-418",
    messageContent: {
      eventContent: {
        eventTypeId: "ErpStockReserved",
        eventJson: JSON.stringify({ OrderId: "order-8824", AccountId: "account-1047", Customer: "Fabrikam Inc." }),
      },
      errorContent: ORDER_STORE_503_ERROR,
    },
  };

  // UnroutedHubEndpoint consumes unmatched CrmAccountCreated (produced by CrmEndpoint).
  // Dead-lettered immediately as a permanent failure — blocks zero sessions.
  const unroutedDlq = {
    updatedAt: "2026-09-21T00:34:11.410Z",
    enqueuedTimeUtc: "2026-09-21T00:34:11.290Z",
    eventId: UNROUTED_DLQ_EVENT_ID,
    sessionId: "account-1099",
    correlationId: "corr-1099-001",
    resolutionStatus: "DeadLettered",
    endpointRole: "Subscriber",
    endpointId: "UnroutedHubEndpoint",
    retryCount: 0,
    retryLimit: 0,
    queueTimeMs: 18,
    processingTimeMs: 102,
    messageType: "errorResponse",
    deadLetterReason: "Permanent failure: RoutingKeyRejectedException: No regional hub claims routing key 'JP'.",
    deadLetterErrorDescription: UNROUTED_KEY_ERROR.errorText,
    lastMessageId: "b23c45d6-3094-4001-9222-200000000001",
    originatingMessageId: "b23c45d6-3094-4001-9222-200000000001",
    originatingFrom: "CrmEndpoint",
    eventTypeId: "CrmAccountCreated",
    to: "Resolver",
    from: "UnroutedHubEndpoint",
    resubmitCount: 0,
    isReported: false,
    reportedBy: null,
    reportedAtUtc: null,
    ticketId: null,
    messageContent: {
      eventContent: {
        eventTypeId: "CrmAccountCreated",
        eventJson: JSON.stringify({
          AccountId: "account-1099",
          LegalName: "Adventure Works",
          TaxId: "******9012",
          CountryCode: "JP",
        }),
      },
      errorContent: UNROUTED_KEY_ERROR,
    },
  };

  // All unresolved failures (4 in incident mode, 3 after #1042 recovers).
  const unresolvedFailures = recovered
    ? [orderFail1, orderFail2, unroutedDlq]
    : [primaryFailedEvent, orderFail1, orderFail2, unroutedDlq];

  // Derived per-endpoint status counts (failedCount includes Failed + DeadLettered + Unsupported).
  const eventTimeByEndpoint = {
    CrmEndpoint: "2026-09-21T02:14:18.000Z",
    DataPlatformEndpoint: "2026-09-21T02:14:11.000Z",
    ErpEndpoint: recovered ? "2026-09-21T02:18:12.000Z" : "2026-09-21T02:12:05.810Z",
    OrderProcessEndpoint: "2026-09-21T02:13:52.000Z",
    UnroutedHubEndpoint: "2026-09-21T00:34:11.410Z",
  };

  const endpointStatusCounts = CONTRACTS.endpoints.map((endpointId) => {
    const epFailures = unresolvedFailures.filter((e) => e.endpointId === endpointId);
    const failedOnly = epFailures.filter((e) => e.resolutionStatus === "Failed").length;
    const deadletterCount = epFailures.filter((e) => e.resolutionStatus === "DeadLettered").length;
    const unsupportedCount = epFailures.filter((e) => e.resolutionStatus === "Unsupported").length;
    const deferredCount = endpointId === PRIMARY_ENDPOINT_ID && !recovered ? blockedPage.total : 0;
    const oldestFailureAt = epFailures.length
      ? epFailures.map((e) => e.updatedAt).sort()[0]
      : null;
    return {
      endpointId,
      subscriptionStatus: "active",
      storageStatus: "ok",
      eventTime: eventTimeByEndpoint[endpointId],
      oldestFailureAt,
      failedCount: failedOnly + deadletterCount + unsupportedCount,
      deferredCount,
      pendingCount: 0,
      unsupportedCount,
      deadletterCount,
    };
  });

  // Derived blocked sessions per endpoint: only retryable Failed events block their session
  // (a permanent DeadLettered failure blocks zero sessions).
  const blockedSessionsByEndpoint = Object.fromEntries(
    CONTRACTS.endpoints.map((endpointId) => {
      const blockingSessions = new Set(
        unresolvedFailures
          .filter((e) => e.endpointId === endpointId && e.resolutionStatus === "Failed")
          .map((e) => e.sessionId),
      );
      return [endpointId, blockingSessions.size];
    }),
  );

  const firingEndpoints = recovered ? [] : [PRIMARY_ENDPOINT_ID];

  const eventTypes = CONTRACTS.eventTypes.map((et) => ({
    id: et.id,
    name: et.id,
    description: et.description,
    namespace: et.namespace,
    properties: et.properties,
    examplePayload: et.examplePayload,
    producerCount: et.producers.length,
    consumerCount: et.consumers.length,
    producers: [...et.producers],
    consumers: [...et.consumers],
    sessionKeyProperty: et.sessionKeyProperty,
    routingKeyProperty: et.routingKeyProperty,
    consumerRouting: [],
  }));

  // Base 24h published counts per (producer, eventType), derived from CONTRACTS.
  const publishedCountsByType = {
    CrmAccountCreated: 312,
    CrmAccountUpdated: 528,
    ErpCustomerCreated: 311,
    ErpStockReserved: 184,
    IssueOrderInvoice: 182,
    OrderStatusChanged: 182,
  };

  // Derive failed rows in metricsOverview directly from unresolvedFailures.
  const failedMap = new Map();
  for (const f of unresolvedFailures) {
    const k = `${f.endpointId}::${f.eventTypeId}`;
    failedMap.set(k, (failedMap.get(k) ?? 0) + 1);
  }
  const metricsFailed = Array.from(failedMap.entries()).map(([k, count]) => {
    const [endpointId, eventTypeId] = k.split("::");
    return { endpointId, eventTypeId, count };
  });

  const metricsPublished = CONTRACTS.eventTypes.flatMap((et) =>
    et.producers.map((producer) => ({
      endpointId: producer,
      eventTypeId: et.id,
      count: publishedCountsByType[et.id],
    })),
  );

  // Derive handled counts per (consumer, eventType) strictly from CONTRACTS minus failed & deferred.
  const metricsHandled = CONTRACTS.eventTypes.flatMap((et) =>
    et.consumers.map((consumer) => {
      const failed = failedMap.get(`${consumer}::${et.id}`) ?? 0;
      const deferred =
        consumer === PRIMARY_ENDPOINT_ID && et.id === "CrmAccountUpdated" && !recovered
          ? blockedPage.total
          : 0;
      // UnroutedHubEndpoint only receives unmatched-country deliveries (1 in this window).
      const totalForConsumer =
        consumer === "UnroutedHubEndpoint" ? failed : publishedCountsByType[et.id];
      return {
        endpointId: consumer,
        eventTypeId: et.id,
        count: Math.max(0, totalForConsumer - failed - deferred),
      };
    }),
  );

  const metricsOverview = {
    published: metricsPublished,
    handled: metricsHandled,
    failed: metricsFailed,
  };

  const metricsLatency = {
    latencies: [
      {
        endpointId: "ErpEndpoint",
        eventTypeId: "CrmAccountCreated",
        queue: { count: 312, avgMs: 44, minMs: 12, maxMs: 165 },
        processing: { count: 312, avgMs: 392, minMs: 118, maxMs: 30456 },
      },
      {
        endpointId: "OrderProcessEndpoint",
        eventTypeId: "ErpStockReserved",
        queue: { count: 184, avgMs: 36, minMs: 9, maxMs: 120 },
        processing: { count: 184, avgMs: 540, minMs: 145, maxMs: 2142 },
      },
      {
        endpointId: "ErpEndpoint",
        eventTypeId: "CrmAccountUpdated",
        queue: { count: 526, avgMs: 39, minMs: 10, maxMs: 142 },
        processing: { count: 526, avgMs: 264, minMs: 84, maxMs: 610 },
      },
      {
        endpointId: "ErpEndpoint",
        eventTypeId: "IssueOrderInvoice",
        queue: { count: 182, avgMs: 32, minMs: 8, maxMs: 104 },
        processing: { count: 182, avgMs: 218, minMs: 72, maxMs: 520 },
      },
      {
        endpointId: "CrmEndpoint",
        eventTypeId: "ErpCustomerCreated",
        queue: { count: 311, avgMs: 28, minMs: 8, maxMs: 92 },
        processing: { count: 311, avgMs: 148, minMs: 62, maxMs: 390 },
      },
      {
        endpointId: "DataPlatformEndpoint",
        eventTypeId: "ErpCustomerCreated",
        queue: { count: 311, avgMs: 51, minMs: 14, maxMs: 188 },
        processing: { count: 311, avgMs: 196, minMs: 74, maxMs: 440 },
      },
      {
        endpointId: "CrmEndpoint",
        eventTypeId: "OrderStatusChanged",
        queue: { count: 182, avgMs: 24, minMs: 7, maxMs: 85 },
        processing: { count: 182, avgMs: 122, minMs: 54, maxMs: 310 },
      },
    ],
  };

  const hourly24 = buildHourlySeries(nowMs, 24, { 0: recovered ? 0 : 1, 1: 2, 2: 1 });
  const metricsTimeseries = { bucketSize: "hour", dataPoints: hourly24 };

  const metricsTimeseriesByEventtype = {
    bucketSize: "hour",
    series: CONTRACTS.eventTypes.map((et) => ({
      eventTypeId: et.id,
      total: publishedCountsByType[et.id],
      dataPoints: hourly24.map((p, idx) => ({
        timestamp: p.timestamp,
        published: Math.max(1, Math.round(publishedCountsByType[et.id] / 24) + (idx % 3)),
        handled: Math.max(1, Math.round(publishedCountsByType[et.id] / 24) + (idx % 3)),
        failed: 0,
      })),
    })),
  };

  // Failed histogram (24h hourly buckets derived directly from unresolvedFailures).
  const histStart = new Date(Math.floor(nowMs / 3_600_000) * 3_600_000 - 23 * 3_600_000);
  const histEnd = new Date(Math.floor(nowMs / 3_600_000) * 3_600_000 + 3_600_000);
  const histBuckets = [];
  for (let i = 0; i < 24; i++) {
    const start = new Date(histStart.getTime() + i * 3_600_000);
    const endMs = start.getTime() + 3_600_000;
    const inBucket = unresolvedFailures.filter((e) => {
      const t = Date.parse(e.updatedAt);
      return t >= start.getTime() && t < endMs;
    });
    const byEndpoint = {};
    for (const e of inBucket) {
      byEndpoint[e.endpointId] = (byEndpoint[e.endpointId] ?? 0) + 1;
    }
    histBuckets.push({
      start: start.toISOString(),
      failed: inBucket.filter((e) => e.resolutionStatus === "Failed").length,
      deadLettered: inBucket.filter((e) => e.resolutionStatus === "DeadLettered").length,
      unsupported: 0,
      byEndpoint,
    });
  }

  const failedHistogram = {
    bucketMinutes: 60,
    from: histStart.toISOString(),
    to: histEnd.toISOString(),
    buckets: histBuckets,
    totals: {
      failed: unresolvedFailures.filter((e) => e.resolutionStatus === "Failed").length,
      deadLettered: unresolvedFailures.filter((e) => e.resolutionStatus === "DeadLettered").length,
      unsupported: 0,
      byEndpoint: endpointStatusCounts
        .filter((e) => e.failedCount > 0)
        .map((e) => ({
          endpointId: e.endpointId,
          failed: e.failedCount - e.deadletterCount - e.unsupportedCount,
          deadLettered: e.deadletterCount,
          unsupported: e.unsupportedCount,
        })),
    },
    truncated: false,
    classificationsAvailable: false,
  };

  const toFailedRef = (ev) => ({
    eventId: ev.eventId,
    lastMessageId: ev.lastMessageId,
    endpointId: ev.endpointId,
    sessionId: ev.sessionId,
    eventTypeId: ev.eventTypeId,
    resolutionStatus: ev.resolutionStatus,
    updatedAt: ev.updatedAt,
    errorText: ev.messageContent?.errorContent?.errorText ?? ev.deadLetterErrorDescription,
    analysisState: "notAnalyzed",
    category: null,
    guidance: null,
    faultOrigin: null,
    isReported: ev.isReported,
    ticketId: ev.ticketId,
    reportedBy: ev.reportedBy,
    reportedAtUtc: ev.reportedAtUtc,
  });

  // Derive error groups directly from unresolvedFailures grouped by errorType.
  const groupsByError = new Map();
  for (const ev of unresolvedFailures) {
    const category = ev.messageContent?.errorContent?.errorType ?? "Error";
    if (!groupsByError.has(category)) groupsByError.set(category, []);
    groupsByError.get(category).push(ev);
  }
  const failedErrorGroups = {
    groups: Array.from(groupsByError.entries())
      .sort((a, b) => b[1].length - a[1].length || a[0].localeCompare(b[0]))
      .map(([category, evs]) => {
        const sorted = [...evs].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt));
        const endpoints = [...new Set(sorted.map((e) => e.endpointId))];
        const types = [...new Set(sorted.map((e) => e.eventTypeId))];
        const example = sorted[0].messageContent?.errorContent?.errorText ?? "";
        return {
          errorCategory: category,
          groupKey: category,
          label: category,
          coverage: null,
          count: sorted.length,
          endpoints,
          eventTypes: types,
          latestOccurrence: sorted[0].updatedAt,
          exampleErrorText: example,
          subGroups: [
            {
              normalizedPattern: example.replace(/^[A-Za-z0-9_.]+:\s*/, ""),
              coverage: null,
              count: sorted.length,
              endpoints,
              eventTypes: types,
              latestOccurrence: sorted[0].updatedAt,
              exampleErrorText: example,
              events: sorted.map(toFailedRef),
            },
          ],
        };
      }),
    total: unresolvedFailures.length,
    truncated: false,
    enrichment: "disabled",
    enrichmentLimit: 500,
    analysisAvailable: false,
    coverage: null,
  };

  // Access Control (Site roles + PII Reader + MCP workload key; Microsoft sample personas).
  const accessControlSite = {
    owners: ["alex.wilber@example.com"],
    contributors: ["megan.bowen@example.com", "agent:failure-triage"],
    readers: ["patti.fernandez@example.com", "oncall-team@example.com"],
    piiReaders: ["adele.vance@example.com"],
    labels: {
      "alex.wilber@example.com": "Alex Wilber (Platform Owner)",
      "megan.bowen@example.com": "Megan Bowen (Operations)",
      "agent:failure-triage": "Failure triage workload (MCP)",
      "patti.fernandez@example.com": "Patti Fernandez (CRM Adapter)",
      "oncall-team@example.com": "On-call read-only group",
      "adele.vance@example.com": "Adele Vance (Data Protection)",
    },
  };

  // Monitor feeds derived from endpointStatusCounts + blockedSessionsByEndpoint.
  const monitorFeedStatus = {
    environment: "Production",
    platformName: "CrmErpDemo.Contracts",
    serverTimeUtc: nowIso,
    generatedAtUtc: nowIso,
    stale: false,
    tokenAccess: false,
    endpoints: endpointStatusCounts.map((status) => ({
      status,
      blockedSessionCount: blockedSessionsByEndpoint[status.endpointId],
      heartbeat: {
        liveness: "alive",
        lastAnsweredUtc: new Date(nowMs - 14_000).toISOString(),
      },
      acknowledgement:
        status.endpointId === "OrderProcessEndpoint"
          ? {
              endpointId: "OrderProcessEndpoint",
              acknowledgementId: "ack-ord-418",
              reason: "Tracked in OPS-418 (order workflow store maintenance)",
              acknowledgedBy: "Megan Bowen",
              acknowledgedAt: "2026-09-21T01:55:12.000Z",
              expiresAt: "2026-09-21T05:55:12.000Z",
              failedCountAtAcknowledgement: 2,
            }
          : null,
      alertRuleFiring: firingEndpoints.includes(status.endpointId),
    })),
  };

  const lastHourPoints = buildMinuteSeries(nowMs, 60, { 4: recovered ? 0 : 1, 22: 1, 26: 1 });
  const monitorFeedMetrics = {
    generatedAtUtc: nowIso,
    stale: false,
    lastHour: lastHourPoints,
    fleet: {
      published: 1218,
      handled: recovered ? 1216 : 1215,
      failed: recovered ? 2 : 3,
      queue: { count: 1218, avgMs: 39, minMs: 8, maxMs: 165 },
      processing: { count: 1218, avgMs: 248, minMs: 62, maxMs: 30456 },
    },
    endpoints: [
      {
        endpointId: "ErpEndpoint",
        counts: {
          published: 214,
          handled: recovered ? 482 : 481,
          failed: recovered ? 0 : 1,
          queue: { count: 482, avgMs: 42, minMs: 12, maxMs: 165 },
          processing: { count: 482, avgMs: 410, minMs: 90, maxMs: 30456 },
        },
      },
      {
        endpointId: "OrderProcessEndpoint",
        counts: {
          published: 192,
          handled: 96,
          failed: 2,
          queue: { count: 98, avgMs: 35, minMs: 10, maxMs: 120 },
          processing: { count: 98, avgMs: 520, minMs: 145, maxMs: 2142 },
        },
      },
      {
        endpointId: "CrmEndpoint",
        counts: {
          published: 486,
          handled: 268,
          failed: 0,
          queue: { count: 268, avgMs: 26, minMs: 8, maxMs: 92 },
          processing: { count: 268, avgMs: 138, minMs: 54, maxMs: 390 },
        },
      },
      {
        endpointId: "DataPlatformEndpoint",
        counts: {
          published: 0,
          handled: 214,
          failed: 0,
          queue: { count: 214, avgMs: 48, minMs: 14, maxMs: 188 },
          processing: { count: 214, avgMs: 192, minMs: 74, maxMs: 440 },
        },
      },
      {
        endpointId: "UnroutedHubEndpoint",
        counts: {
          published: 0,
          handled: 0,
          failed: 0,
          queue: { count: 1, avgMs: 18, minMs: 18, maxMs: 18 },
          processing: { count: 1, avgMs: 102, minMs: 102, maxMs: 102 },
        },
      },
    ],
  };

  const monitorFeedHistory = {
    generatedAtUtc: nowIso,
    stale: false,
    lastThreeDays: buildHourlySeries(nowMs, 72, { 0: recovered ? 0 : 1, 1: 2, 2: 1 }),
    latencyLastDay: null,
    endpoints: [
      { endpointId: "ErpEndpoint", processing: { count: 4820, avgMs: 240, minMs: 80, maxMs: 980 } },
      { endpointId: "OrderProcessEndpoint", processing: { count: 1420, avgMs: 310, minMs: 120, maxMs: 840 } },
      { endpointId: "CrmEndpoint", processing: { count: 3120, avgMs: 135, minMs: 50, maxMs: 410 } },
      { endpointId: "DataPlatformEndpoint", processing: { count: 2480, avgMs: 185, minMs: 70, maxMs: 450 } },
      { endpointId: "UnroutedHubEndpoint", processing: { count: 12, avgMs: 95, minMs: 45, maxMs: 180 } },
    ],
  };

  // Recent messages for Flow live feed (every direction obeys CONTRACTS).
  const liveMessages = [
    {
      eventId: "8f10a101-1047-4c1a-9a01-000000001047",
      messageId: "m-1047-001",
      originatingMessageId: "m-1047-000",
      from: "OrderProcessEndpoint",
      to: "ErpEndpoint",
      originatingFrom: "OrderProcessEndpoint",
      sessionId: "order-8819",
      enqueuedTimeUtc: "2026-09-21T02:14:21.400Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "ErpEndpoint",
      eventTypeId: "IssueOrderInvoice",
    },
    {
      eventId: "8f10a101-1043-4c1a-9a01-000000001043",
      messageId: "m-1043-002",
      originatingMessageId: "m-1043-001",
      from: "CrmEndpoint",
      to: "ErpEndpoint",
      originatingFrom: "CrmEndpoint",
      sessionId: "account-1043",
      enqueuedTimeUtc: "2026-09-21T02:14:15.120Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "ErpEndpoint",
      eventTypeId: "CrmAccountUpdated",
    },
    {
      eventId: "8f10a101-1044-4c1a-9a01-000000001044",
      messageId: "m-1044-002",
      originatingMessageId: "m-1044-001",
      from: "ErpEndpoint",
      to: "DataPlatformEndpoint",
      originatingFrom: "ErpEndpoint",
      sessionId: "account-1044",
      enqueuedTimeUtc: "2026-09-21T02:13:58.740Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "DataPlatformEndpoint",
      eventTypeId: "ErpCustomerCreated",
    },
    ...(recovered
      ? [primaryHistoryRecovered[3], primaryHistoryRecovered[2]]
      : [
          blockedMessagesByKey[`${BLOCKED_2_EVENT_ID}/6a10c8d2-1042-41e0-9a11-111111111102`],
          blockedMessagesByKey[`${BLOCKED_1_EVENT_ID}/6a10c8d2-1042-41e0-9a11-111111111101`],
          primaryHistoryIncident[1],
          primaryHistoryIncident[0],
        ]),
    {
      eventId: "8f10a101-1041-4c1a-9a01-000000001041",
      messageId: "m-1041-002",
      originatingMessageId: "m-1041-001",
      from: "OrderProcessEndpoint",
      to: "CrmEndpoint",
      originatingFrom: "OrderProcessEndpoint",
      sessionId: "order-8818",
      enqueuedTimeUtc: "2026-09-21T02:09:41.050Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "CrmEndpoint",
      eventTypeId: "OrderStatusChanged",
    },
  ];

  const dataset = {
    mode,
    nowIso,
    eventTypeById,
    appStats: {
      env: "Production",
      nimbusVersion: "5.15.1",
      platformName: "CrmErpDemo.Contracts",
      platformVersion: "5.15.1",
      storageProvider: "SQL Server",
      ticketLinkTemplate: "https://issues.example.com/browse/{ticket}",
    },
    accessMe: {
      name: "Alex Wilber",
      email: "alex.wilber@example.com",
      siteRole: "owner",
      isPiiReader: false,
      canManageAccessControl: true,
      endpointRoles: [
        { endpointId: "CrmEndpoint", role: "owner" },
        { endpointId: "ErpEndpoint", role: "owner" },
      ],
    },
    authMe: {
      isAuthenticated: true,
      email: "alex.wilber@example.com",
      displayName: "Alex Wilber",
    },
    me: {
      name: "Alex Wilber",
    },
    approvalsPending: {
      items: [],
      pending: 0,
      mcpEnabled: true,
    },
    simulationStatus: {
      allowed: false,
      blockedReason: "production",
      environment: "Production",
      productionNames: ["prod", "production", "prd", "live"],
      allowedEnvironments: [],
      enabled: false,
      state: "idle",
      startedAt: null,
      autoStopAt: null,
      capped: false,
      maxRateCeilingPerMinute: 60,
      sessionPrefix: "sim-",
      settings: null,
      config: null,
      counters: null,
      recent: [],
      endpoints: [],
    },
    costStatus: {
      enabled: false,
      configured: false,
      cacheTtlHours: 24,
      resourceGroupName: null,
    },
    anomalies: {
      windowMinutes: 5,
      hasCritical: false,
      anomalies: [],
    },
    endpointIds: CONTRACTS.endpoints,
    endpointStatusCounts,
    firingEndpoints,
    eventTypes,
    metadataByEndpoint: Object.fromEntries(
      CONTRACTS.endpoints.map((id) => [
        id,
        {
          id,
          endpointOwner: "Alex Wilber",
          endpointOwnerTeam: "Contoso Integration Platform",
          endpointOwnerEmail: "platform@example.com",
          technicalContacts: [],
          subscriptionStatus: "active",
          sourceSystem: id.replace(/Endpoint$/, ""),
          repositoryUrl: null,
          ticketLinkTemplate: null,
          adapterMcpUrl: null,
          recordBindings: [],
          correctionSettings: [],
          approvalExpiryHours: 72,
        },
      ]),
    ),
    eventsByKey: {
      [`${PRIMARY_ENDPOINT_ID}/${PRIMARY_EVENT_ID}`]: primaryEvent,
      [`OrderProcessEndpoint/${ORDER_FAIL_1_EVENT_ID}`]: orderFail1,
      [`OrderProcessEndpoint/${ORDER_FAIL_2_EVENT_ID}`]: orderFail2,
      [`UnroutedHubEndpoint/${UNROUTED_DLQ_EVENT_ID}`]: unroutedDlq,
    },
    historyByKey: {
      [`${PRIMARY_ENDPOINT_ID}/${PRIMARY_EVENT_ID}`]: recovered
        ? primaryHistoryRecovered
        : primaryHistoryIncident,
    },
    auditsByEventId: {
      [PRIMARY_EVENT_ID]: recovered ? primaryAuditsRecovered : primaryAuditsIncident,
    },
    auditSearchByEventId: {
      [PRIMARY_EVENT_ID]: primaryAuditSearchEntries,
    },
    blockedByKey: {
      [`${PRIMARY_ENDPOINT_ID}/${PRIMARY_SESSION_ID}`]: blockedPage,
    },
    blockedMessagesByKey,
    sessionsBatchByEndpoint: {
      ErpEndpoint: [
        {
          sessionId: PRIMARY_SESSION_ID,
          pendingEvents: [],
          deferredEvents: recovered ? [] : [BLOCKED_1_EVENT_ID, BLOCKED_2_EVENT_ID],
        },
      ],
      OrderProcessEndpoint: [
        { sessionId: "order-8821", pendingEvents: [], deferredEvents: [] },
        { sessionId: "order-8824", pendingEvents: [], deferredEvents: [] },
      ],
      UnroutedHubEndpoint: [
        { sessionId: "account-1099", pendingEvents: [], deferredEvents: [] },
      ],
    },
    failedHistogram,
    failedSearch: {
      events: unresolvedFailures,
      continuationToken: null,
    },
    failedErrorGroups,
    metricsOverview,
    metricsLatency,
    metricsTimeseries,
    metricsTimeseriesByEventtype,
    accessControlSite,
    accessControlByEndpoint: {
      ErpEndpoint: {
        owners: ["alex.wilber@example.com"],
        contributors: ["megan.bowen@example.com"],
        readers: ["patti.fernandez@example.com"],
        piiReaders: [],
        labels: accessControlSite.labels,
      },
    },
    monitorFeedStatus,
    monitorFeedMetrics,
    monitorFeedHistory,
    liveMessages,
  };

  assertConsistency(dataset);
  return dataset;
}

// ---------------------------------------------------------------------------
// 3. Built-in consistency checks (fail hard if any screen or contract disagrees)
// ---------------------------------------------------------------------------

export function assertConsistency(data) {
  const byType = Object.fromEntries(CONTRACTS.eventTypes.map((e) => [e.id, e]));

  // Every unresolved failure must match its contract's declared producer and consumer.
  for (const ev of data.failedSearch.events) {
    const spec = byType[ev.eventTypeId];
    if (!spec) throw new Error(`Unknown eventTypeId in failure: ${ev.eventTypeId}`);
    if (!spec.consumers.includes(ev.endpointId)) {
      throw new Error(
        `Contract direction mismatch: ${ev.endpointId} does not consume ${ev.eventTypeId} (consumers: ${spec.consumers.join(", ")})`,
      );
    }
    if (!spec.producers.includes(ev.originatingFrom)) {
      throw new Error(
        `Contract direction mismatch: ${ev.originatingFrom} does not produce ${ev.eventTypeId} (producers: ${spec.producers.join(", ")})`,
      );
    }
  }

  // Every live message must reference a declared producer and consumer.
  for (const msg of data.liveMessages) {
    const spec = byType[msg.eventTypeId];
    if (!spec) throw new Error(`Unknown eventTypeId in liveMessages: ${msg.eventTypeId}`);
    if (!spec.consumers.includes(msg.endpointId)) {
      throw new Error(`liveMessages endpoint ${msg.endpointId} does not consume ${msg.eventTypeId}`);
    }
    if (!spec.producers.includes(msg.originatingFrom)) {
      throw new Error(`liveMessages originatingFrom ${msg.originatingFrom} does not produce ${msg.eventTypeId}`);
    }
  }

  // Every DeadLettered-only endpoint must block zero sessions.
  for (const ep of data.monitorFeedStatus.endpoints) {
    const s = ep.status;
    if (s.failedCount > 0 && s.failedCount === s.deadletterCount && ep.blockedSessionCount !== 0) {
      throw new Error(
        `Dead-lettered-only endpoint ${s.endpointId} must block 0 sessions (got ${ep.blockedSessionCount})`,
      );
    }
  }

  // Cross-view failed totals MUST agree across Sidebar, Endpoints, Failed, Monitor, and Metrics.
  const sidebarFailed = data.endpointStatusCounts.reduce((acc, e) => acc + e.failedCount, 0);
  const failedSearchCount = data.failedSearch.events.length;
  const failedHistogramTotal =
    data.failedHistogram.totals.failed +
    data.failedHistogram.totals.deadLettered +
    data.failedHistogram.totals.unsupported;
  const failedGroupsTotal = data.failedErrorGroups.total;
  const monitorUnresolved = data.monitorFeedStatus.endpoints.reduce(
    (acc, e) => acc + e.status.failedCount,
    0,
  );
  const metricsFailedTotal = data.metricsOverview.failed.reduce((acc, r) => acc + r.count, 0);

  const totals = {
    sidebarFailed,
    failedSearchCount,
    failedHistogramTotal,
    failedGroupsTotal,
    monitorUnresolved,
    metricsFailedTotal,
  };
  const unique = new Set(Object.values(totals));
  if (unique.size !== 1) {
    throw new Error(`Inconsistent failed totals in mode "${data.mode}": ${JSON.stringify(totals)}`);
  }

  // Deferred totals must agree across Endpoints, Monitor, and Blocked tab.
  const endpointsDeferred = data.endpointStatusCounts.reduce((acc, e) => acc + e.deferredCount, 0);
  const monitorDeferred = data.monitorFeedStatus.endpoints.reduce(
    (acc, e) => acc + e.status.deferredCount,
    0,
  );
  const blockedTotal = data.blockedByKey[`${PRIMARY_ENDPOINT_ID}/${PRIMARY_SESSION_ID}`].total;
  if (endpointsDeferred !== monitorDeferred || endpointsDeferred !== blockedTotal) {
    throw new Error(
      `Inconsistent deferred totals in mode "${data.mode}": endpoints=${endpointsDeferred} monitor=${monitorDeferred} blocked=${blockedTotal}`,
    );
  }
}
