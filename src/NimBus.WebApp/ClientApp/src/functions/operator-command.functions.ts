import { problemDetail, problemOf } from "api-client/problem";

// Messages for a refused operator command (resubmit, skip, resubmit with changes).
// The server answers 409 when the message changed since the page loaded it —
// someone (another operator, or an agent through the MCP server) already
// resubmitted or skipped it, or it failed again — or with a specific conflict
// detail (for example when event history is incomplete), and 503 when the audit
// log could not record the command. In every case nothing was sent.

type CommandAction = "resubmit" | "skip";

export const STALE_COMMAND_MESSAGE =
  "This message changed since it was loaded: it was resubmitted, skipped or failed again. Refresh and try again.";

const statusOf = (caught: unknown): number | undefined =>
  (caught as { status?: number } | null)?.status;

/**
 * The server's specific explanation on a 409 conflict (such as incomplete event
 * history), or undefined when the 409 is a standard stale-message conflict.
 */
export const conflictDetail = (caught: unknown): string | undefined => {
  if (statusOf(caught) !== 409 || !caught || typeof caught !== "object")
    return undefined;
  const obj = caught as {
    result?: unknown;
    response?: unknown;
    detail?: unknown;
  };
  const fromProblem =
    problemOf(obj.result)?.detail ??
    problemOf(obj.response)?.detail ??
    (typeof obj.detail === "string" ? obj.detail : undefined);
  let text = fromProblem?.trim();
  if (!text && typeof obj.response === "string") {
    const raw = problemDetail(obj.response);
    if (raw && raw !== "Conflict") text = raw;
  }
  if (!text || text === STALE_COMMAND_MESSAGE || text === "Conflict")
    return undefined;
  return text;
};

/** True when the server refused the command because the message had changed. */
export const isStaleCommand = (caught: unknown): boolean =>
  statusOf(caught) === 409 && !conflictDetail(caught);

/** A toast-ready explanation of why deleting an event failed. */
export const describeDeleteError = (caught: unknown): string => {
  switch (statusOf(caught)) {
    case 409:
      return "This event blocks its session, so it was not deleted. Skip or resubmit it first.";
    case 404:
      return "The event was not found. Refresh and try again.";
    default:
      return "The delete failed.";
  }
};

/** A toast-ready explanation of why an operator command was refused. */
export const describeCommandError = (
  caught: unknown,
  action: CommandAction,
): string => {
  switch (statusOf(caught)) {
    case 409:
      return conflictDetail(caught) ?? STALE_COMMAND_MESSAGE;
    case 503:
      return `The audit log is unavailable, so the ${action} was not run. Try again later.`;
    case 403:
      return `You do not have permission to ${action} this message.`;
    case 404:
      return "The message was not found. Refresh and try again.";
    default:
      return `The ${action} failed.`;
  }
};
