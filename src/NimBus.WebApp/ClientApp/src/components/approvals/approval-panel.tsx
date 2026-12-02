import { useCallback, useEffect, useMemo, useState } from "react";
import { Link } from "react-router-dom";
import * as api from "api-client";
import { errorMessage, problemOf } from "api-client/problem";
import { Badge } from "components/ui/badge";
import { Button } from "components/ui/button";
import { Input } from "components/ui/input";
import { Select } from "components/ui/select";
import { Textarea } from "components/ui/textarea";
import Loading from "components/loading/loading";
import { formatMoment } from "functions/endpoint.functions";
import { notifySuccess } from "functions/notifications.functions";
import {
  approveProblem,
  enteredValues,
  expiresIn,
  inputProblem,
  messageRoute,
  requesterOf,
  stateBadge,
  stateMeaning,
  type ValueKind,
} from "./approval-model";

export interface ApprovalPanelProps {
  requestId: string;
  onClose: () => void;
  /** Called after a decision was stored, or when the request turned out to be decided already. */
  onChanged: () => void;
}

const kindOf = (field: api.ApprovalField): ValueKind =>
  field.valueKind === "number" || field.valueKind === "boolean" ? field.valueKind : "text";

const label = "font-mono text-[10.5px] uppercase tracking-[0.1em] text-muted-foreground";

/**
 * One approval request (Spec 051 §3.5): the message, the caller and its summary, and for each
 * suspect field the value in the message, the caller's evidence and an empty input. The person
 * types each value or copies the evidence into its input, one field at a time. Nothing here
 * accepts all the evidence at once, and a field whose input is left empty is not changed.
 */
