import { describe, expect, it } from "vitest";
import { formatRelativeTime, toTimestampMs } from "./relative-time";

describe("relative-time", () => {
  const now = Date.parse("2026-12-17T12:00:00.000Z");

  it("parses ISO strings, Dates, and Moment-like objects", () => {
    expect(toTimestampMs("2026-12-17T11:59:30.000Z")).toBe(now - 30_000);
    expect(toTimestampMs(new Date(now - 60_000))).toBe(now - 60_000);
    expect(toTimestampMs({ valueOf: () => now - 120_000 })).toBe(now - 120_000);
    expect(toTimestampMs(undefined)).toBeUndefined();
    expect(toTimestampMs("")).toBeUndefined();
    expect(toTimestampMs("not-a-date")).toBeUndefined();
  });

  it("formats past and future instants with moment-compatible phrasing", () => {
    expect(formatRelativeTime("2026-12-17T11:59:45.000Z", now)).toBe("a few seconds ago");
    expect(formatRelativeTime("2026-12-17T11:59:00.000Z", now)).toBe("a minute ago");
    expect(formatRelativeTime("2026-12-17T11:55:00.000Z", now)).toBe("5 minutes ago");
    expect(formatRelativeTime("2026-12-17T11:00:00.000Z", now)).toBe("an hour ago");
    expect(formatRelativeTime("2026-12-17T09:00:00.000Z", now)).toBe("3 hours ago");
    expect(formatRelativeTime("2026-12-16T12:00:00.000Z", now)).toBe("a day ago");
    expect(formatRelativeTime("2026-12-12T12:00:00.000Z", now)).toBe("5 days ago");
    expect(formatRelativeTime("2026-12-17T12:05:00.000Z", now)).toBe("in 5 minutes");
    expect(formatRelativeTime(undefined, now)).toBe("");
  });
});
