import { fetchJson, isList, requireList } from "lib/fetch-json";
import {
  consumeBootstrapPrefetch,
  consumeBootstrapPrefetchData,
} from "lib/bootstrap-prefetch";
import type { EndpointStatusCountSummary } from "lib/failure-counts";

// Shared single-flight store + short-lived cache for GET /api/v1/endpoint/status/count.
// Both the sidebar (Failed / Operations badges) and the Endpoints landing page
// need the exact same payload on initial load. Sharing one in-flight promise
// eliminates the duplicate POST /api/v1/endpoint/status/count + GET /api/v1/endpoint/endpoints
// waterfall and lets main.tsx start the fetch before React even finishes mounting.

const FRESH_TTL_MS = 4_000;

let cachedCounts: EndpointStatusCountSummary[] | null = null;
let cachedAt = 0;
let pendingRequest: Promise<EndpointStatusCountSummary[]> | null = null;
const listeners = new Set<(counts: EndpointStatusCountSummary[]) => void>();

function notify(counts: EndpointStatusCountSummary[]): void {
  for (const listener of listeners) {
    listener(counts);
  }
}

export function getCachedEndpointStatusCounts(): EndpointStatusCountSummary[] | null {
  if (cachedCounts && Date.now() - cachedAt <= FRESH_TTL_MS) {
    return cachedCounts;
  }
  const hydrated = consumeBootstrapPrefetchData<EndpointStatusCountSummary[]>(
    "statusCount",
  );
  if (isList(hydrated)) {
    cachedCounts = hydrated;
    cachedAt = Date.now();
    return cachedCounts;
  }
  return null;
}

export function subscribeEndpointStatusCounts(
  listener: (counts: EndpointStatusCountSummary[]) => void,
): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function updateCachedEndpointStatusCount(
  updated: EndpointStatusCountSummary,
): void {
  if (!cachedCounts || !updated.endpointId) return;
  const idx = cachedCounts.findIndex(
    (c) => c.endpointId?.toLowerCase() === updated.endpointId?.toLowerCase(),
  );
  if (idx >= 0) {
    cachedCounts = [
      ...cachedCounts.slice(0, idx),
      updated,
      ...cachedCounts.slice(idx + 1),
    ];
  } else {
    cachedCounts = [...cachedCounts, updated];
  }
  cachedAt = Date.now();
  notify(cachedCounts);
}

export function invalidateEndpointStatusCounts(): void {
  cachedCounts = null;
  cachedAt = 0;
}

export function fetchEndpointStatusCounts(options?: {
  force?: boolean;
}): Promise<EndpointStatusCountSummary[]> {
  const force = options?.force ?? false;
  const cached = force ? null : getCachedEndpointStatusCounts();
  if (cached) return Promise.resolve(cached);
  if (pendingRequest) {
    return pendingRequest;
  }

  const prefetched = !force
    ? consumeBootstrapPrefetch<EndpointStatusCountSummary[]>("statusCount")
    : null;

  pendingRequest = (
    prefetched ??
    fetchJson<EndpointStatusCountSummary[]>("/api/v1/endpoint/status/count")
  )
    .then((data) => {
      const list = requireList(data);
      cachedCounts = list;
      cachedAt = Date.now();
      notify(list);
      return list;
    })
    .finally(() => {
      pendingRequest = null;
    });

  return pendingRequest;
}

/** Starts loading endpoint status counts early (swallowing errors for fire-and-forget bootstrap). */
export function prefetchEndpointStatusCounts(): void {
  void fetchEndpointStatusCounts().catch(() => undefined);
}

/** Test-only helper to clear module state between Vitest cases. */
export function resetEndpointStatusStoreForTests(): void {
  cachedCounts = null;
  cachedAt = 0;
  pendingRequest = null;
  listeners.clear();
}
