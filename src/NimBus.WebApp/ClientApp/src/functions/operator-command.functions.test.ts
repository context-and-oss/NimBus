import { describe, expect, it } from "vitest";
import {
  INCOMPLETE_HISTORY_MESSAGE,
  STALE_COMMAND_MESSAGE,
  describeCommandError,
  describeDeleteError,
  isStaleCommand,
} from "./operator-command.functions";

describe("event delete errors", () => {
  it("explains a 409 as an event that blocks its session", () => {
    expect(describeDeleteError({ status: 409 })).toBe(
      "This event blocks its session, so it was not deleted. Skip or resubmit it first.",
    );
  });

  it("explains a 404 and falls back for anything else", () => {
    expect(describeDeleteError({ status: 404 })).toBe(
      "The event was not found. Refresh and try again.",
    );
    expect(describeDeleteError(new Error("network"))).toBe("The delete failed.");
  });
});

describe("operator command errors", () => {
  it("explains a 409 as a message that changed since it was loaded", () => {
    const caught = { status: 409, message: "Conflict" };
    expect(isStaleCommand(caught)).toBe(true);
    expect(describeCommandError(caught, "resubmit")).toBe(STALE_COMMAND_MESSAGE);

    const staleProblem = {
      isSwaggerException: true,
      status: 409,
      result: { title: "Conflict", status: 409, detail: STALE_COMMAND_MESSAGE },
    };
    expect(isStaleCommand(staleProblem)).toBe(true);
    expect(describeCommandError(staleProblem, "resubmit")).toBe(
      STALE_COMMAND_MESSAGE,
    );
  });

  it("shows the incomplete-history 409 detail and keeps it retryable, while other 409 details still disable retry", () => {
    const incomplete = {
      isSwaggerException: true,
      status: 409,
      result: { title: "Conflict", status: 409, detail: INCOMPLETE_HISTORY_MESSAGE },
      response: JSON.stringify({ title: "Conflict", status: 409, detail: INCOMPLETE_HISTORY_MESSAGE }),
    };
    expect(isStaleCommand(incomplete)).toBe(false);
    expect(describeCommandError(incomplete, "resubmit")).toBe(
      INCOMPLETE_HISTORY_MESSAGE,
    );

    const otherConflict = {
      isSwaggerException: true,
      status: 409,
      result: {
        title: "Conflict",
        status: 409,
        detail: "A Completed message cannot be resubmitted.",
      },
    };
    expect(isStaleCommand(otherConflict)).toBe(true);
    expect(describeCommandError(otherConflict, "resubmit")).toBe(
      "A Completed message cannot be resubmitted.",
    );
  });

  it("explains a 503 as an unavailable audit log", () => {
    expect(describeCommandError({ status: 503 }, "skip")).toBe(
      "The audit log is unavailable, so the skip was not run. Try again later.",
    );
  });

  it("falls back to a generic message for anything else", () => {
    expect(isStaleCommand(new Error("network"))).toBe(false);
    expect(describeCommandError(new Error("network"), "skip")).toBe(
      "The skip failed.",
    );
    expect(describeCommandError(null, "resubmit")).toBe(
      "The resubmit failed.",
    );
  });
});
