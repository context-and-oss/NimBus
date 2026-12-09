import { useState } from "react";
import { Link } from "react-router-dom";
import { cn } from "lib/utils";
import { useAgentAnomalies } from "hooks/use-agent-anomalies";
import {
  anomalyFingerprint,
  formatAnomalySentence,
} from "components/admin/agent-keys-model";

const AlertIcon = () => (
  <svg className="h-4 w-4 shrink-0" viewBox="0 0 16 16" fill="none" aria-hidden="true">
    <path
      d="M8 2.2 14.2 13H1.8L8 2.2z"
      stroke="currentColor"
      strokeWidth="1.5"
      strokeLinejoin="round"
    />
    <path d="M8 6.4v3" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
    <circle cx="8" cy="11.3" r="0.85" fill="currentColor" />
  </svg>
);

const CloseIcon = () => (
  <svg className="h-3.5 w-3.5" viewBox="0 0 16 16" fill="none" aria-hidden="true">
    <path
      d="M4 4l8 8M12 4l-8 8"
      stroke="currentColor"
      strokeWidth="1.6"
      strokeLinecap="round"
    />
  </svg>
);

/**
 * Slim global alert banner displayed below the Topbar whenever an active agent API traffic
 * anomaly is observed on this instance (Site Owners only). Dismissing hides the current
 * anomaly set until a new anomaly appears, an existing anomaly escalates, or the page reloads.
 */
export default function AgentAnomalyBanner() {
  const { report } = useAgentAnomalies();
  const [dismissedFingerprint, setDismissedFingerprint] = useState<string | null>(null);

  if (!report || report.anomalies.length === 0) return null;

  const fingerprint = anomalyFingerprint(report);
  if (dismissedFingerprint === fingerprint) return null;

  const worst = report.anomalies[0];
  const extraCount = report.anomalies.length - 1;
  const critical = report.hasCritical;

  return (
    <div
      role="alert"
      className={cn(
        "flex flex-wrap items-center gap-x-3 gap-y-1.5 border-b px-5 py-2 text-[13px]",
        critical
          ? "border-status-danger/30 bg-status-danger-50 text-status-danger-ink dark:border-red-900/60 dark:bg-red-950/50 dark:text-red-200"
          : "border-status-warning/30 bg-status-warning-50 text-status-warning-ink dark:border-yellow-900/60 dark:bg-yellow-950/50 dark:text-yellow-200",
      )}
    >
      <AlertIcon />
      <p className="m-0 flex-1 min-w-[16rem] leading-snug">
        <strong className="font-semibold">Agent traffic alert:</strong>{" "}
        {formatAnomalySentence(worst, report.windowMinutes)}
        {extraCount > 0 && (
          <span className="ml-1.5 font-mono text-xs opacity-85">
            (+{extraCount} more)
          </span>
        )}
      </p>
      <div className="flex items-center gap-2 shrink-0">
        <Link
          to="/Settings/agent-keys"
          className={cn(
            "inline-flex items-center rounded-md border px-2.5 py-1 text-xs font-semibold no-underline transition-colors",
            critical
              ? "border-status-danger/40 bg-white/70 text-status-danger-ink hover:bg-white dark:border-red-800 dark:bg-red-950/70 dark:text-red-100 dark:hover:bg-red-900/60"
              : "border-status-warning/40 bg-white/70 text-status-warning-ink hover:bg-white dark:border-yellow-800 dark:bg-yellow-950/70 dark:text-yellow-100 dark:hover:bg-yellow-900/60",
          )}
        >
          Inspect &amp; Revoke →
        </Link>
        <button
          type="button"
          aria-label="Dismiss agent traffic alert"
          onClick={() => setDismissedFingerprint(fingerprint)}
          className="inline-flex h-6 w-6 items-center justify-center rounded-md opacity-75 transition-opacity hover:opacity-100 focus:outline-hidden focus:ring-2 focus:ring-current"
        >
          <CloseIcon />
        </button>
      </div>
    </div>
  );
}
