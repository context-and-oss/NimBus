import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from "react";
import { useAccess } from "hooks/use-access";
import { scheduleIdle } from "lib/schedule-idle";
import {
  AGENT_KEY_ANOMALIES_URL,
  type AgentApiAnomalyReportData,
} from "components/admin/agent-keys-model";

/** Polling cadence for active agent API traffic anomalies (Site Owners only). */
export const AGENT_ANOMALIES_POLL_MS = 30_000;

export interface AgentAnomaliesState {
  report: AgentApiAnomalyReportData | undefined;
  refresh: () => void;
}

const AgentAnomaliesContext = createContext<AgentAnomaliesState | undefined>(undefined);

/** Validates that a JSON response has the expected anomaly report shape. */
export function parseAnomalyReport(data: unknown): AgentApiAnomalyReportData | undefined {
  if (!data || typeof data !== "object") return undefined;
  const candidate = data as Partial<AgentApiAnomalyReportData>;
  if (!Array.isArray(candidate.anomalies)) return undefined;
  return {
    windowMinutes: typeof candidate.windowMinutes === "number" ? candidate.windowMinutes : 5,
    hasCritical: Boolean(candidate.hasCritical),
    anomalies: candidate.anomalies,
  };
}

/**
 * Polls GET /api/v1/admin/agent-keys/anomalies while enabled and the tab is visible.
 * Fail-soft: network or authorization errors clear/omit the report without breaking the shell.
 */
export function useAgentAnomaliesPoll(options: { enabled?: boolean; pollMs?: number } = {}): AgentAnomaliesState {
  const { enabled = true, pollMs = AGENT_ANOMALIES_POLL_MS } = options;
  const [report, setReport] = useState<AgentApiAnomalyReportData>();
  const [version, setVersion] = useState(0);
  const controllerRef = useRef<AbortController | null>(null);

  const refresh = useCallback(() => {
    setVersion((v) => v + 1);
  }, []);

  useEffect(() => {
    if (!enabled) {
      setReport(undefined);
      return;
    }

    let active = true;

    const load = async () => {
      controllerRef.current?.abort();
      const controller = new AbortController();
      controllerRef.current = controller;
      try {
        const response = await fetch(AGENT_KEY_ANOMALIES_URL, {
          credentials: "same-origin",
          signal: controller.signal,
        });
        if (!response.ok) {
          if (active && !controller.signal.aborted) setReport(undefined);
          return;
        }
        const parsed = parseAnomalyReport(await response.json().catch(() => undefined));
        if (active && !controller.signal.aborted) setReport(parsed);
      } catch {
        // Fail-soft: a transient network failure should never disrupt navigation.
      }
    };

    const cancelIdle = scheduleIdle(() => {
      if (active) void load();
    });

    const timer =
      pollMs > 0
        ? window.setInterval(() => {
            if (document.visibilityState === "visible") void load();
          }, pollMs)
        : undefined;

    return () => {
      active = false;
      cancelIdle();
      controllerRef.current?.abort();
      controllerRef.current = null;
      if (timer !== undefined) window.clearInterval(timer);
    };
  }, [enabled, pollMs, version]);

  return { report, refresh };
}

/**
 * Shares a single site-Owner-gated anomaly poll across AppShell (global banner, Sidebar,
 * Settings overview, and Agent keys panel) so the browser never sends duplicate polls.
 */
export function AgentAnomaliesProvider({
  children,
  pollMs = AGENT_ANOMALIES_POLL_MS,
}: {
  children: ReactNode;
  pollMs?: number;
}) {
  const { access } = useAccess();
  const canManageSite = access?.canManageAccessControl ?? false;
  const state = useAgentAnomaliesPoll({ enabled: canManageSite, pollMs });
  return <AgentAnomaliesContext.Provider value={state}>{children}</AgentAnomaliesContext.Provider>;
}

/**
 * Returns the shared anomaly state when inside {@link AgentAnomaliesProvider}, or polls
 * directly (site-Owner-gated) when mounted standalone.
 */
export function useAgentAnomalies(): AgentAnomaliesState {
  const ctx = useContext(AgentAnomaliesContext);
  const { access } = useAccess();
  const canManageSite = !ctx && (access?.canManageAccessControl ?? false);
  const fallback = useAgentAnomaliesPoll({ enabled: canManageSite });
  return ctx ?? fallback;
}

/**
 * Returns the shared anomaly state when inside {@link AgentAnomaliesProvider}, or undefined
 * when mounted standalone without triggering an independent fetch.
 */
export function useAgentAnomaliesOptional(): AgentAnomaliesState | undefined {
  return useContext(AgentAnomaliesContext);
}
