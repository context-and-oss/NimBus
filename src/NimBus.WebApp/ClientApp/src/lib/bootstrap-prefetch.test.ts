import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  fetchEndpointStatusCounts,
  getCachedEndpointStatusCounts,
  resetEndpointStatusStoreForTests,
  updateCachedEndpointStatusCount,
} from "./endpoint-status-store";
import { isDashboardTokenMode } from "./monitor-token";

// Exercise the actual classic script, which runs before the app module loads.
const runPrefetch = new Function(
  readFileSync(
    resolve(import.meta.dirname, "../../public/prefetch.js"),
    "utf8",
  ),
);

afterEach(() => {
  history.replaceState(null, "", "/");
  delete window.__nimbusPrefetch;
  vi.unstubAllGlobals();
  vi.useRealTimers();
  resetEndpointStatusStoreForTests();
});

describe("early API requests", () => {
  it.each(["/Monitor", "/monitor/"])("leaves %s token walls alone", (path) => {
    history.replaceState(null, "", path + "#other=1&token=demo");
    const fetch = vi.fn().mockResolvedValue(Response.json({}));
    vi.stubGlobal("fetch", fetch);
    runPrefetch();
    expect(fetch).not.toHaveBeenCalled();
    expect(isDashboardTokenMode()).toBe(true);
  });

  it("uses the same status request even if it completes before React starts", async () => {
    const fetch = vi.fn(() =>
      Promise.resolve(Response.json([{ endpointId: "A" }])),
    );
    vi.stubGlobal("fetch", fetch);
    runPrefetch();
    await window.__nimbusPrefetch!.statusCount;
    await fetchEndpointStatusCounts();
    expect(getCachedEndpointStatusCounts()).toEqual([{ endpointId: "A" }]);
    expect(fetch).toHaveBeenCalledTimes(3);
    expect(window.__nimbusPrefetch!.statusCountData).toBeUndefined();
  });

  it("does not resurrect a consumed in-flight payload after a row refresh", async () => {
    vi.useFakeTimers();
    vi.stubGlobal("fetch", () =>
      Promise.resolve(Response.json([{ endpointId: "A", failedCount: 2 }])),
    );
    runPrefetch();
    await fetchEndpointStatusCounts();
    updateCachedEndpointStatusCount({ endpointId: "A", failedCount: 0 });
    vi.advanceTimersByTime(5_000);
    expect(getCachedEndpointStatusCounts()).toBeNull();
  });
});
