// Single source of truth for the neutral CRM/ERP demo dataset (v5.15.1).
// Every response shape matches src/NimBus.WebApp/api-spec.yaml at tag v5.15.1.
// Uses Microsoft sample company and persona names with example.com addresses.
// Counts across endpoints, failed messages, metrics, monitor, and flow are derived
// from the same underlying events and endpoints so every number agrees.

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
const PARTNER_DLQ_EVENT_ID = "4e82d910-3094-4f1c-a723-6d1e8b5c2a09";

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

const BILLING_503_ERROR = {
  errorType: "HttpRequestException",
  errorText:
    "System.Net.Http.HttpRequestException: Billing gateway returned HTTP 503 Service Unavailable (POST /api/invoices).",
  exceptionStackTrace:
    "System.Net.Http.HttpRequestException: Response status code does not indicate success: 503 (Service Unavailable).\n   at OrderProcess.Adapter.Handlers.IssueOrderInvoiceHandler.Handle(IssueOrderInvoice message, IEventHandlerContext context, CancellationToken ct)",
  exceptionSource: "OrderProcess.Adapter",
};

const PARTNER_SCHEMA_ERROR = {
  errorType: "ValidationException",
  errorText:
    "System.ComponentModel.DataAnnotations.ValidationException: The CountryCode field is required.",
  exceptionStackTrace: "",
  exceptionSource: "PartnerPortal.Adapter",
};

const ENDPOINT_IDS = [
  "CrmEndpoint",
  "DataPlatformEndpoint",
  "ErpEndpoint",
  "OrderProcessEndpoint",
  "PartnerPortalEndpoint",
];

