// Indentation grows with the square of the depth, so deeper input stays as it is.
const MAX_DEPTH = 1000;

/**
 * Pretty-prints JSON with 2-space indentation. Numbers keep their original
 * digits and spelling: a JavaScript number cannot hold every 64-bit integer,
 * and the result can be edited and saved. Text that does not parse, or is
 * nested too deeply to indent, is returned unchanged so operators always see
 * the raw content; empty input (`null`, `undefined` or `""`) yields `""`.
 */
export function prettyJson(raw: string | null | undefined): string {
  if (!raw) return "";
  try {
    JSON.parse(raw);
    return indent(raw) ?? raw;
  } catch {
    return raw;
  }
}

/** Re-indents valid JSON; undefined when it is nested deeper than MAX_DEPTH. */
function indent(json: string): string | undefined {
  let out = "";
  let depth = 0;
  let pos = 0;
  const newLine = () => "\n" + "  ".repeat(depth);
  while (pos < json.length) {
    const start = pos;
    const char = json[pos++];
    if (char === '"') {
      while (json[pos] !== '"') pos += json[pos] === "\\" ? 2 : 1;
      pos++;
      // Decodes escapes such as \u00e6 that need not be escaped.
      out += JSON.stringify(JSON.parse(json.slice(start, pos)));
    } else if (char === "{" || char === "[") {
      if (depth === MAX_DEPTH) return undefined;
      while (isWhitespace(json[pos])) pos++;
      if (json[pos] === "}" || json[pos] === "]") {
        out += char + json[pos++];
      } else {
        depth++;
        out += char + newLine();
      }
    } else if (char === "}" || char === "]") {
      depth--;
      out += newLine() + char;
    } else if (char === ",") {
      out += char + newLine();
    } else if (char === ":") {
      out += ": ";
    } else if (!isWhitespace(char)) {
      out += char;
    }
  }
  return out;
}

function isWhitespace(char: string): boolean {
  return char === " " || char === "\n" || char === "\r" || char === "\t";
}
