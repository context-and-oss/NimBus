import { describe, it, expect, afterEach, beforeEach, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import MessageListing, {
  diffMs,
  getHandoffResult,
  getFailureOccurrences,
  getHistoryQueueTimeMs,
  getResubmitPayload,
  getRoutingFromTo,
} from "./message-listing";

// MessageListing internally constructs an api.Client and queries `getMe()` on
// mount to label handoff actions. Stub the toast provider and the api Client
// so the component tests stay hermetic.
vi.mock("components/ui/toast", () => ({
  useToast: () => ({ addToast: () => {} }),
}));
vi.mock("functions/notifications.functions", () => ({
  notifySuccess: vi.fn(),
  notifyError: vi.fn(),
  notifyInfo: vi.fn(),
  notifyWithUndo: vi.fn(),
}));

const { postMessageAuditSpy } = vi.hoisted(() => ({
  postMessageAuditSpy: vi.fn((..._args: unknown[]) => Promise.resolve(undefined)),
}));

vi.mock("api-client", async () => {
  const actual =
    await vi.importActual<typeof import("api-client")>("api-client");
  class MockClient {
    getMe() {
      return Promise.resolve(undefined);
    }
    postMessageAudit(...args: unknown[]) {
      return postMessageAuditSpy(...args);
    }
  }
  return {
    ...actual,
    Client: MockClient,
    CookieAuth: () => ({}),
  };
});

const originalFetch = globalThis.fetch;
afterEach(() => {
  cleanup();
  globalThis.fetch = originalFetch;
});

function stubMe() {
  globalThis.fetch = vi.fn().mockResolvedValue(
    new Response(JSON.stringify({ name: "tester" }), {
      status: 200,
      headers: { "Content-Type": "application/json" },
    }),
  ) as unknown as typeof fetch;
}

function msg(
  type: api.MessageType | string,
  timestampIso: string,
): api.Message {
  return {
    messageType: type as api.MessageType,
    enqueuedTimeUtc: moment(timestampIso),
  } as api.Message;
}

// ---------------------------------------------------------------------------
// Unit tests for getHistoryQueueTimeMs (7 enumerated cases).
// ---------------------------------------------------------------------------
describe("getHistoryQueueTimeMs", () => {
  it("case 1 - returns undefined for empty / undefined messages", () => {
    expect(getHistoryQueueTimeMs(undefined)).toBeUndefined();
    expect(
      getHistoryQueueTimeMs(null as unknown as api.Message[]),
    ).toBeUndefined();
    expect(getHistoryQueueTimeMs([])).toBeUndefined();
  });

  it("case 2 - returns undefined for a lifecycle with no deferral or pending-handoff", () => {
    const history: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T10:00:00.000Z"),
      msg(api.MessageType.ResolutionResponse, "2026-05-28T10:00:00.045Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBeUndefined();
  });

  it("case 3 - single deferral round-trip: span = latest end-anchor - first EventRequest", () => {
    const history: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T10:00:00.000Z"),
      msg(api.MessageType.DeferralResponse, "2026-05-28T10:00:00.500Z"),
      msg(api.MessageType.EventRequest, "2026-05-28T10:00:30.000Z"), // replay
      msg(api.MessageType.ResolutionResponse, "2026-05-28T10:00:30.050Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBe(30_050);
  });

  it("case 4 - pending-handoff that resolves via HandoffCompletedRequest", () => {
    const history: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T11:00:00.000Z"),
      msg(api.MessageType.PendingHandoffResponse, "2026-05-28T11:00:00.040Z"),
      msg(api.MessageType.HandoffCompletedRequest, "2026-05-28T11:05:00.000Z"),
      msg(api.MessageType.ResolutionResponse, "2026-05-28T11:05:00.080Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBe(300_080);
  });

  it("case 5 - still-pending handoff: end anchor is the latest PendingHandoffResponse", () => {
    const history: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T12:00:00.000Z"),
      msg(api.MessageType.PendingHandoffResponse, "2026-05-28T12:02:00.000Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBe(120_000);
  });

  it("case 6 - partial history (no EventRequest) falls back to earliest message as start", () => {
    const history: api.Message[] = [
      msg(api.MessageType.DeferralResponse, "2026-05-28T13:00:00.000Z"),
      msg(api.MessageType.ResolutionResponse, "2026-05-28T13:00:10.000Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBe(10_000);
  });

  it("case 7 - clock-skewed history (end anchor before start) -> undefined", () => {
    const history: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T14:00:00.500Z"),
      msg(api.MessageType.DeferralResponse, "2026-05-28T13:59:59.900Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBeUndefined();
  });

  it("normalises messageType casing so transport differences do not change the result", () => {
    const history: api.Message[] = [
      msg("EventRequest", "2026-05-28T15:00:00.000Z"),
      msg("DEFERRALRESPONSE", "2026-05-28T15:00:05.000Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBe(5_000);
  });

  it("ignores unknown forward-compat messageType values without throwing", () => {
    const history: api.Message[] = [
      msg("eventRequest", "2026-05-28T16:00:00.000Z"),
      msg(
        "someFutureUnknownType" as api.MessageType,
        "2026-05-28T16:00:01.000Z",
      ),
      msg("deferralResponse", "2026-05-28T16:00:02.000Z"),
    ];
    expect(getHistoryQueueTimeMs(history)).toBe(2_000);
  });
});

describe("getFailureOccurrences", () => {
  it("returns each stored failure row, including a dead-letter row without error content", () => {
    const event = {
      eventId: "event-1",
      lastMessageId: "last",
    } as unknown as api.Event;
    const rows = [
      {
        eventId: "event-1",
        messageId: "failure-1",
        messageType: "ErrorResponse",
        errorContent: "details",
      },
      {
        eventId: "event-1",
        messageId: "failure-2",
        messageType: "DeadLetter",
        deadLetterReason: "expired",
      },
    ] as unknown as api.Message[];

    expect(getFailureOccurrences(event, rows)).toEqual([
      { eventId: "event-1", messageId: "failure-1" },
      { eventId: "event-1", messageId: "failure-2" },
    ]);
  });

  it("falls back to the event last message only when no failure row is available", () => {
    expect(
      getFailureOccurrences(
        {
          eventId: "event-1",
          lastMessageId: "last",
          resolutionStatus: "DeadLettered",
        } as unknown as api.Event,
        [],
      ),
    ).toEqual([{ eventId: "event-1", messageId: "last" }]);
  });
});

// ---------------------------------------------------------------------------
// Timing bar uses overridden value on a deferred fixture.
// ---------------------------------------------------------------------------
describe("MessageListing timing bar", () => {
  function eventFixture(overrides: Partial<api.IEvent>): api.Event {
    return Object.assign(new api.Event(), {
      eventId: "evt-1",
      sessionId: "sess-1",
      lastMessageId: "msg-1",
      endpointId: "ep-1",
      eventTypeId: "Demo.Type",
      from: "ep-1",
      resolutionStatus: "Completed",
      enqueuedTimeUtc: moment("2026-05-28T10:00:30.000Z"),
      updatedAt: moment("2026-05-28T10:00:30.045Z"),
      queueTimeMs: 12,
      processingTimeMs: 45,
      ...overrides,
    });
  }

  const renderListing = (
    event: api.Event,
    messages: api.Message[] | undefined,
  ) =>
    render(
      <MemoryRouter>
        <MessageListing
          eventDetails={event}
          messages={messages}
        />
      </MemoryRouter>,
    );

  it("uses the history-derived value for a deferred lifecycle", () => {
    stubMe();
    const deferredHistory: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T10:00:00.000Z"),
      msg(api.MessageType.DeferralResponse, "2026-05-28T10:00:00.500Z"),
      msg(api.MessageType.EventRequest, "2026-05-28T10:00:30.000Z"),
      msg(api.MessageType.ResolutionResponse, "2026-05-28T10:00:30.045Z"),
    ];
    renderListing(eventFixture({}), deferredHistory);

    // Queue is the 30 045 ms history value, not the row's 12 ms; total adds 45 ms processing.
    expect(screen.getByText(/Queue\s+30\.0 s/)).toBeTruthy();
    expect(screen.getByText(/^30\.1 s ·/)).toBeTruthy();
  });

  it("uses the row-level queueTimeMs for a non-deferred lifecycle", () => {
    stubMe();
    const linearHistory: api.Message[] = [
      msg(api.MessageType.EventRequest, "2026-05-28T10:00:30.000Z"),
      msg(api.MessageType.ResolutionResponse, "2026-05-28T10:00:30.045Z"),
    ];
    renderListing(eventFixture({}), linearHistory);

    expect(screen.getByText(/Queue\s+12 ms/)).toBeTruthy();
  });

  it("preserves a measured zero in queueTimeMs (?? not || for the fallback chain)", () => {
    stubMe();
    renderListing(eventFixture({ queueTimeMs: 0 }), []);
    expect(screen.getByText(/Queue\s+0 ms/)).toBeTruthy();
  });

  it("labels an exact duplicate skip in the timing summary", () => {
    stubMe();
    renderListing(
      eventFixture({
        resolutionStatus: "Skipped",
        reason: "DuplicateDetected",
      }),
      [],
    );

    expect(screen.getAllByText("Skipped (duplicate)")).toHaveLength(1);
  });

  it("leaves an ordinary skipped status unchanged", () => {
    stubMe();
    renderListing(
      eventFixture({
        resolutionStatus: "Skipped",
        reason: "Operator requested skip",
      }),
      [],
    );

    expect(screen.getAllByText("Skipped")).toHaveLength(1);
    expect(screen.queryByText("Skipped (duplicate)")).toBeNull();
  });
});

// ---------------------------------------------------------------------------
// Helper: diffMs is the third-fallback timing source.
// ---------------------------------------------------------------------------
describe("diffMs (third fallback)", () => {
  it("returns the millisecond delta between two moment values", () => {
    expect(
      diffMs(
        moment("2026-05-28T10:00:00.500Z"),
        moment("2026-05-28T10:00:00.000Z"),
      ),
    ).toBe(500);
  });

  it("returns undefined when either side is missing", () => {
    expect(diffMs(undefined, moment())).toBeUndefined();
    expect(diffMs(moment(), undefined)).toBeUndefined();
  });
});

// ---------------------------------------------------------------------------
// Render-conditionality for the "Blocked by" PropertyRow.
// ---------------------------------------------------------------------------
const SPEC_006_ENDPOINT_ID = "endpoint-a";
const SPEC_006_BLOCKED_BY = "cce3b12a-1234-5678-9abc-def012345678";

function buildBlockedByEvent(overrides: Partial<api.Event>): api.Event {
  return {
    eventId: "11111111-1111-1111-1111-111111111111",
    sessionId: "session-1",
    lastMessageId: "22222222-2222-2222-2222-222222222222",
    endpointId: SPEC_006_ENDPOINT_ID,
    ...overrides,
  } as unknown as api.Event;
}

function renderBlockedByListing(
  eventDetails: api.Event,
  blockedByEventId?: string,
) {
  return render(
    <MemoryRouter>
      <MessageListing
        eventDetails={eventDetails}
        blockedByEventId={blockedByEventId}
      />
    </MemoryRouter>,
  );
}

describe("MessageListing — Blocked by row", () => {
  beforeEach(() => {
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  it("renders a 'Blocked by' link for a deferred event with a valid blockedByEventId", () => {
    renderBlockedByListing(
      buildBlockedByEvent({ resolutionStatus: "Deferred" }),
      SPEC_006_BLOCKED_BY,
    );

    expect(screen.getByText("Blocked by")).toBeTruthy();
    const link = screen.getByRole("link", { name: SPEC_006_BLOCKED_BY });
    expect(link.getAttribute("href")).toBe(
      `/Message/Index/${SPEC_006_ENDPOINT_ID}/${SPEC_006_BLOCKED_BY}/0`,
    );
  });

  it("does not render 'Blocked by' for a deferred event when blockedByEventId is omitted", () => {
    renderBlockedByListing(
      buildBlockedByEvent({ resolutionStatus: "Deferred" }),
      undefined,
    );
    expect(screen.queryByText("Blocked by")).toBeNull();
  });

  it("does not render 'Blocked by' for a non-deferred event even when blockedByEventId is provided", () => {
    renderBlockedByListing(
      buildBlockedByEvent({ resolutionStatus: "Completed" }),
      SPEC_006_BLOCKED_BY,
    );
    expect(screen.queryByText("Blocked by")).toBeNull();
  });
});

// ---------------------------------------------------------------------------
// Original-request payload resolution (ported from DIS 678f1cb3 / c555093d).
// ---------------------------------------------------------------------------
function historyMsg(props: {
  messageType: api.MessageType | string;
  enqueuedTimeUtc?: string;
  eventContent?: string;
}): api.Message {
  return {
    messageType: props.messageType as api.MessageType,
    enqueuedTimeUtc: props.enqueuedTimeUtc
      ? moment(props.enqueuedTimeUtc)
      : undefined,
    eventContent: props.eventContent,
  } as api.Message;
}

describe("getResubmitPayload", () => {
  it("returns the original EventRequest payload for a failed hand-off", () => {
    // The terminal ErrorResponse/HandoffFailedRequest carry no event content;
    // resubmit must replay the EventRequest's payload.
    const result = getResubmitPayload([
      historyMsg({
        messageType: api.MessageType.EventRequest,
        enqueuedTimeUtc: "2026-06-01T23:36:50.000Z",
        eventContent: '{"Fail":true}',
      }),
      historyMsg({
        messageType: api.MessageType.PendingHandoffResponse,
        enqueuedTimeUtc: "2026-06-01T23:36:51.000Z",
        eventContent: '{"Fail":true}',
      }),
      historyMsg({
        messageType: api.MessageType.HandoffFailedRequest,
        enqueuedTimeUtc: "2026-06-01T23:37:02.000Z",
      }),
      historyMsg({
        messageType: api.MessageType.ErrorResponse,
        enqueuedTimeUtc: "2026-06-01T23:37:02.000Z",
      }),
    ]);

    expect(result).toBe('{"Fail":true}');
  });

  it("prefers the latest payload-carrying request (e.g. a prior resubmission)", () => {
    const result = getResubmitPayload([
      historyMsg({
        messageType: api.MessageType.EventRequest,
        enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
        eventContent: '{"v":1}',
      }),
      historyMsg({
        messageType: api.MessageType.ResubmissionRequest,
        enqueuedTimeUtc: "2026-06-01T11:00:00.000Z",
        eventContent: '{"v":2}',
      }),
    ]);

    expect(result).toBe('{"v":2}');
  });

  it("ignores response messages even when they carry content", () => {
    const result = getResubmitPayload([
      historyMsg({
        messageType: api.MessageType.EventRequest,
        enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
        eventContent: '{"req":true}',
      }),
      historyMsg({
        messageType: api.MessageType.ErrorResponse,
        enqueuedTimeUtc: "2026-06-01T10:00:01.000Z",
        eventContent: '{"resp":true}',
      }),
    ]);

    expect(result).toBe('{"req":true}');
  });

  it("skips payload-less requests and normalises messageType casing", () => {
    const result = getResubmitPayload([
      historyMsg({
        messageType: "EVENTREQUEST",
        enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
        eventContent: '{"req":true}',
      }),
      historyMsg({
        messageType: api.MessageType.RetryRequest,
        enqueuedTimeUtc: "2026-06-01T10:05:00.000Z",
        // No eventContent — must not shadow the earlier payload.
      }),
    ]);

    expect(result).toBe('{"req":true}');
  });

  it("returns undefined without history (caller falls back to event payload)", () => {
    expect(getResubmitPayload(undefined)).toBeUndefined();
    expect(getResubmitPayload([])).toBeUndefined();
  });
});

describe("getHandoffResult", () => {
  it("returns the completed hand-off's external result details", () => {
    const result = getHandoffResult([
      historyMsg({
        messageType: api.MessageType.EventRequest,
        enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
        eventContent: '{"Fail":false}',
      }),
      historyMsg({
        messageType: api.MessageType.HandoffCompletedRequest,
        enqueuedTimeUtc: "2026-06-01T10:05:00.000Z",
        eventContent: '{"batchId":"abc","rows":42}',
      }),
    ]);

    expect(result).toBe('{"batchId":"abc","rows":42}');
  });

  it("returns undefined when the completed hand-off carried no details", () => {
    expect(
      getHandoffResult([
        historyMsg({
          messageType: api.MessageType.HandoffCompletedRequest,
          enqueuedTimeUtc: "2026-06-01T10:05:00.000Z",
        }),
      ]),
    ).toBeUndefined();
  });

  it("returns undefined for a failed hand-off (no result block)", () => {
    expect(
      getHandoffResult([
        historyMsg({
          messageType: api.MessageType.EventRequest,
          eventContent: '{"x":1}',
        }),
        historyMsg({ messageType: api.MessageType.HandoffFailedRequest }),
        historyMsg({ messageType: api.MessageType.ErrorResponse }),
      ]),
    ).toBeUndefined();
  });

  it("returns undefined without history", () => {
    expect(getHandoffResult(undefined)).toBeUndefined();
    expect(getHandoffResult([])).toBeUndefined();
  });
});

// ---------------------------------------------------------------------------
// Routing lineage (ported from DIS 5adc92b7) — response messages render
// From = originating publisher, To = handling endpoint, dropping the internal
// Resolver hop.
// ---------------------------------------------------------------------------
describe("getRoutingFromTo", () => {
  function lineageEvent(props: Partial<api.IEvent>): api.Event {
    return api.Event.fromJS(props);
  }

  function lineageMsg(props: Partial<api.IMessage>): api.Message {
    return api.Message.fromJS(props);
  }

  it("shows publisher → handling endpoint for a response, dropping the Resolver", () => {
    // Response handled by Bob; the originating EventRequest was published by
    // Alice (carried on the request's originatingFrom). The response's own
    // `from`/`originatingFrom` only know about the handling endpoint (Bob).
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "ResolutionResponse",
        from: "Bob",
        to: "Resolver",
        originatingFrom: "Bob",
        originatingMessageId: "AliceSaidHello-1",
      }),
      [
        lineageMsg({
          messageId: "AliceSaidHello-1",
          messageType: "EventRequest",
          from: "Bob",
          to: "Bob",
          originatingFrom: "Alice",
        }),
      ],
    );

    expect(result).toEqual({ from: "Alice", to: "Bob" });
  });

  it("uses the originating request's literal from when it has no originatingFrom", () => {
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "ResolutionResponse",
        from: "Bob",
        to: "Resolver",
        originatingMessageId: "AliceSaidHello-1",
      }),
      [
        lineageMsg({
          messageId: "AliceSaidHello-1",
          messageType: "EventRequest",
          from: "Alice",
          to: "Bob",
        }),
      ],
    );

    expect(result).toEqual({ from: "Alice", to: "Bob" });
  });

  it('falls through an empty-string originatingFrom (SQL Server null→"") to from', () => {
    // SQL Server stores a missing originatingFrom as "", which `??` would keep
    // (rendering a blank From). It must fall through to the request's `from`.
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "ResolutionResponse",
        from: "Bob",
        to: "Resolver",
        originatingFrom: "",
        originatingMessageId: "AliceSaidHello-1",
      }),
      [
        lineageMsg({
          messageId: "AliceSaidHello-1",
          messageType: "EventRequest",
          from: "Alice",
          to: "Bob",
          originatingFrom: "",
        }),
      ],
    );

    expect(result).toEqual({ from: "Alice", to: "Bob" });
  });

  it("treats the 'self' sentinel as no publisher and falls through to from", () => {
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "ResolutionResponse",
        from: "Bob",
        to: "Resolver",
        originatingMessageId: "AliceSaidHello-1",
      }),
      [
        lineageMsg({
          messageId: "AliceSaidHello-1",
          messageType: "EventRequest",
          from: "Alice",
          to: "Bob",
          originatingFrom: "self",
        }),
      ],
    );

    expect(result).toEqual({ from: "Alice", to: "Bob" });
  });

  it("applies to every response message type", () => {
    const messages = [
      lineageMsg({
        messageId: "AliceSaidHello-1",
        messageType: "EventRequest",
        from: "Bob",
        originatingFrom: "Alice",
      }),
    ];
    for (const messageType of [
      "ErrorResponse",
      "SkipResponse",
      "DeferralResponse",
      "UnsupportedResponse",
      "PendingHandoffResponse",
    ]) {
      expect(
        getRoutingFromTo(
          lineageEvent({
            messageType,
            from: "Bob",
            to: "Resolver",
            originatingMessageId: "AliceSaidHello-1",
          }),
          messages,
        ),
      ).toEqual({ from: "Alice", to: "Bob" });
    }
  });

  it("falls back to the event's own fields when the originating message is missing", () => {
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "ResolutionResponse",
        from: "Bob",
        to: "Resolver",
        originatingFrom: "Alice",
        originatingMessageId: "AliceSaidHello-1",
      }),
      [],
    );

    expect(result).toEqual({ from: "Alice", to: "Bob" });
  });

  it("falls back to the handling endpoint when nothing else is known", () => {
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "ResolutionResponse",
        from: "Bob",
        to: "Resolver",
      }),
    );

    expect(result).toEqual({ from: "Bob", to: "Bob" });
  });

  it("leaves non-response messages untouched", () => {
    const result = getRoutingFromTo(
      lineageEvent({
        messageType: "EventRequest",
        from: "Alice",
        to: "Bob",
        originatingFrom: "Alice",
      }),
    );

    expect(result).toEqual({ from: "Alice", to: "Bob" });
  });

  it("handles an undefined event", () => {
    expect(getRoutingFromTo(undefined)).toEqual({ from: "", to: "" });
  });
});

