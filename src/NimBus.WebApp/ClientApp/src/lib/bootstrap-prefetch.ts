export interface BootstrapPrefetchMap {
  statusCount?: Promise<unknown>;
  statusCountData?: unknown;
  access?: Promise<unknown>;
  accessData?: unknown;
  firing?: Promise<unknown>;
  firingData?: unknown;
}

type PrefetchKey = "statusCount" | "access" | "firing";

declare global {
  interface Window {
    __nimbusBooted?: boolean;
    __nimbusPrefetch?: BootstrapPrefetchMap;
  }
}

/**
 * Synchronously consumes a prefetched payload that already resolved before
 * React mounted, avoiding an initial loading-skeleton frame and second layout.
 */
export function consumeBootstrapPrefetchData<T>(key: PrefetchKey): T | null {
  if (typeof window === "undefined") return null;
  const map = window.__nimbusPrefetch;
  const dataKey = `${key}Data` as keyof BootstrapPrefetchMap;
  if (!map || map[dataKey] === undefined) return null;
  const data = map[dataKey] as T;
  delete map[dataKey];
  delete map[key];
  return data;
}

/**
 * Consumes a one-shot API promise kicked off by `/prefetch.js` while the app
 * bundle was still downloading. Returns `null` when unavailable or already used.
 */
export function consumeBootstrapPrefetch<T>(
  key: PrefetchKey,
): Promise<T> | null {
  if (typeof window === "undefined") return null;
  const map = window.__nimbusPrefetch;
  if (!map || !map[key]) return null;
  const promise = map[key] as Promise<T>;
  delete map[key];
  delete map[`${key}Data`];
  return promise;
}
