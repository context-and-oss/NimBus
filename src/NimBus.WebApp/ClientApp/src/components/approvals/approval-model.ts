// What the Approvals inbox (Spec 051 §3.5) decides without the server: which values a person
// entered, whether the request can be approved, and how its times and state read.

import type { BadgeVariant } from "components/ui/badge";

export type ApprovalState = "Pending" | "Approved" | "Rejected" | "Expired" | "Stale" | "Failed";

/** The kind of value a correctable field takes, as the server reports it. */
export type ValueKind = "text" | "number" | "boolean";

export interface EnteredValue {
  path: string;
  value: string;
}

/**
 * The values to send with an approval: one per field whose input holds something. A field
 * whose input is left empty is not changed, so it is not sent.
 */
export function enteredValues(inputs: Record<string, string>, paths: string[]): EnteredValue[] {
  return paths
    .map((path) => ({ path, value: (inputs[path] ?? "").trim() }))
    .filter((entry) => entry.value !== "");
}

/** Why an input cannot be sent, or undefined when it can. The server checks again, against the field's exact type. */
export function inputProblem(value: string, kind: ValueKind): string | undefined {
  const text = value.trim();
  if (text === "") return undefined;
  if (kind === "number" && !/^-?\d+(\.\d+)?$/.test(text)) return "Enter a number, with a point as the decimal separator.";
  if (kind === "boolean" && text !== "true" && text !== "false") return "Choose true or false.";
  return undefined;
}

/** Why the request cannot be approved as filled in, or undefined when it can. */
export function approveProblem(
  inputs: Record<string, string>,
  fields: { path: string; kind: ValueKind }[],
  messageAvailable: boolean,
): string | undefined {
  if (!messageAvailable) return "The message changed since this request was filed. It can only be rejected.";
  if (fields.some((field) => inputProblem(inputs[field.path] ?? "", field.kind))) return "Correct the marked values first.";
  if (enteredValues(inputs, fields.map((field) => field.path)).length === 0)
    return "Enter a corrected value for at least one field. A field left empty is not changed.";
  return undefined;
}

/** How long until `expiresAt`, in words; "expired" once it has passed. */
export function expiresIn(expiresAt: Date | undefined, now: Date): string {
  if (!expiresAt) return "";
  const ms = expiresAt.getTime() - now.getTime();
  if (ms <= 0) return "expired";
  const minutes = Math.floor(ms / 60_000);
  if (minutes < 1) return "in less than a minute";
  if (minutes < 60) return `in ${minutes} min`;
  const hours = Math.floor(minutes / 60);
  if (hours < 48) return `in ${hours} h`;
  return `in ${Math.floor(hours / 24)} days`;
}

/** Whether a pending request is close enough to its expiry to call out: under four hours. */
export function expiresSoon(expiresAt: Date | undefined, now: Date): boolean {
  if (!expiresAt) return false;
  const ms = expiresAt.getTime() - now.getTime();
  return ms > 0 && ms < 4 * 3_600_000;
}

export function stateBadge(state: string | undefined): BadgeVariant {
  switch (state) {
    case "Pending":
      return "pending";
    case "Approved":
      return "success";
    case "Rejected":
      return "secondary";
    case "Failed":
      return "failed";
    case "Expired":
    case "Stale":
      return "warning";
    default:
      return "default";
  }
}

/** What a state means, for the person reading a decided request. */
export function stateMeaning(state: string | undefined, hasOperation: boolean): string {
  switch (state) {
    case "Pending":
      return "Waiting for a person. Nothing is sent until someone approves.";
    case "Approved":
      return hasOperation
        ? "Approved. The message was resubmitted with the corrected values."
        : "Approved. The resubmit is under way.";
    case "Rejected":
      return "Rejected. Nothing was sent.";
    case "Expired":
      return "Nobody decided before the expiry. Nothing was sent.";
    case "Stale":
      return "The message changed since the request was filed. Nothing was sent.";
    case "Failed":
      return "Approved, but the resubmit could not be made. Resubmit the message with changes from its page.";
    default:
      return "";
  }
}

/** Who filed a request, in one line. */
export function requesterOf(request: { requestedBy?: string; clientId?: string; isWorkload?: boolean }): string {
  const who = request.requestedBy?.trim() || request.clientId?.trim() || "An unnamed caller";
  return request.isWorkload ? `${who} (unattended agent)` : `${who} (a person's agent)`;
}

export const messageRoute = (endpointId: string, eventId: string) =>
  `/Message/Index/${encodeURIComponent(endpointId)}/${encodeURIComponent(eventId)}/0`;
