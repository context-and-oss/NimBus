import { describe, expect, it } from "vitest";
import { formatElapsed, formatLatencyMs } from "./format-duration";

describe("formatLatencyMs", () => {
  it("formats durations across units", () => {
    expect(formatLatencyMs(850)).toBe("850 ms");
    expect(formatLatencyMs(1300)).toBe("1.3 s");
    expect(formatLatencyMs(246_000)).toBe("4.1 min");
    expect(formatLatencyMs(7_200_000)).toBe("2.0 h");
  });

  it("picks the band from the unrounded value", () => {
    expect(formatLatencyMs(0)).toBe("0 ms");
    expect(formatLatencyMs(999)).toBe("999 ms");
    expect(formatLatencyMs(1_000)).toBe("1.0 s");
    expect(formatLatencyMs(59_999)).toBe("60.0 s");
    expect(formatLatencyMs(60_000)).toBe("1.0 min");
    expect(formatLatencyMs(3_599_999)).toBe("60.0 min");
    expect(formatLatencyMs(3_600_000)).toBe("1.0 h");
  });

  it("renders an em dash for a missing or non-finite value", () => {
    expect(formatLatencyMs(null)).toBe("—");
    expect(formatLatencyMs(undefined)).toBe("—");
    expect(formatLatencyMs(Number.NaN)).toBe("—");
    expect(formatLatencyMs(Number.POSITIVE_INFINITY)).toBe("—");
    expect(formatLatencyMs(Number.NEGATIVE_INFINITY)).toBe("—");
  });
});

describe("formatElapsed", () => {
  it("formats each band with a zero-padded second unit", () => {
    expect(formatElapsed(45_000)).toBe("45s");
    expect(formatElapsed(65_000)).toBe("1m 05s");
    expect(formatElapsed(7_380_000)).toBe("2h 03m");
    expect(formatElapsed(100_800_000)).toBe("1d 04h");
  });

  it("clamps a negative age to zero", () => {
    expect(formatElapsed(-5_000)).toBe("0s");
  });
});
