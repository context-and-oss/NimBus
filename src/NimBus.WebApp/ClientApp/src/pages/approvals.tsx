import { useCallback, useEffect, useMemo, useState } from "react";
import { useSearchParams } from "react-router-dom";
import * as api from "api-client";
import { errorMessage } from "api-client/problem";
import Page from "components/page";
import { Badge } from "components/ui/badge";
import { Button } from "components/ui/button";
import { EmptyState } from "components/ui/empty-state";
import { SidePanel } from "components/ui/side-panel";
import Loading from "components/loading/loading";
import { ApprovalPanel } from "components/approvals/approval-panel";
import { expiresIn, expiresSoon, requesterOf, stateBadge } from "components/approvals/approval-model";
import { formatMoment } from "functions/endpoint.functions";
import { cn } from "lib/utils";

type Filter = "pending" | "decided";

const TH = "px-3 py-2 text-left font-mono text-[10.5px] font-semibold uppercase tracking-[0.1em] text-muted-foreground";
const TD = "px-3 py-2.5 align-top text-sm";

/**
 * The Approvals inbox (Spec 051 §3.5): the requests an agent filed for a person to correct a
 * failed message, on the endpoints the person may act on. Opening one shows it in a side panel;
 * the open request lives in the URL so a notification can link to it.
 */
const Approvals = () => {
  const client = useMemo(() => new api.Client(api.CookieAuth()), []);
  const [params, setParams] = useSearchParams();
  const filter: Filter = params.get("state") === "decided" ? "decided" : "pending";
  const open = params.get("open") ?? undefined;

  const [list, setList] = useState<api.ApprovalList>();
  const [error, setError] = useState<{ text: string; unavailable: boolean }>();
  const [loading, setLoading] = useState(true);

  const load = useCallback(() => {
    let cancelled = false;
    setLoading(true);
    client
      .getApprovals(filter)
      .then((loaded) => {
        if (cancelled) return;
        setList(loaded);
        setError(undefined);
      })
      .catch((e) => {
        if (cancelled) return;
        setError({ text: errorMessage(e), unavailable: (e as api.SwaggerException)?.status === 501 });
      })
      .finally(() => !cancelled && setLoading(false));
    return () => {
      cancelled = true;
    };
  }, [client, filter]);

  useEffect(() => load(), [load]);

  const select = (next: Record<string, string | undefined>, replace = false) => {
    const updated = new URLSearchParams(params);
    for (const [key, value] of Object.entries(next)) {
      if (value) updated.set(key, value);
      else updated.delete(key);
    }
    setParams(updated, { replace });
  };

  const now = new Date();
  const items = list?.items ?? [];
  const pending = list?.pending ?? 0;

  return (
    <Page
      title="Approvals"
      subtitle="Fields an agent believes are wrong in a failed message. You enter the corrected values and decide; nothing is sent until then."
      actions={
        <div role="tablist" aria-label="Requests to show" className="flex rounded-nb-md border border-border bg-card p-0.5">
          {(["pending", "decided"] as const).map((value) => (
            <button
              key={value}
              type="button"
              role="tab"
              aria-selected={filter === value}
              onClick={() => select({ state: value === "pending" ? undefined : value, open: undefined })}
              className={cn(
                "rounded-nb-sm px-3 py-1 text-sm font-semibold transition-colors",
                filter === value ? "bg-primary text-primary-foreground" : "text-muted-foreground hover:bg-muted",
              )}
            >
              {value === "pending" ? `Waiting${list ? ` (${pending})` : ""}` : "Decided"}
            </button>
          ))}
        </div>
      }
    >
      <div className="flex min-w-0 flex-1 flex-col">
        {error ? (
          error.unavailable ? (
            <EmptyState icon="◌" title="Approval requests are not available here" description={error.text} />
          ) : (
            <p role="alert" className="text-status-danger">
              {error.text}
            </p>
          )
        ) : loading && !list ? (
          <Loading />
        ) : items.length === 0 ? (
          <EmptyState
            icon="✓"
            tone={filter === "pending" ? "success" : "muted"}
            title={filter === "pending" ? "Nothing is waiting for you" : "No decided requests"}
            description={
              filter === "pending"
                ? "When an agent flags a field of a failed message on an endpoint you may act on, the request appears here. An endpoint's Owner lists the fields that may be flagged on its Ownership tab."
                : "Requests that were approved, rejected, expired or overtaken by a change to their message are listed here for 30 days."
            }
          />
        ) : (
          <div className="overflow-x-auto rounded-nb-md border border-border bg-card">
            <table className="w-full border-collapse">
              <thead>
                <tr className="border-b border-border">
                  <th className={TH}>Endpoint and event type</th>
                  <th className={TH}>What the agent says</th>
                  <th className={TH}>Fields</th>
                  <th className={TH}>Requested by</th>
                  <th className={TH}>{filter === "pending" ? "Expires" : "Outcome"}</th>
                  <th className={TH} />
                </tr>
              </thead>
              <tbody>
                {items.map((item) => {
                  const expires = item.expiresAtUtc?.toDate();
                  return (
                    <tr
                      key={item.requestId}
                      className={cn("border-b border-border last:border-b-0 hover:bg-muted", open === item.requestId && "bg-muted")}
                    >
                      <td className={TD}>
                        <div className="font-bold">{item.endpointId}</div>
                        <div className="font-mono text-xs text-muted-foreground">{item.eventTypeId}</div>
                      </td>
                      <td className={cn(TD, "max-w-[28rem]")}>
                        <div className="line-clamp-2" title={item.summary}>
                          {item.summary}
                        </div>
                      </td>
                      <td className={cn(TD, "tabular-nums")}>{item.fieldCount}</td>
                      <td className={TD}>
                        <div>{requesterOf(item)}</div>
                        <div className="text-xs text-muted-foreground">{formatMoment(item.createdAtUtc, true)}</div>
                      </td>
                      <td className={TD}>
                        {filter === "pending" ? (
                          <span className={cn(expiresSoon(expires, now) && "font-bold text-status-warning-ink")}>{expiresIn(expires, now)}</span>
                        ) : (
                          <>
                            <Badge variant={stateBadge(item.state)}>{item.state}</Badge>
                            {item.decidedBy && <div className="mt-0.5 text-xs text-muted-foreground">{item.decidedBy}</div>}
                          </>
                        )}
                      </td>
                      <td className={cn(TD, "text-right")}>
                        <Button
                          size="sm"
                          variant={filter === "pending" ? "solid" : "outline"}
                          aria-label={`${filter === "pending" ? "Review" : "Open"} the request for ${item.eventTypeId} on ${item.endpointId}`}
                          onClick={() => select({ open: item.requestId })}
                        >
                          {filter === "pending" ? "Review" : "Open"}
                        </Button>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
      </div>

      <SidePanel isOpen={Boolean(open)} onClose={() => select({ open: undefined })} label="Approval request">
        {open && <ApprovalPanel requestId={open} onClose={() => select({ open: undefined })} onChanged={load} />}
      </SidePanel>
    </Page>
  );
};

export default Approvals;