export const ApprovalPanel = ({ requestId, onClose, onChanged }: ApprovalPanelProps) => {
  const client = useMemo(() => new api.Client(api.CookieAuth()), []);
  const [detail, setDetail] = useState<api.ApprovalDetail>();
  const [loadError, setLoadError] = useState<string>();
  const [inputs, setInputs] = useState<Record<string, string>>({});
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState<"approve" | "reject">();
  const [problem, setProblem] = useState<string>();

  const load = useCallback(
    () =>
      client
        .getApproval(requestId)
        .then((loaded) => {
          setDetail(loaded);
          setLoadError(undefined);
        })
        .catch((e) => setLoadError(errorMessage(e))),
    [client, requestId],
  );

  useEffect(() => {
    setDetail(undefined);
    setInputs({});
    setNote("");
    setProblem(undefined);
    void load();
  }, [load]);

  const fields = detail?.fields ?? [];
  const pending = detail?.state === "Pending";
  const typed = fields.map((field) => ({ path: field.path ?? "", kind: kindOf(field) }));
  const blocked = detail ? approveProblem(inputs, typed, detail.messageAvailable ?? false) : undefined;
  const changing = enteredValues(inputs, typed.map((f) => f.path)).length;

  const decide = (decision: "approve" | "reject") => {
    setBusy(decision);
    setProblem(undefined);
    const call =
      decision === "approve"
        ? client.postApprovalApprove(
            requestId,
            new api.ApprovalDecision({
              values: enteredValues(inputs, typed.map((f) => f.path)).map((v) => new api.ApprovalValue(v)),
              note: note.trim() || undefined,
            }),
          )
        : client.postApprovalReject(requestId, new api.ApprovalRejection({ note: note.trim() || undefined }));
    call
      .then((decided) => {
        setDetail(decided);
        notifySuccess(
          decision === "approve"
            ? "Approved. The message is being resubmitted with the corrected values."
            : "Rejected. Nothing was sent.",
        );
        onChanged();
      })
      .catch((e) => {
        setProblem(errorMessage(e));
        // Somebody else decided it, it expired, or the message changed: show what it is now.
        if (problemOf(e)?.status === 409 || (e as api.SwaggerException)?.status === 409) {
          void load();
          onChanged();
        }
      })
      .finally(() => setBusy(undefined));
  };

  return (
    <>
      <header className="flex items-start justify-between gap-4 border-b border-border px-6 pb-3.5 pt-4">
        <div className="flex min-w-0 flex-col gap-1">
          <div className="font-mono text-[11px] text-muted-foreground">Approvals / Request</div>
          <h2 className="m-0 flex items-center gap-2.5 text-[21px] font-extrabold">
            <span className="truncate">{detail?.eventTypeId ?? "Loading…"}</span>
            {detail && <Badge variant={stateBadge(detail.state)}>{detail.state}</Badge>}
          </h2>
          {detail && (
            <div className="text-[13px] text-muted-foreground">
              Event{" "}
              <Link className="font-mono text-primary hover:underline" to={messageRoute(detail.endpointId ?? "", detail.eventId ?? "")}>
                {detail.eventId}
              </Link>{" "}
              on{" "}
              <Link className="font-bold text-foreground hover:underline" to={`/Endpoints/Details/${encodeURIComponent(detail.endpointId ?? "")}`}>
                {detail.endpointId}
              </Link>
            </div>
          )}
        </div>
        <Button variant="ghost" size="sm" aria-label="Close" onClick={onClose}>
          Close
        </Button>
      </header>

      <div className="flex-1 space-y-5 overflow-y-auto px-6 py-4">
        {loadError && (
          <p role="alert" className="text-status-danger">
            {loadError}
          </p>
        )}
        {!detail && !loadError && <Loading />}
        {detail && (
          <>
            {(!pending || !detail.messageAvailable) && (
              <p
                role="status"
                className="mt-0 rounded-nb-md border border-border bg-status-warning-50 px-3 py-2 text-sm text-status-warning-ink"
              >
                {pending
                  ? "The message changed since this request was filed: it was resubmitted, skipped or failed again. The request can only be rejected."
                  : stateMeaning(detail.state, Boolean(detail.operationId))}
                {detail.detail && !pending && <span className="block text-xs">{detail.detail}</span>}
              </p>
            )}

            <dl className="mt-0 grid grid-cols-[repeat(auto-fit,minmax(11rem,1fr))] gap-x-6 gap-y-3 text-sm">
              <div>
                <dt className={label}>Requested by</dt>
                <dd className="m-0">{requesterOf(detail)}</dd>
              </div>
              <div>
                <dt className={label}>Filed</dt>
                <dd className="m-0">{formatMoment(detail.createdAtUtc, true)}</dd>
              </div>
              {pending ? (
                <div>
                  <dt className={label}>Expires</dt>
                  <dd className="m-0">
                    {expiresIn(detail.expiresAtUtc?.toDate(), new Date())}{" "}
                    <span className="text-muted-foreground">({formatMoment(detail.expiresAtUtc, true)})</span>
                  </dd>
                </div>
              ) : (
                <div>
                  <dt className={label}>{detail.decidedBy ? "Decided by" : "Closed"}</dt>
                  <dd className="m-0">
                    {detail.decidedBy ? `${detail.decidedBy}, ` : ""}
                    {formatMoment(detail.decidedAtUtc, true)}
                  </dd>
                </div>
              )}
              {detail.operationId && (
                <div>
                  <dt className={label}>Operation</dt>
                  <dd className="m-0 truncate font-mono text-xs" title={detail.operationId}>
                    {detail.operationId}
                  </dd>
                </div>
              )}
            </dl>

            <section aria-label="What the agent says">
              <h3 className="m-0 mb-1.5 flex items-center gap-2 text-sm font-bold">
                What the agent says <Badge variant="warning">Unverified</Badge>
              </h3>
              <p className="m-0 whitespace-pre-wrap rounded-nb-md border border-border bg-muted px-3 py-2 text-sm">{detail.summary}</p>
            </section>

            <section aria-label="Suspect fields" className="space-y-3">
              <h3 className="m-0 text-sm font-bold">
                {fields.length === 1 ? "The field it believes is wrong" : `The ${fields.length} fields it believes are wrong`}
              </h3>
              {fields.map((field) => {
                const path = field.path ?? "";
                const kind = kindOf(field);
                const value = inputs[path] ?? "";
                const invalid = inputProblem(value, kind);
                const set = (next: string) => setInputs((current) => ({ ...current, [path]: next }));
                return (
                  <div key={path} className="rounded-nb-md border border-border">
                    <div className="border-b border-border px-3 py-2">
                      <div className="font-mono text-[13px] font-bold">{path}</div>
                      <div className="text-xs text-muted-foreground">{field.reason}</div>
                    </div>
                    <div className="grid grid-cols-1 gap-3 px-3 py-2.5 md:grid-cols-3">
                      <div>
                        <div className={label}>In the message</div>
                        <div className="break-all font-mono text-sm">
                          {field.currentValue ?? <span className="text-muted-foreground">{detail.messageAvailable ? "(empty)" : "(no longer shown)"}</span>}
                        </div>
                      </div>
                      <div>
                        <div className={`${label} flex items-center gap-1.5`}>
                          Evidence {field.evidence && <Badge variant="warning" size="sm">Unverified</Badge>}
                        </div>
                        {field.evidence ? (
                          <>
                            <div className="break-all font-mono text-sm">{field.evidence.value}</div>
                            <div className="text-xs text-muted-foreground">
                              {field.evidence.entity}.{field.evidence.field}, as the agent read it {formatMoment(field.evidence.readAtUtc, true)}
                            </div>
                            {pending && (
                              <Button
                                className="mt-1"
                                variant="outline"
                                size="xs"
                                aria-label={`Copy the evidence for ${path} into its input`}
                                onClick={() => set(field.evidence?.value ?? "")}
                              >
                                Copy to input
                              </Button>
                            )}
                          </>
                        ) : (
                          <div className="text-sm text-muted-foreground">None attached</div>
                        )}
                      </div>
                      <div>
                        <div className={label}>Corrected value</div>
                        {pending ? (
                          <>
                            {kind === "boolean" ? (
                              <Select aria-label={`Corrected value for ${path}`} value={value} onChange={(e) => set(e.target.value)}>
                                <option value="">Not changed</option>
                                <option value="true">true</option>
                                <option value="false">false</option>
                              </Select>
                            ) : (
                              <Input
                                aria-label={`Corrected value for ${path}`}
                                inputMode={kind === "number" ? "decimal" : undefined}
                                placeholder="Leave empty to keep the value"
                                error={Boolean(invalid)}
                                value={value}
                                onChange={(e) => set(e.target.value)}
                              />
                            )}
                            {invalid && (
                              <p role="alert" className="m-0 mt-1 text-xs text-status-danger">
                                {invalid}
                              </p>
                            )}
                          </>
                        ) : (
                          <div className="break-all font-mono text-sm">
                            {field.enteredValue ?? <span className="text-muted-foreground">Not changed</span>}
                          </div>
                        )}
                      </div>
                    </div>
                  </div>
                );
              })}
            </section>

            <section aria-label="Note">
              <h3 className="m-0 mb-1.5 text-sm font-bold">Note {pending && <span className="font-normal text-muted-foreground">(optional, returned to the agent)</span>}</h3>
              {pending ? (
                <Textarea aria-label="Note for the agent" rows={2} maxLength={1000} value={note} onChange={(e) => setNote(e.target.value)} />
              ) : (
                <p className="m-0 whitespace-pre-wrap text-sm">{detail.note || <span className="text-muted-foreground">None</span>}</p>
              )}
            </section>
          </>
        )}
      </div>

      {detail && pending && (
        <footer className="flex flex-wrap items-center justify-between gap-3 border-t border-border px-6 py-3">
          <p role={problem ? "alert" : undefined} className={problem ? "m-0 text-sm text-status-danger" : "m-0 text-sm text-muted-foreground"}>
            {problem ??
              blocked ??
              `${changing} ${changing === 1 ? "field" : "fields"} will change. NimBus resubmits the message once; fields left empty are not changed.`}
          </p>
          <div className="flex gap-2">
            <Button variant="outline" colorScheme="red" isLoading={busy === "reject"} disabled={Boolean(busy)} onClick={() => decide("reject")}>
              Reject
            </Button>
            <Button isLoading={busy === "approve"} disabled={Boolean(busy) || Boolean(blocked)} onClick={() => decide("approve")}>
              Approve and resubmit
            </Button>
          </div>
        </footer>
      )}
    </>
  );
};

export default ApprovalPanel;
