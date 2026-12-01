import { describe, expect, it } from "vitest";
import {
  approveProblem,
  enteredValues,
  expiresIn,
  expiresSoon,
  inputProblem,
  messageRoute,
  requesterOf,
  stateBadge,
  stateMeaning,
} from "./approval-model";

const fields = [
  { path: "$.CountryCode", kind: "text" as const },
  { path: "$.Employees", kind: "number" as const },
  { path: "$.IsActive", kind: "boolean" as const },
];
const paths = fields.map((f) => f.path);

describe("approval inbox model", () => {
  it("sends only the fields whose input holds something, trimmed", () => {
    expect(enteredValues({ "$.CountryCode": " DK ", "$.Employees": "   ", "$.Other": "x" }, paths)).toEqual([
      { path: "$.CountryCode", value: "DK" },
    ]);
    expect(enteredValues({}, paths)).toEqual([]);
  });

  it("tells a number and a boolean from other text before the round trip", () => {
    expect(inputProblem("", "number")).toBeUndefined();
    expect(inputProblem(" 250 ", "number")).toBeUndefined();
    expect(inputProblem("-1.5", "number")).toBeUndefined();
    expect(inputProblem("1,5", "number")).toContain("number");
    expect(inputProblem("many", "number")).toContain("number");
    expect(inputProblem("true", "boolean")).toBeUndefined();
    expect(inputProblem("yes", "boolean")).toContain("true or false");
    expect(inputProblem("anything at all", "text")).toBeUndefined();
  });

  it("needs at least one value: there is no approving the evidence as a whole", () => {
    expect(approveProblem({}, fields, true)).toContain("at least one field");
    expect(approveProblem({ "$.CountryCode": "  " }, fields, true)).toContain("at least one field");
    expect(approveProblem({ "$.CountryCode": "DK" }, fields, true)).toBeUndefined();
  });

  it("does not approve with a value its field cannot take, or once the message changed", () => {
    expect(approveProblem({ "$.CountryCode": "DK", "$.Employees": "many" }, fields, true)).toContain("marked values");
    expect(approveProblem({ "$.CountryCode": "DK" }, fields, false)).toContain("only be rejected");
  });

  it("says how long a request has left", () => {
    const now = new Date("2026-12-01T12:00:00Z");
    const at = (iso: string) => new Date(iso);
    expect(expiresIn(undefined, now)).toBe("");
    expect(expiresIn(at("2026-12-01T11:59:00Z"), now)).toBe("expired");
    expect(expiresIn(at("2026-12-01T12:00:30Z"), now)).toBe("in less than a minute");
    expect(expiresIn(at("2026-12-01T12:25:00Z"), now)).toBe("in 25 min");
    expect(expiresIn(at("2026-12-01T19:00:00Z"), now)).toBe("in 7 h");
    expect(expiresIn(at("2026-12-04T12:00:00Z"), now)).toBe("in 3 days");
    expect(expiresSoon(at("2026-12-01T15:00:00Z"), now)).toBe(true);
    expect(expiresSoon(at("2026-12-02T15:00:00Z"), now)).toBe(false);
    expect(expiresSoon(at("2026-12-01T11:00:00Z"), now)).toBe(false);
  });

  it("gives every state a badge and a sentence", () => {
    for (const state of ["Pending", "Approved", "Rejected", "Expired", "Stale", "Failed"]) {
      expect(stateBadge(state)).not.toBe("default");
      expect(stateMeaning(state, false)).not.toBe("");
    }
    expect(stateBadge("Unknown")).toBe("default");
    expect(stateMeaning("Approved", false)).toContain("under way");
    expect(stateMeaning("Approved", true)).toContain("resubmitted");
    for (const state of ["Rejected", "Expired", "Stale"]) expect(stateMeaning(state, false)).toContain("Nothing was sent");
  });

  it("names the caller and whether a person stood behind it", () => {
    expect(requesterOf({ requestedBy: "ops-agent", isWorkload: true })).toBe("ops-agent (unattended agent)");
    expect(requesterOf({ requestedBy: " ", clientId: "client-1", isWorkload: false })).toBe("client-1 (a person's agent)");
    expect(requesterOf({})).toBe("An unnamed caller (a person's agent)");
  });

  it("links to the message, whatever its ids hold", () => {
    expect(messageRoute("CrmEndpoint", "evt/1 a")).toBe("/Message/Index/CrmEndpoint/evt%2F1%20a/0");
  });
});
