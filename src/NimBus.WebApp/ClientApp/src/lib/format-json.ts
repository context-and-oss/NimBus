/**
 * Pretty-prints JSON with 2-space indentation. Text that does not parse is
 * returned unchanged so operators always see the raw content; empty input
 * (`null`, `undefined` or `""`) yields `""`.
 */
export function prettyJson(raw: string | null | undefined): string {
  if (!raw) return "";
  try {
    return JSON.stringify(JSON.parse(raw), null, 2);
  } catch {
    return raw;
  }
}