// ---------------------------------------------------------------------------
// Render integration — the Payload block shows the request payload and a
// completed hand-off's details get their own "Handoff result" block.
// ---------------------------------------------------------------------------
describe("MessageListing payload blocks", () => {
  beforeEach(() => {
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  function renderWithHistory(messages: api.Message[]) {
    stubMe();
    const event = {
      eventId: "evt-1",
      sessionId: "sess-1",
      lastMessageId: "msg-1",
      endpointId: "ep-1",
      eventTypeId: "Demo.Type",
      resolutionStatus: "Completed",
    } as unknown as api.Event;
    return render(
      <MemoryRouter>
        <MessageListing
          eventDetails={event}
          messages={messages}
        />
      </MemoryRouter>,
    );
  }

  it("renders a 'Handoff result' block for a completed hand-off with details", () => {
    renderWithHistory([
      historyMsg({
        messageType: api.MessageType.EventRequest,
        enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
        eventContent: '{"Fail":false}',
      }),
      historyMsg({
        messageType: api.MessageType.HandoffCompletedRequest,
        enqueuedTimeUtc: "2026-06-01T10:05:00.000Z",
        eventContent: '{"batchId":"abc"}',
      }),
    ]);

    expect(screen.getByText("Payload")).toBeTruthy();
    expect(screen.getByText("Handoff result")).toBeTruthy();
  });

  it("renders the request payload without a result block when no hand-off completed", () => {
    renderWithHistory([
      historyMsg({
        messageType: api.MessageType.EventRequest,
        enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
        eventContent: '{"Fail":true}',
      }),
      historyMsg({
        messageType: api.MessageType.ErrorResponse,
        enqueuedTimeUtc: "2026-06-01T10:00:01.000Z",
      }),
    ]);

    expect(screen.getByText("Payload")).toBeTruthy();
    expect(screen.queryByText("Handoff result")).toBeNull();
  });
});

// ---------------------------------------------------------------------------
// Payload derivations are memoised: identical rendered output, but the
// expensive JSON.parse/stringify no longer re-runs on an unrelated re-render
// while the message history is unchanged.
// ---------------------------------------------------------------------------
describe("MessageListing memoised payload derivations", () => {
  // A masked payload (carries "$piiMasked": true) so the "Reveal PII" control
  // renders — clicking it flips internal state and re-renders MessageListing
  // without touching `messages`, the exact "keystroke in a sibling input"
  // scenario the memo guards against.
  const maskedPayload = '{"$piiMasked":true,"ssn":"***"}';

  beforeEach(() => {
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  function renderMasked() {
    stubMe();
    const event = {
      eventId: "evt-1",
      sessionId: "sess-1",
      lastMessageId: "msg-1",
      endpointId: "ep-1",
      eventTypeId: "Demo.Type",
      resolutionStatus: "Completed",
    } as unknown as api.Event;
    const ui = (
      <MemoryRouter>
        <MessageListing
          eventDetails={event}
          messages={[
            historyMsg({
              messageType: api.MessageType.EventRequest,
              enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
              eventContent: maskedPayload,
            }),
          ]}
        />
      </MemoryRouter>
    );
    return { ...render(ui), ui };
  }

  it("renders the masked payload in the clear, with no reveal control", () => {
    const { container } = renderMasked();

    expect(screen.getByText("Payload")).toBeTruthy();
    // Pretty-printed (indented) form of the masked payload, unchanged by memo.
    expect(container.textContent).toContain('"$piiMasked": true');
    expect(container.textContent).toContain('"ssn": "***"');
    // Masking is applied server-side, so there is nothing left to reveal — and
    // nothing is blurred, since only the sensitive values were replaced.
    expect(screen.queryByRole("button", { name: /Reveal PII/ })).toBeNull();
    expect(container.querySelector(".blur-\\[5px\\]")).toBeNull();
  });

  it("formats the payload once and does not reformat on an unrelated re-render", () => {
    const parseSpy = vi.spyOn(JSON, "parse");
    try {
      const { rerender, ui } = renderMasked();
      const payloadParses = () =>
        parseSpy.mock.calls.filter((c) => c[0] === maskedPayload).length;

      // Computed once and shared by the inline Payload block and the (closed)
      // resubmit modal, whose children are still evaluated each render.
      expect(payloadParses()).toBe(1);

      // Re-render with identical props — `messages` is unchanged, so the memo
      // holds and the payload is not re-parsed.
      rerender(ui);
      expect(payloadParses()).toBe(1);
    } finally {
      parseSpy.mockRestore();
    }
  });
});

describe("MessageListing error card", () => {
  const show = (stack?: string, extra: Record<string, unknown> = {}) =>
    render(
      <MemoryRouter>
        <MessageListing
          eventDetails={
            new api.Event({
              eventId: "edit-event",
              sessionId: "edit-session",
              lastMessageId: "edit-message",
              eventTypeId: "Order",
              resolutionStatus: api.ResolutionStatus.Failed,
              messageContent: new api.MessageContent({
                eventContent: new api.EventContent({
                  eventJson: '{"amount":1}',
                }),
                errorContent: new api.ErrorContent({
                  errorText: "failure",
                  exceptionStackTrace: stack,
                }),
              }),
            })
          }
          messages={[]}
          {...extra}
        />
      </MemoryRouter>,
    );
  it("tells the operator how many events wait behind the failure and links to them", () => {
    const onShowBlocked = vi.fn();
    show(undefined, { blockedCount: 2, onShowBlocked });
    expect(screen.getByText(/2 later events are waiting behind it/)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "View blocked events" }));
    expect(onShowBlocked).toHaveBeenCalled();
  });
  it("shows no blocked notice when nothing waits behind the failure", () => {
    show(undefined, { blockedCount: 0 });
    expect(
      screen.queryByRole("button", { name: "View blocked events" }),
    ).toBeNull();
  });
  it("offers a copy button for each identifier", () => {
    show();
    expect(screen.getByRole("button", { name: "Copy eventid" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Copy sessionid" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Copy messageid" })).toBeTruthy();
  });
  it("omits the Exception heading when no stack trace is stored", () => {
    show();
    expect(screen.queryByText("Exception")).toBeNull();
  });
  it("keeps an available stack trace under the technical details", () => {
    show("at OrderHandler.Handle()");
    expect(screen.getByText("Technical details")).toBeTruthy();
    expect(screen.getByText("Exception")).toBeTruthy();
    expect(screen.getByText("at OrderHandler.Handle()")).toBeTruthy();
  });
  it("keeps the rest of a multi-line error text under the technical details", () => {
    render(
      <MemoryRouter>
        <MessageListing
          eventDetails={
            new api.Event({
              eventId: "multi-event",
              resolutionStatus: api.ResolutionStatus.Failed,
              messageContent: new api.MessageContent({
                errorContent: new api.ErrorContent({
                  errorText: "Validation failed.\nTotal must be positive.",
                }),
              }),
            })
          }
          messages={[]}
        />
      </MemoryRouter>,
    );
    expect(screen.getByText("Validation failed.", { selector: "p" })).toBeTruthy();
    expect(screen.getByText("Error text")).toBeTruthy();
    expect(screen.getByText(/Total must be positive\./)).toBeTruthy();
  });
  it("leads a failed event with its error and says it holds up its session", () => {
    show();
    expect(screen.getByRole("region", { name: "Why it failed" })).toBeTruthy();
    expect(screen.getByText("failure")).toBeTruthy();
    expect(screen.getByText(/holds up later events in its session/)).toBeTruthy();
  });
  it("leads a dead-lettered event with the exception's message and keeps the raw fields", () => {
    const message = "No endpoint consumes Order with routing key 'UK'.";
    render(
      <MemoryRouter>
        <MessageListing
          eventDetails={
            new api.Event({
              eventId: "dl-event",
              sessionId: "dl-session",
              lastMessageId: "dl-message",
              eventTypeId: "Order",
              resolutionStatus: api.ResolutionStatus.DeadLettered,
              deadLetterReason: `Permanent failure: RoutingKeyRejectedException: ${message}`,
              deadLetterErrorDescription: `NimBus.Core.Messages.Exceptions.RoutingKeyRejectedException: ${message}`,
            })
          }
          messages={[]}
        />
      </MemoryRouter>,
    );

    expect(screen.getByText(message, { selector: "p" })).toBeTruthy();
    expect(screen.getByText("Permanent failure")).toBeTruthy();
    expect(screen.getByText("RoutingKeyRejectedException")).toBeTruthy();
    expect(screen.getByText(/not retried on its own/)).toBeTruthy();
    expect(screen.getByText("Technical details")).toBeTruthy();
    expect(screen.getByText("DeadLetter Reason")).toBeTruthy();
    expect(
      screen.getByText(`NimBus.Core.Messages.Exceptions.RoutingKeyRejectedException: ${message}`),
    ).toBeTruthy();
  });
});

describe("MessageListing — comment box", () => {
  beforeEach(() => {
    postMessageAuditSpy.mockClear();
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  it("posts only the comment; the server stamps auditor, time and type", async () => {
    const onCommentAdded = vi.fn();
    render(
      <MemoryRouter>
        <MessageListing
          eventDetails={buildBlockedByEvent()}
          onCommentAdded={onCommentAdded}
        />
      </MemoryRouter>,
    );

    fireEvent.change(screen.getByRole("textbox", { name: "Comment" }), {
      target: { value: "  Waiting for the ERP team.  " },
    });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));

    await waitFor(() => expect(onCommentAdded).toHaveBeenCalledTimes(1));
    expect(postMessageAuditSpy).toHaveBeenCalledTimes(1);
    const [eventId, audit] = postMessageAuditSpy.mock.calls[0] as [
      string,
      api.MessageAudit,
    ];
    expect(eventId).toBe(buildBlockedByEvent().eventId);
    expect(audit.comment).toBe("Waiting for the ERP team.");
    expect(audit.auditorName).toBeUndefined();
    expect(audit.auditTimestamp).toBeUndefined();
    expect(audit.auditType).toBeUndefined();
  });
});

describe("MessageListing — server-chosen payload", () => {
  beforeEach(() => {
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  it("renders the server-chosen payload B even when history only has request A and error B", () => {
    const event = {
      eventId: "evt-1",
      sessionId: "sess-1",
      lastMessageId: "err-2",
      endpointId: "ep-1",
      eventTypeId: "OrderPlaced",
      resolutionStatus: "Failed",
      messageContent: {
        eventContent: {
          eventTypeId: "OrderPlaced",
          eventJson: '{"orderId":"o-1","amount":250}',
        },
      },
    } as unknown as api.Event;

    const { container } = render(
      <MemoryRouter>
        <MessageListing
          eventDetails={event}
          messages={[
            historyMsg({
              messageId: "req-1",
              messageType: api.MessageType.EventRequest,
              enqueuedTimeUtc: "2026-06-01T10:00:00.000Z",
              eventContent: '{"orderId":"o-1","amount":100}',
            }),
            historyMsg({
              messageId: "err-2",
              messageType: api.MessageType.ErrorResponse,
              enqueuedTimeUtc: "2026-06-01T10:05:05.000Z",
              eventContent: '{"orderId":"o-1","amount":250}',
            }),
          ]}
        />
      </MemoryRouter>,
    );

    expect(container.textContent).toContain('"amount": 250');
    expect(container.textContent).not.toContain('"amount": 100');
  });
});
