// Spec 051 §4: the fields of each event type an approval request may name as wrong, each with an
// optional evidence source: a field of the record a record binding of the same event type
// identifies. Mirrors EndpointCorrectionSettings on the server, which stays authoritative and also
// refuses a path that is sensitive, names an object or a list, or is not a field of the event.

import type { RecordBindingInput } from "./adapter-mcp";

const MAX_LENGTH = 200;
const PATH = /^\$(\.[A-Za-z_][A-Za-z0-9_]*)+$/;
const FIELD = /^[A-Za-z][A-Za-z0-9_.-]*$/;

export interface CorrectionSettingInput {
  eventTypeId?: string;
  payloadPath?: string;
  evidenceRecordPath?: string;
  evidenceField?: string;
}

/** Placeholders that read as examples, as for the record bindings. */
export const CORRECTION_PLACEHOLDERS = {
  eventTypeId: "e.g. CrmAccountCreated",
  payloadPath: "e.g. $.CountryCode",
  evidenceField: "e.g. country",
} as const;

const same = (a: string | undefined, b: string | undefined) => (a?.trim() ?? "").toUpperCase() === (b?.trim() ?? "").toUpperCase();

/** The record bindings of `eventTypeId`, which a correctable field of that type may take its evidence from. */
export function evidenceChoices(eventTypeId: string | undefined, bindings: RecordBindingInput[]): { payloadPath: string; entity: string }[] {
  if (!eventTypeId?.trim()) return [];
  return bindings
    .filter((b) => same(b.eventTypeId, eventTypeId) && b.payloadPath?.trim() && b.entity?.trim())
    .map((b) => ({ payloadPath: b.payloadPath!.trim(), entity: b.entity!.trim() }));
}

/**
 * The correctable fields after the record binding `before` became `after` (undefined when it was
 * deleted). An evidence source that named the binding follows a new path; it is cleared when the
 * binding is gone or now belongs to another event type, so a stale reference never blocks a save.
 */
export function followBindingChange(
  settings: CorrectionSettingInput[],
  before: RecordBindingInput,
  after: RecordBindingInput | undefined,
): CorrectionSettingInput[] {
  if (!before.payloadPath?.trim()) return settings;
  return settings.map((s) => {
    if (!same(s.eventTypeId, before.eventTypeId) || !s.evidenceRecordPath?.trim() || !same(s.evidenceRecordPath, before.payloadPath))
      return s;
    return after && same(after.eventTypeId, before.eventTypeId) && after.payloadPath?.trim()
      ? { ...s, evidenceRecordPath: after.payloadPath.trim() }
      : { ...s, evidenceRecordPath: "", evidenceField: "" };
  });
}

/**
 * Undefined when every correctable field is valid; otherwise why not, naming the row (1-based).
 * Mirrors EndpointCorrectionSettings.Validate for the checks that need no event class.
 */
export function validateCorrectionSettings(settings: CorrectionSettingInput[], bindings: RecordBindingInput[]): string | undefined {
  const seen = new Map<string, number>();
  for (const [index, s] of settings.entries()) {
    const row = `Correctable field ${index + 1}`;
    const type = s.eventTypeId?.trim() ?? "";
    const path = s.payloadPath?.trim() ?? "";
    const recordPath = s.evidenceRecordPath?.trim() ?? "";
    const field = s.evidenceField?.trim() ?? "";

    if (!type && !path) return `${row} is empty: fill in the event type and the payload path, or delete it.`;
    if (!type) return `${row}: the event type is empty.`;
    if (!path) return `${row}: the payload path is empty.`;
    const lengths: [string, string][] = [
      ["the event type", type],
      ["the payload path", path],
      ["the evidence record", recordPath],
      ["the evidence field", field],
    ];
    for (const [name, value] of lengths) {
      if (value.length > MAX_LENGTH) return `${row}: ${name} is longer than ${MAX_LENGTH} characters.`;
    }
    if (!PATH.test(path))
      return `${row}: the payload path '${path}' must be a dotted path such as $.CountryCode, without wildcards, indexes or filters.`;
    const key = `${type.toUpperCase()}\n${path.toUpperCase()}`;
    const first = seen.get(key);
    if (first !== undefined) return `${row}: the path ${path} is already correctable for ${type} in correctable field ${first}.`;
    seen.set(key, index + 1);

    if (!recordPath !== !field) return `${row}: an evidence source needs both the bound record and its field, or neither.`;
    if (recordPath) {
      if (!evidenceChoices(type, bindings).some((b) => same(b.payloadPath, recordPath)))
        return `${row}: the evidence record ${recordPath} is not a record binding of ${type}.`;
      if (!FIELD.test(field)) return `${row}: the evidence field '${field}' must be a name of letters, digits, '.', '_' or '-'.`;
    }
  }
  return undefined;
}

/** Spec 051 §3.6: the hours an approval request waits when the Owner sets none, and the most an Owner may set. */
export const DEFAULT_APPROVAL_EXPIRY_HOURS = 72;
export const MAXIMUM_APPROVAL_EXPIRY_HOURS = 720;

/** The expiry as stored: undefined (the default) for an empty input, NaN for anything that is no whole number. */
export function parseApprovalExpiryHours(input: string): number | undefined {
  const text = input.trim();
  if (text === "") return undefined;
  return /^\d+$/.test(text) ? Number(text) : Number.NaN;
}

/** Why an approval expiry cannot be saved, or undefined when it can. Mirrors the server's check. */
export function validateApprovalExpiryHours(input: string): string | undefined {
  const hours = parseApprovalExpiryHours(input);
  if (hours === undefined) return undefined;
  return Number.isInteger(hours) && hours >= 1 && hours <= MAXIMUM_APPROVAL_EXPIRY_HOURS
    ? undefined
    : `Approval requests expire after 1 to ${MAXIMUM_APPROVAL_EXPIRY_HOURS} hours; leave it empty for ${DEFAULT_APPROVAL_EXPIRY_HOURS}.`;
}

/** The expiry in words, for the Ownership tab. */
export function describeApprovalExpiry(hours: number | null | undefined): string {
  const value = hours ?? DEFAULT_APPROVAL_EXPIRY_HOURS;
  const text = value % 24 === 0 ? `${value / 24} ${value === 24 ? "day" : "days"}` : `${value} ${value === 1 ? "hour" : "hours"}`;
  return hours == null ? `${text} (the default)` : text;
}
