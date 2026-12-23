import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  fetchEndpointStatusCounts,
  getCachedEndpointStatusCounts,
  resetEndpointStatusStoreForTests,
  subscribeEndpointStatusCounts,
  updateCachedEndpointStatusCount,
} from "./endpoint-status-store";

describe("endpoint-status-store", () => {
  beforeEach(() => {
    resetEndpointStatusStoreForTests();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    resetEndpointStatusStoreForTests();
  });

  it("deduplicates concurrent callers onto a single GET /api/v1/endpoint/status/count request", async () => {
    let resolveFetch!: (value: Response) => void;
    const fetchMock = vi.fn(
      () =>
        new Promise<Response>((resolve) => {
          resolveFetch = resolve;
        }),
    );
    vi.stubGlobal("fetch", fetchMock);

    const a = fetchEndpointStatusCounts();
    const b = fetchEndpointStatusCounts();
    expect(fetchMock).toHaveBeenCalledTimes(1);

    resolveFetch(
      new Response(JSON.stringify([{ endpointId: "Billing", failedCount: 2 }]), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );

    const [resA, resB] = await Promise.all([a, b]);
    expect(resA).toEqual([{ endpointId: "Billing", failedCount: 2 }]);
    expect(resB).toBe(resA);
    expect(getCachedEndpointStatusCounts()).toBe(resA);
  });

  it("notifies subscribers when a single endpoint status is refreshed", async () => {
    const fetchMock = vi.fn(() =>
      Promise.resolve(
        new Response(
          JSON.stringify([
            { endpointId: "Billing", failedCount: 2, subscriptionStatus: "active" },
          ]),
          { status: 200, headers: { "Content-Type": "application/json" } },
        ),
      ),
    );
    vi.stubGlobal("fetch", fetchMock);

    await fetchEndpointStatusCounts();
    const observed: unknown[] = [];
    const unsubscribe = subscribeEndpointStatusCounts((next) => observed.push(next));

    updateCachedEndpointStatusCount({
      endpointId: "Billing",
      failedCount: 2,
      subscriptionStatus: "disabled",
    });

    unsubscribe();
    expect(observed).toHaveLength(1);
    expect(observed[0]).toEqual([
      { endpointId: "Billing", failedCount: 2, subscriptionStatus: "disabled" },
    ]);
  });

  it("does not pin a failed fetch in cache so subsequent callers retry", async () => {
    let attempt = 0;
    const fetchMock = vi.fn(() => {
      attempt++;
      if (attempt === 1) {
        return Promise.resolve(new Response("error", { status: 500 }));
      }
      return Promise.resolve(
        new Response(JSON.stringify([{ endpointId: "Crm", failedCount: 0 }]), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        }),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    await expect(fetchEndpointStatusCounts()).rejects.toThrow("HTTP 500");
    const recovered = await fetchEndpointStatusCounts();
    expect(recovered).toEqual([{ endpointId: "Crm", failedCount: 0 }]);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it.each(["{}", "", "[null]"])(
    "rejects a successful answer that is not a list of endpoints (%j) and does not cache it",
    async (body) => {
      vi.stubGlobal(
        "fetch",
        vi.fn(() => Promise.resolve(new Response(body, { status: 200 }))),
      );

      await expect(fetchEndpointStatusCounts()).rejects.toThrow("not a list");
      expect(getCachedEndpointStatusCounts()).toBeNull();
    },
  );

  it("does not keep a prefetched list with an empty entry", () => {
    window.__nimbusPrefetch = { statusCountData: [null] };

    expect(getCachedEndpointStatusCounts()).toBeNull();
  });
});
