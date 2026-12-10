import { describe, expect, it } from "vitest";
import { prettyJson } from "./format-json";

describe("prettyJson", () => {
  it("pretty-prints a valid object with 2-space indentation", () => {
    expect(prettyJson('{"a":1,"b":{"c":true}}')).toBe(
      '{\n  "a": 1,\n  "b": {\n    "c": true\n  }\n}',
    );
  });

  it("pretty-prints a valid array", () => {
    expect(prettyJson("[1,2]")).toBe("[\n  1,\n  2\n]");
  });

  it("returns invalid JSON unchanged", () => {
    const raw = "  not { json ";
    expect(prettyJson(raw)).toBe(raw);
  });

  it("returns an empty string for an empty string", () => {
    expect(prettyJson("")).toBe("");
  });

  it("returns an empty string for undefined", () => {
    expect(prettyJson(undefined)).toBe("");
  });

  it("returns an empty string for null", () => {
    expect(prettyJson(null)).toBe("");
  });
});
