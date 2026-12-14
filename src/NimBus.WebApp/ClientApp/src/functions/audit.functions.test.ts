import { describe, expect, it } from "vitest";
import { formatAuditType, formatTimelineAuditLabel } from "./audit.functions";

describe("formatAuditType", () => {
  it("turns contract and legacy spellings into sentence case", () => {
    expect(formatAuditType("reportEvent")).toBe("Report event");
    expect(formatAuditType("ReportEvent")).toBe("Report event");
    expect(formatAuditType(undefined)).toBe("-");
  });
});

describe("formatTimelineAuditLabel", () => {
  it("says which way a report audit moved the marker", () => {
    expect(formatTimelineAuditLabel("reportEvent", true)).toBe("Marked reported");
    expect(formatTimelineAuditLabel("ReportEvent", false)).toBe("Report cleared");
  });

  it("falls back to the readable type when the outcome is unknown", () => {
    expect(formatTimelineAuditLabel("reportEvent", undefined)).toBe("Report event");
    expect(formatTimelineAuditLabel("resubmitWithChanges", undefined)).toBe("Resubmit with changes");
    expect(formatTimelineAuditLabel("comment", undefined)).toBe("Comment");
  });

  it("ignores a reported flag on other audit types", () => {
    expect(formatTimelineAuditLabel("skip", true)).toBe("Skip");
  });
});
