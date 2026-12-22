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

  it.each(["9007199254740993", "-9007199254740993", "9223372036854775807"])(
    "keeps every digit of the whole number %s",
    (digits) => {
      expect(prettyJson(digits)).toBe(digits);
      expect(prettyJson(`{"a":[${digits}]}`)).toBe(
        `{\n  "a": [\n    ${digits}\n  ]\n}`,
      );
    },
  );

  it.each(["1.0", "1.500", "1e3", "-0", "1E400", "0.12345678901234567890"])(
    "keeps the spelling of the number %s",
    (number) => {
      expect(prettyJson(`[${number}]`)).toBe(`[\n  ${number}\n]`);
    },
  );

  it("formats everything but numbers as JSON.stringify does", () => {
    const raw =
      ' {"s" : "a \\"quoted\\", {x}: [1] \\\\" ,\r\n\t"\\u00e6\\/":"\\n\\ud83d\\ude00","empty":[{ },[ ],""],"t":true,"f":false,"n":null} ';
    expect(prettyJson(raw)).toBe(JSON.stringify(JSON.parse(raw), null, 2));
  });

  it("keeps duplicate keys and the order of integer-like keys", () => {
    expect(prettyJson('{"b":1,"2":2,"1":3,"b":4}')).toBe(
      '{\n  "b": 1,\n  "2": 2,\n  "1": 3,\n  "b": 4\n}',
    );
  });

  it("formats a string value of several million characters", () => {
    const raw = JSON.stringify({ a: 'x\n"'.repeat(2_000_000) });
    // Compared as a boolean: a failing toBe would print both long strings.
    expect(prettyJson(raw) === JSON.stringify(JSON.parse(raw), null, 2)).toBe(
      true,
    );
  });

  it("indents deeply nested input", () => {
    const raw = "[".repeat(500) + "1" + "]".repeat(500);
    expect(prettyJson(raw) === JSON.stringify(JSON.parse(raw), null, 2)).toBe(
      true,
    );
  });

  it.each(["", "0"])(
    "indents 1000 levels and returns 1001 unchanged around '%s'",
    (innermost) => {
      const nest = (levels: number) =>
        "[".repeat(levels) + innermost + "]".repeat(levels);
      expect(
        prettyJson(nest(1000)) ===
          JSON.stringify(JSON.parse(nest(1000)), null, 2),
      ).toBe(true);
      expect(prettyJson(nest(1001)) === nest(1001)).toBe(true);
    },
  );

  it("returns input nested too deeply to indent unchanged", () => {
    const raw = "[".repeat(100_000) + "]".repeat(100_000);
    expect(prettyJson(raw) === raw).toBe(true);
  });
});