function buildEventTypes() {
  return [
    {
      id: "CrmAccountCreated",
      name: "CrmAccountCreated",
      description: "Published by CRM when an Account is created.",
      namespace: "CrmErpDemo.Contracts.Events",
      properties: [
        { name: "AccountId", type: "string", isRequired: true },
        { name: "LegalName", type: "string", isRequired: true },
        { name: "TaxId", type: "string", isRequired: false },
        { name: "CountryCode", type: "string", isRequired: true },
        { name: "CreatedAt", type: "string", isRequired: false },
      ],
      examplePayload: PRIMARY_PAYLOAD,
      producerCount: 1,
      consumerCount: 1,
      producers: ["CrmEndpoint"],
      consumers: ["ErpEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: "CountryCode",
      consumerRouting: [],
    },
    {
      id: "CrmAccountUpdated",
      name: "CrmAccountUpdated",
      description: "Published by CRM when an Account is updated.",
      namespace: "CrmErpDemo.Contracts.Events",
      properties: [
        { name: "AccountId", type: "string", isRequired: true },
        { name: "LegalName", type: "string", isRequired: true },
        { name: "TaxId", type: "string", isRequired: false },
        { name: "CountryCode", type: "string", isRequired: true },
        { name: "UpdatedAt", type: "string", isRequired: false },
      ],
      examplePayload: BLOCKED_1_PAYLOAD,
      producerCount: 1,
      consumerCount: 1,
      producers: ["CrmEndpoint"],
      consumers: ["ErpEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: "CountryCode",
      consumerRouting: [],
    },
    {
      id: "ErpCustomerCreated",
      name: "ErpCustomerCreated",
      description: "Published by ERP after creating a customer record.",
      namespace: "CrmErpDemo.Contracts.Events",
      properties: [
        { name: "AccountId", type: "string", isRequired: true },
        { name: "ErpCustomerId", type: "string", isRequired: true },
      ],
      examplePayload: null,
      producerCount: 1,
      consumerCount: 2,
      producers: ["ErpEndpoint"],
      consumers: ["CrmEndpoint", "DataPlatformEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: null,
      consumerRouting: [],
    },
    {
      id: "IssueOrderInvoice",
      name: "IssueOrderInvoice",
      description: "Command to issue an invoice for a confirmed order.",
      namespace: "CrmErpDemo.Contracts.Commands",
      properties: [
        { name: "OrderId", type: "string", isRequired: true },
        { name: "AccountId", type: "string", isRequired: true },
      ],
      examplePayload: null,
      producerCount: 1,
      consumerCount: 1,
      producers: ["ErpEndpoint"],
      consumers: ["OrderProcessEndpoint"],
      sessionKeyProperty: "AccountId",
      routingKeyProperty: null,
      consumerRouting: [],
    },
    {
      id: "PartnerLeadSubmitted",
      name: "PartnerLeadSubmitted",
      description: "CloudEvents lead submission from an external partner.",
      namespace: "CrmErpDemo.Contracts.Events",
      properties: [
        { name: "LeadId", type: "string", isRequired: true },
        { name: "CountryCode", type: "string", isRequired: true },
      ],
      examplePayload: null,
      producerCount: 1,
      consumerCount: 1,
      producers: ["PartnerPortalEndpoint"],
      consumers: ["CrmEndpoint"],
      sessionKeyProperty: "LeadId",
      routingKeyProperty: "CountryCode",
      consumerRouting: [],
    },
  ];
}

function buildMinuteSeries(nowMs, minutes, failedAtMinuteOffset) {
  const points = [];
  const base = Math.floor(nowMs / 60_000) * 60_000;
  for (let i = minutes - 1; i >= 0; i--) {
    const t = new Date(base - i * 60_000);
    const ts = t.toISOString().slice(0, 16); // YYYY-MM-DDTHH:mm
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
    const ts = t.toISOString().slice(0, 13); // YYYY-MM-DDTHH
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
          data: '{"messageId":"3d81f6a4-90e2-47c1-b512-4c9e0a1b2c02"}',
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
    eventTypeId: "IssueOrderInvoice",
    to: "Resolver",
    from: "OrderProcessEndpoint",
    resubmitCount: 1,
    isReported: true,
    reportedBy: "Megan Bowen",
    reportedAtUtc: "2026-09-21T01:55:00.000Z",
    ticketId: "OPS-418",
    messageContent: {
      eventContent: {
        eventTypeId: "IssueOrderInvoice",
        eventJson: JSON.stringify({ OrderId: "ORD-8821", AccountId: "account-1045", Customer: "Contoso Ltd." }),
      },
      errorContent: BILLING_503_ERROR,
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
    eventTypeId: "IssueOrderInvoice",
    to: "Resolver",
    from: "OrderProcessEndpoint",
    resubmitCount: 0,
    isReported: true,
    reportedBy: "Megan Bowen",
    reportedAtUtc: "2026-09-21T01:55:00.000Z",
    ticketId: "OPS-418",
    messageContent: {
      eventContent: {
        eventTypeId: "IssueOrderInvoice",
        eventJson: JSON.stringify({ OrderId: "ORD-8824", AccountId: "account-1047", Customer: "Fabrikam Inc." }),
      },
      errorContent: BILLING_503_ERROR,
    },
  };

  const partnerDlq = {
    updatedAt: "2026-09-21T00:34:11.410Z",
    enqueuedTimeUtc: "2026-09-21T00:34:11.290Z",
    eventId: PARTNER_DLQ_EVENT_ID,
    sessionId: "lead-5509",
    correlationId: "corr-lead-5509",
    resolutionStatus: "DeadLettered",
    endpointRole: "Subscriber",
    endpointId: "PartnerPortalEndpoint",
    retryCount: 0,
    retryLimit: 0,
    queueTimeMs: 18,
    processingTimeMs: 102,
    messageType: "errorResponse",
    deadLetterReason: "Permanent failure: ValidationException: The CountryCode field is required.",
    deadLetterErrorDescription:
      "System.ComponentModel.DataAnnotations.ValidationException: The CountryCode field is required.",
    lastMessageId: "b23c45d6-3094-4001-9222-200000000001",
    originatingMessageId: "b23c45d6-3094-4001-9222-200000000001",
    originatingFrom: "PartnerPortalEndpoint",
    eventTypeId: "PartnerLeadSubmitted",
    to: "Resolver",
    from: "PartnerPortalEndpoint",
    resubmitCount: 0,
    isReported: false,
    reportedBy: null,
    reportedAtUtc: null,
    ticketId: null,
    messageContent: {
      eventContent: {
        eventTypeId: "PartnerLeadSubmitted",
        eventJson: JSON.stringify({ LeadId: "lead-5509", Company: "Adventure Works", CountryCode: "" }),
      },
      errorContent: PARTNER_SCHEMA_ERROR,
    },
  };

  // All unresolved failures (4 in incident mode, 3 after #1042 recovers).
  const unresolvedFailures = recovered
    ? [orderFail1, orderFail2, partnerDlq]
    : [primaryFailedEvent, orderFail1, orderFail2, partnerDlq];

  // EndpointStatusCount.failedCount includes Failed + DeadLettered + Unsupported
  // (matching Mapper.EndpointStatusCountFromEndpointStateCount on the server).
  const endpointStatusCounts = ENDPOINT_IDS.map((endpointId) => {
    const epFailures = unresolvedFailures.filter((e) => e.endpointId === endpointId);
    const failedCount = epFailures.filter((e) => e.resolutionStatus === "Failed").length;
    const deadletterCount = epFailures.filter((e) => e.resolutionStatus === "DeadLettered").length;
    const unsupportedCount = epFailures.filter((e) => e.resolutionStatus === "Unsupported").length;
    const deferredCount = endpointId === PRIMARY_ENDPOINT_ID && !recovered ? blockedPage.total : 0;
    const oldestFailureAt = epFailures.length
      ? epFailures
          .map((e) => e.updatedAt)
          .sort()[0]
      : null;
    const eventTimeByEndpoint = {
      CrmEndpoint: "2026-09-21T02:14:18.000Z",
      DataPlatformEndpoint: "2026-09-21T02:14:11.000Z",
      ErpEndpoint: recovered ? "2026-09-21T02:18:12.000Z" : "2026-09-21T02:12:05.810Z",
      OrderProcessEndpoint: "2026-09-21T02:13:52.000Z",
      PartnerPortalEndpoint: "2026-09-21T02:11:40.000Z",
    };
    return {
      endpointId,
      subscriptionStatus: "active",
      storageStatus: "ok",
      eventTime: eventTimeByEndpoint[endpointId],
      oldestFailureAt,
      failedCount: failedCount + deadletterCount + unsupportedCount,
      deferredCount,
      pendingCount: 0,
      unsupportedCount,
      deadletterCount,
    };
  });

  const firingEndpoints = recovered ? [] : [PRIMARY_ENDPOINT_ID];
  const eventTypes = buildEventTypes();

  // Metrics overview (24h window) — numbers agree with unresolved failures (4 total failed).
  const metricsOverview = {
    published: [
      { endpointId: "CrmEndpoint", eventTypeId: "CrmAccountCreated", count: 312 },
      { endpointId: "CrmEndpoint", eventTypeId: "CrmAccountUpdated", count: 528 },
      { endpointId: "ErpEndpoint", eventTypeId: "ErpCustomerCreated", count: 311 },
      { endpointId: "ErpEndpoint", eventTypeId: "IssueOrderInvoice", count: 184 },
      { endpointId: "PartnerPortalEndpoint", eventTypeId: "PartnerLeadSubmitted", count: 89 },
    ],
    handled: [
      { endpointId: "ErpEndpoint", eventTypeId: "CrmAccountCreated", count: recovered ? 312 : 311 },
      { endpointId: "ErpEndpoint", eventTypeId: "CrmAccountUpdated", count: recovered ? 528 : 526 },
      { endpointId: "CrmEndpoint", eventTypeId: "ErpCustomerCreated", count: 311 },
      { endpointId: "DataPlatformEndpoint", eventTypeId: "ErpCustomerCreated", count: 311 },
      { endpointId: "OrderProcessEndpoint", eventTypeId: "IssueOrderInvoice", count: 182 },
      { endpointId: "CrmEndpoint", eventTypeId: "PartnerLeadSubmitted", count: 88 },
    ],
    failed: [
      ...(recovered ? [] : [{ endpointId: "ErpEndpoint", eventTypeId: "CrmAccountCreated", count: 1 }]),
      { endpointId: "OrderProcessEndpoint", eventTypeId: "IssueOrderInvoice", count: 2 },
      { endpointId: "PartnerPortalEndpoint", eventTypeId: "PartnerLeadSubmitted", count: 1 },
    ],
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
        eventTypeId: "IssueOrderInvoice",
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
        eventTypeId: "PartnerLeadSubmitted",
        queue: { count: 89, avgMs: 24, minMs: 7, maxMs: 85 },
        processing: { count: 89, avgMs: 122, minMs: 54, maxMs: 310 },
      },
    ],
  };

  const hourly24 = buildHourlySeries(nowMs, 24, { 0: recovered ? 0 : 1, 1: 2, 2: 1 });
  const metricsTimeseries = { bucketSize: "hour", dataPoints: hourly24 };

  const metricsTimeseriesByEventtype = {
    bucketSize: "hour",
    series: [
      {
        eventTypeId: "CrmAccountUpdated",
        total: 528,
        dataPoints: hourly24.map((p, idx) => ({
          timestamp: p.timestamp,
          published: 20 + (idx % 5),
          handled: 20 + (idx % 5),
          failed: 0,
        })),
      },
      {
        eventTypeId: "CrmAccountCreated",
        total: 312,
        dataPoints: hourly24.map((p, idx) => ({
          timestamp: p.timestamp,
          published: 12 + (idx % 3),
          handled: 12 + (idx % 3) - (idx === 23 && !recovered ? 1 : 0),
          failed: idx === 23 && !recovered ? 1 : 0,
        })),
      },
      {
        eventTypeId: "ErpCustomerCreated",
        total: 311,
        dataPoints: hourly24.map((p, idx) => ({
          timestamp: p.timestamp,
          published: 12 + (idx % 3),
          handled: 24 + (idx % 5),
          failed: 0,
        })),
      },
      {
        eventTypeId: "IssueOrderInvoice",
        total: 184,
        dataPoints: hourly24.map((p, idx) => ({
          timestamp: p.timestamp,
          published: 7 + (idx % 3),
          handled: 7 + (idx % 3) - (idx === 22 ? 2 : 0),
          failed: idx === 22 ? 2 : 0,
        })),
      },
      {
        eventTypeId: "PartnerLeadSubmitted",
        total: 89,
        dataPoints: hourly24.map((p, idx) => ({
          timestamp: p.timestamp,
          published: 3 + (idx % 2),
          handled: 3 + (idx % 2) - (idx === 21 ? 1 : 0),
          failed: idx === 21 ? 1 : 0,
        })),
      },
    ],
  };

  // Failed histogram (24h hourly buckets matching unresolvedFailures).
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

  const failedErrorGroups = {
    groups: [
      {
        errorCategory: "HttpRequestException",
        groupKey: "HttpRequestException",
        label: "HttpRequestException",
        coverage: null,
        count: 2,
        endpoints: ["OrderProcessEndpoint"],
        eventTypes: ["IssueOrderInvoice"],
        latestOccurrence: orderFail2.updatedAt,
        exampleErrorText: BILLING_503_ERROR.errorText,
        subGroups: [
          {
            normalizedPattern: "Billing gateway returned HTTP 503 Service Unavailable (POST /api/invoices).",
            coverage: null,
            count: 2,
            endpoints: ["OrderProcessEndpoint"],
            eventTypes: ["IssueOrderInvoice"],
            latestOccurrence: orderFail2.updatedAt,
            exampleErrorText: BILLING_503_ERROR.errorText,
            events: [toFailedRef(orderFail2), toFailedRef(orderFail1)],
          },
        ],
      },
      ...(recovered
        ? []
        : [
            {
              errorCategory: "TimeoutException",
              groupKey: "TimeoutException",
              label: "TimeoutException",
              coverage: null,
              count: 1,
              endpoints: ["ErpEndpoint"],
              eventTypes: ["CrmAccountCreated"],
              latestOccurrence: primaryFailedEvent.updatedAt,
              exampleErrorText: ERP_TIMEOUT_ERROR.errorText,
              subGroups: [
                {
                  normalizedPattern:
                    "The ERP API did not answer within 30 s (POST /api/customers timed out).",
                  coverage: null,
                  count: 1,
                  endpoints: ["ErpEndpoint"],
                  eventTypes: ["CrmAccountCreated"],
                  latestOccurrence: primaryFailedEvent.updatedAt,
                  exampleErrorText: ERP_TIMEOUT_ERROR.errorText,
                  events: [toFailedRef(primaryFailedEvent)],
                },
              ],
            },
          ]),
      {
        errorCategory: "ValidationException",
        groupKey: "ValidationException",
        label: "ValidationException",
        coverage: null,
        count: 1,
        endpoints: ["PartnerPortalEndpoint"],
        eventTypes: ["PartnerLeadSubmitted"],
        latestOccurrence: partnerDlq.updatedAt,
        exampleErrorText: PARTNER_SCHEMA_ERROR.errorText,
        subGroups: [
          {
            normalizedPattern: "The CountryCode field is required.",
            coverage: null,
            count: 1,
            endpoints: ["PartnerPortalEndpoint"],
            eventTypes: ["PartnerLeadSubmitted"],
            latestOccurrence: partnerDlq.updatedAt,
            exampleErrorText: PARTNER_SCHEMA_ERROR.errorText,
            events: [toFailedRef(partnerDlq)],
          },
        ],
      },
    ],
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

  // Monitor feeds.
  const monitorFeedStatus = {
    environment: "Production",
    platformName: "CrmErpDemo.Contracts",
    serverTimeUtc: nowIso,
    generatedAtUtc: nowIso,
    stale: false,
    tokenAccess: false,
    endpoints: endpointStatusCounts.map((status) => {
      const blockedSessions =
        status.endpointId === "ErpEndpoint" && !recovered
          ? 1
          : status.endpointId === "OrderProcessEndpoint"
            ? 2
            : 0;
      return {
        status,
        blockedSessionCount: blockedSessions,
        heartbeat: {
          liveness: "alive",
          lastAnsweredUtc: new Date(nowMs - 14_000).toISOString(),
        },
        acknowledgement:
          status.endpointId === "OrderProcessEndpoint"
            ? {
                endpointId: "OrderProcessEndpoint",
                acknowledgementId: "ack-ord-418",
                reason: "Tracked in OPS-418 (billing gateway maintenance)",
                acknowledgedBy: "Megan Bowen",
                acknowledgedAt: "2026-09-21T01:55:12.000Z",
                expiresAt: "2026-09-21T05:55:12.000Z",
                failedCountAtAcknowledgement: 2,
              }
            : null,
        alertRuleFiring: firingEndpoints.includes(status.endpointId),
      };
    }),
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
          published: 0,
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
        endpointId: "PartnerPortalEndpoint",
        counts: {
          published: 48,
          handled: 48,
          failed: 0,
          queue: { count: 48, avgMs: 22, minMs: 7, maxMs: 80 },
          processing: { count: 48, avgMs: 118, minMs: 52, maxMs: 290 },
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
      { endpointId: "PartnerPortalEndpoint", processing: { count: 640, avgMs: 115, minMs: 45, maxMs: 310 } },
    ],
  };

  // Recent messages for Flow live feed (shows other accounts moving alongside #1042).
  const liveMessages = [
    {
      eventId: "8f10a101-1047-4c1a-9a01-000000001047",
      messageId: "m-1047-001",
      originatingMessageId: "m-1047-000",
      from: "ErpEndpoint",
      to: "DataPlatformEndpoint",
      originatingFrom: "ErpEndpoint",
      sessionId: "account-1047",
      enqueuedTimeUtc: "2026-09-21T02:14:21.400Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "DataPlatformEndpoint",
      eventTypeId: "ErpCustomerCreated",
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
      from: "CrmEndpoint",
      to: "ErpEndpoint",
      originatingFrom: "CrmEndpoint",
      sessionId: "account-1044",
      enqueuedTimeUtc: "2026-09-21T02:13:58.740Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "ErpEndpoint",
      eventTypeId: "CrmAccountUpdated",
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
      from: "CrmEndpoint",
      to: "ErpEndpoint",
      originatingFrom: "CrmEndpoint",
      sessionId: "account-1041",
      enqueuedTimeUtc: "2026-09-21T02:09:41.050Z",
      messageType: "resolutionResponse",
      endpointRole: "subscriber",
      endpointId: "ErpEndpoint",
      eventTypeId: "CrmAccountUpdated",
    },
  ];

  return {
    nowIso,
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
    endpointIds: ENDPOINT_IDS,
    endpointStatusCounts,
    firingEndpoints,
    eventTypes,
    metadataByEndpoint: Object.fromEntries(
      ENDPOINT_IDS.map((id) => [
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
      [`PartnerPortalEndpoint/${PARTNER_DLQ_EVENT_ID}`]: partnerDlq,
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
      PartnerPortalEndpoint: [
        { sessionId: "lead-5509", pendingEvents: [], deferredEvents: [] },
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
}
