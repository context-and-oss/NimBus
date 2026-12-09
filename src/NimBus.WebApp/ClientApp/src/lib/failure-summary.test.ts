import { describe, expect, it } from "vitest";
import { summarizeFailure } from "./failure-summary";

const routingKeyMessage = "No endpoint consumes CrmAccountCreated with routing key 'UK'.";

describe("summarizeFailure", () => {
  it("leads a permanent dead-letter with the exception's message and names its type", () => {
    const summary = summarizeFailure({
      status: "DeadLettered",
      deadLetterReason: `Permanent failure: RoutingKeyRejectedException: ${routingKeyMessage}`,
      deadLetterErrorDescription: `NimBus.Core.Messages.Exceptions.RoutingKeyRejectedException: ${routingKeyMessage}`,
    });

    expect(summary.headline).toBe(routingKeyMessage);
    expect(summary.exceptionType).toBe("RoutingKeyRejectedException");
    expect(summary.permanent).toBe(true);
    expect(summary.explanation).toMatch(/not retried on its own/);
    expect(summary.explanation).toMatch(/does not hold up later events in its session/);
  });

  it("takes only the first line of a description that carries a stack trace", () => {
    const summary = summarizeFailure({
      status: "DeadLettered",
      deadLetterReason: "Permanent failure: InvalidOperationException: Total must be positive.",
      deadLetterErrorDescription:
        "System.InvalidOperationException: Total must be positive.\r\n   at Orders.Handler.Handle()\r\n   at NimBus.Core.Run()",
    });

    expect(summary.headline).toBe("Total must be positive.");
    expect(summary.exceptionType).toBe("InvalidOperationException");
  });

  it("falls back to the reason when no description was stored", () => {
    const summary = summarizeFailure({
      status: "DeadLettered",
      deadLetterReason: "Permanent failure: FormatException: Bad date.",
    });

    expect(summary.headline).toBe("Bad date.");
    expect(summary.exceptionType).toBe("FormatException");
    expect(summary.permanent).toBe(true);
  });

  it("shows a broker's dead-letter text as it is", () => {
    const summary = summarizeFailure({
      status: "DeadLettered",
      deadLetterReason: "MaxDeliveryCountExceeded",
      deadLetterErrorDescription: "Message could not be consumed after 10 delivery attempts.",
    });

    expect(summary.headline).toBe("Message could not be consumed after 10 delivery attempts.");
    expect(summary.exceptionType).toBeUndefined();
    expect(summary.permanent).toBe(false);
  });

  it("leads a failed event with its error text and says it holds up its session", () => {
    const summary = summarizeFailure({
      status: "Failed",
      errorText: "ERP is in error mode.",
      errorType: "InvalidOperationException",
    });

    expect(summary.headline).toBe("ERP is in error mode.");
    expect(summary.exceptionType).toBe("InvalidOperationException");
    expect(summary.permanent).toBe(false);
    expect(summary.explanation).toMatch(/holds up later events in its session/);
  });

  it("says when an unsupported event has no handler", () => {
    expect(summarizeFailure({ status: "Unsupported" }).explanation).toMatch(/no handler/i);
  });

  it("has no headline when nothing was recorded", () => {
    expect(summarizeFailure({ status: "Failed" }).headline).toBeUndefined();
  });
});
