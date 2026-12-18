import { useEffect, useState } from "react";
import type * as api from "api-client";
import { fetchJson } from "lib/fetch-json";
import { scheduleIdle } from "lib/schedule-idle";

// Module-level cache: Azure cost enablement is host configuration and doesn't
// flip mid-session. Sharing one fetch lets the sidebar, command palette, and
// /Cost page agree without polling.
let cachedStatus: api.AzureCostFeatureStatus | null = null;
let pendingRequest: Promise<api.AzureCostFeatureStatus | null> | null = null;

async function fetchCostStatus(): Promise<api.AzureCostFeatureStatus | null> {
  if (cachedStatus) return cachedStatus;
  if (pendingRequest) return pendingRequest;

  pendingRequest = (async () => {
    try {
      const result = await fetchJson<api.AzureCostFeatureStatus>(
        "/api/v1/admin/cost/status",
      );
      cachedStatus = result;
      return result;
    } catch {
      return null;
    } finally {
      pendingRequest = null;
    }
  })();

  return pendingRequest;
}

/** Test-only helper to reset the module cache between Vitest cases. */
export function resetCostStatusCacheForTests(): void {
  cachedStatus = null;
  pendingRequest = null;
}

/**
 * Fetches `GET /api/v1/admin/cost/status` once when `enabled` is true (Site
 * Owners only). Non-owners never call the admin cost endpoint.
 */
export function useCostStatus(enabled: boolean): {
  status: api.AzureCostFeatureStatus | null;
  loaded: boolean;
} {
  const [status, setStatus] = useState<api.AzureCostFeatureStatus | null>(() =>
    enabled ? cachedStatus : null,
  );
  const [loaded, setLoaded] = useState<boolean>(() =>
    enabled ? cachedStatus !== null : false,
  );

  useEffect(() => {
    if (!enabled) {
      setStatus(null);
      setLoaded(false);
      return;
    }
    if (cachedStatus) {
      setStatus(cachedStatus);
      setLoaded(true);
      return;
    }
    let cancelled = false;
    const cancelIdle = scheduleIdle(() => {
      if (cancelled) return;
      fetchCostStatus().then((res) => {
        if (cancelled) return;
        setStatus(res);
        setLoaded(true);
      });
    });
    return () => {
      cancelled = true;
      cancelIdle();
    };
  }, [enabled]);

  return { status, loaded };
}
