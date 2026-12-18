// Zero-dependency relative-time formatter mirroring moment.fromNow() phrasing
// ("a few seconds ago", "3 minutes ago", "2 hours ago", ...) so the Endpoints
// landing page doesn't need to load moment.js on initial paint.

export type TimestampInput =
  | string
  | Date
  | { valueOf(): number }
  | null
  | undefined;

export function toTimestampMs(value: TimestampInput): number | undefined {
  if (value === null || value === undefined || value === "") return undefined;
  const ms =
    typeof value === "string"
      ? Date.parse(value)
      : value instanceof Date
        ? value.getTime()
        : value.valueOf();
  return Number.isFinite(ms) ? ms : undefined;
}

export function formatRelativeTime(
  value: TimestampInput,
  nowMs: number = Date.now(),
): string {
  const ms = toTimestampMs(value);
  if (ms === undefined) return "";

  const diffSec = Math.round((nowMs - ms) / 1000);
  const future = diffSec < 0;
  const absSec = Math.abs(diffSec);

  let phrase: string;
  if (absSec <= 44) {
    phrase = "a few seconds";
  } else if (absSec <= 89) {
    phrase = "a minute";
  } else if (absSec <= 44 * 60 + 29) {
    phrase = `${Math.round(absSec / 60)} minutes`;
  } else if (absSec <= 89 * 60 + 29) {
    phrase = "an hour";
  } else if (absSec <= 21 * 3600 + 30 * 60) {
    phrase = `${Math.round(absSec / 3600)} hours`;
  } else if (absSec <= 35 * 3600 + 30 * 60) {
    phrase = "a day";
  } else if (absSec <= 25 * 86400) {
    phrase = `${Math.round(absSec / 86400)} days`;
  } else if (absSec <= 45 * 86400) {
    phrase = "a month";
  } else if (absSec <= 319 * 86400) {
    phrase = `${Math.round(absSec / (30 * 86400))} months`;
  } else if (absSec <= 547 * 86400) {
    phrase = "a year";
  } else {
    phrase = `${Math.round(absSec / (365 * 86400))} years`;
  }

  return future ? `in ${phrase}` : `${phrase} ago`;
}
