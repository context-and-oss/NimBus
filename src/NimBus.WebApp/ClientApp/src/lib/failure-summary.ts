/**
 * Turns the error fields stored on a failed, dead-lettered or unsupported event into what the
 * event details page leads with: one plain headline, a sentence on what the status means, and
 * the exception's type. The raw fields stay available under "Technical details".
 */

export type FailureFields = {
  status?: string;
  errorText?: string;
  errorType?: string;
  deadLetterReason?: string;
  deadLetterErrorDescription?: string;
};

export type FailureSummary = {
  /** The failure in one line, without the exception's type name; undefined when nothing was stored. */
  headline?: string;
  /** What the status means for the event and its session. */
  explanation: string;
  /** The exception's short type name, such as RoutingKeyRejectedException. */
  exceptionType?: string;
  /** NimBus dead-lettered it as a permanent failure, without retrying. */
  permanent: boolean;
};

const PERMANENT_PREFIX = "Permanent failure";

// "Namespace.SomeException: message": a dotted .NET type name ending in Exception or Error.
const EXCEPTION_PREFIX = /^((?:[A-Za-z_][\w`]*\.)*([A-Za-z_][\w`]*(?:Exception|Error))):\s*(.+)$/;

const EXPLANATIONS: Record<string, string> = {
  deadlettered:
    "This event was dead-lettered. A dead-lettered event is not retried on its own, and it does not hold up later events in its session.",
  failed:
    "The handler threw an error. A failed event holds up later events in its session until it is resubmitted or skipped.",
  unsupported:
    "The endpoint has no handler for this event type. This usually points at topology or a missing handler registration.",
};

const firstLine = (text?: string) => text?.split(/\r?\n/).find(line => line.trim())?.trim();

/** Splits "Namespace.TypeException: message" into the short type name and the message. */
function splitException(line: string): { type?: string; message: string } {
  const match = EXCEPTION_PREFIX.exec(line);
  return match ? { type: match[2], message: match[3].trim() } : { message: line };
}

/** Summarizes the error fields an event carries; see {@link FailureSummary}. */
export function summarizeFailure(fields: FailureFields): FailureSummary {
  const status = (fields.status ?? "").toLowerCase();
  const explanation = EXPLANATIONS[status] ?? EXPLANATIONS.failed;

  if (status === "deadlettered") {
    const reason = fields.deadLetterReason?.trim() ?? "";
    const permanent = reason.startsWith(PERMANENT_PREFIX);
    // NimBus writes "Permanent failure: TypeName: message" as the reason and the exception's
    // ToString() (message, then stack) as the description. A broker writes its own short text.
    const reasonDetail = permanent ? reason.slice(PERMANENT_PREFIX.length).replace(/^:\s*/, "") : reason;
    const line = firstLine(fields.deadLetterErrorDescription) ?? firstLine(reasonDetail) ?? firstLine(reason);
    if (!line) return { explanation, permanent };
    const split = splitException(line);
    return {
      headline: split.message,
      explanation,
      exceptionType: split.type ?? (reasonDetail ? splitException(reasonDetail).type : undefined),
      permanent,
    };
  }

  const line = firstLine(fields.errorText);
  const split = line ? splitException(line) : undefined;
  return {
    headline: split?.message,
    explanation,
    exceptionType: fields.errorType?.trim() || split?.type,
    permanent: false,
  };
}
