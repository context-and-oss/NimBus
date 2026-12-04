import * as React from "react";
import { Button } from "components/ui/button";
import {
  Modal,
  ModalBody,
  ModalFooter,
  ModalHeader,
} from "components/ui/modal";
import { normalizeTicketId } from "functions/reported.functions";

export interface FailedActionConfirmModalProps {
  isOpen: boolean;
  action: "Resubmit" | "Skip";
  count: number;
  /** Optional extra context, e.g. classification-group disclaimer or skipped read-only count. */
  note?: string;
  onConfirm: () => void;
  onClose: () => void;
}

/**
 * Confirmation dialog for Skip (always destructive — drops the message and unblocks its session)
 * and bulk Resubmit (>1 failure). Replaces native `window.confirm`.
 */
export function FailedActionConfirmModal({
  isOpen,
  action,
  count,
  note,
  onConfirm,
  onClose,
}: FailedActionConfirmModalProps) {
  const noun = count === 1 ? "failure" : "failures";
  const isSkip = action === "Skip";

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      size="sm"
      label={`Confirm ${action.toLowerCase()}`}
    >
      <ModalHeader onClose={onClose}>
        {action} {count.toLocaleString()} {noun}?
      </ModalHeader>
      <ModalBody className="space-y-2.5 text-sm">
        {isSkip ? (
          <p className="m-0 text-foreground">
            {count === 1
              ? "This marks the failure as skipped without running its handler and unblocks any deferred messages waiting in its session."
              : `This marks ${count.toLocaleString()} failures as skipped without running their handlers and unblocks any deferred messages waiting in their sessions.`}
          </p>
        ) : (
          <p className="m-0 text-foreground">
            This sends {count.toLocaleString()} failed messages back to their
            endpoints for processing.
          </p>
        )}
        {note && <p className="m-0 text-muted-foreground">{note}</p>}
      </ModalBody>
      <ModalFooter>
        <Button variant="outline" colorScheme="gray" onClick={onClose}>
          Cancel
        </Button>
        <Button colorScheme={isSkip ? "red" : "primary"} onClick={onConfirm}>
          {action} {count > 1 ? count.toLocaleString() : ""}
        </Button>
      </ModalFooter>
    </Modal>
  );
}

export interface ReportFailuresModalProps {
  isOpen: boolean;
  count: number;
  /** When acting on a single already-reported failure, prefill its ticket and allow clearing it. */
  initialTicketId?: string;
  canClear?: boolean;
  /** Say that failures already reported keep their ticket (bulk and group Report). */
  keepsExistingTickets?: boolean;
  onSubmit: (reported: boolean, ticketId: string | null) => void;
  onClose: () => void;
}

/**
 * Ticket-capture dialog for marking one failure, a selection, or an entire error group as
 * reported (and clearing the marker on a single reported failure).
 */
export function ReportFailuresModal({
  isOpen,
  count,
  initialTicketId,
  canClear = false,
  keepsExistingTickets = false,
  onSubmit,
  onClose,
}: ReportFailuresModalProps) {
  const [value, setValue] = React.useState(initialTicketId ?? "");
  const [invalid, setInvalid] = React.useState(false);
  const inputRef = React.useRef<HTMLInputElement>(null);

  React.useEffect(() => {
    if (!isOpen) return;
    setValue(initialTicketId ?? "");
    setInvalid(false);
    const t = setTimeout(() => inputRef.current?.focus(), 20);
    return () => clearTimeout(t);
  }, [isOpen, initialTicketId]);

  const noun = count === 1 ? "failure" : "failures";

  const submit = (withInput: boolean) => {
    if (!withInput) {
      onSubmit(true, null);
      return;
    }
    const normalized = normalizeTicketId(value);
    if (normalized === undefined) {
      setInvalid(true);
      return;
    }
    onSubmit(true, normalized);
  };

  return (
    <Modal isOpen={isOpen} onClose={onClose} size="sm" label="Mark as reported">
      <ModalHeader onClose={onClose}>
        {count === 1
          ? canClear
            ? "Update reported ticket"
            : "Mark failure as reported"
          : `Mark ${count.toLocaleString()} ${noun} as reported`}
      </ModalHeader>
      <ModalBody className="space-y-3 text-sm">
        <p className="m-0 text-muted-foreground">
          Paste the ticket reference{" "}
          {count === 1 ? "this failure was" : "these failures were"} reported
          under (optional).
          {keepsExistingTickets &&
            count > 1 &&
            " Failures already reported keep their ticket."}
        </p>
        <div>
          <label
            htmlFor="failed-report-ticket"
            className="mb-1 block text-xs font-semibold text-foreground"
          >
            Ticket ID
          </label>
          <input
            ref={inputRef}
            id="failed-report-ticket"
            value={value}
            onChange={(e) => {
              setValue(e.target.value);
              setInvalid(false);
            }}
            onKeyDown={(e) => {
              if (e.key === "Enter") submit(true);
            }}
            placeholder="e.g. INC0428771 or OPS-42"
            autoComplete="off"
            className="w-full rounded-nb-sm border border-border-strong bg-background px-2.5 py-2 font-mono text-[12.5px] text-foreground outline-hidden focus:border-status-info focus:ring-2 focus:ring-status-info-50"
          />
          {invalid && (
            <p role="alert" className="mt-1 text-[11.5px] text-status-danger">
              Letters, digits, &quot;.&quot;, &quot;_&quot; and &quot;-&quot;
              only (max 64 chars).
            </p>
          )}
        </div>
      </ModalBody>
      <ModalFooter className="flex-wrap justify-between">
        <div>
          {canClear ? (
            <Button
              size="sm"
              variant="ghost"
              colorScheme="red"
              onClick={() => onSubmit(false, null)}
            >
              Clear reported
            </Button>
          ) : (
            <button
              type="button"
              onClick={() => submit(false)}
              className="text-xs text-muted-foreground underline hover:text-primary-600"
            >
              Mark without a ticket
            </button>
          )}
        </div>
        <div className="flex items-center gap-2">
          <Button
            size="sm"
            variant="outline"
            colorScheme="gray"
            onClick={onClose}
          >
            Cancel
          </Button>
          <Button size="sm" colorScheme="primary" onClick={() => submit(true)}>
            Mark reported
          </Button>
        </div>
      </ModalFooter>
    </Modal>
  );
}
