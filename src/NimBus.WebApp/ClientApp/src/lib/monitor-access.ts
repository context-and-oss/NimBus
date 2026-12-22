import * as api from "api-client";
export { readDashboardToken, isDashboardTokenMode } from "./monitor-token";

/** Header carrying a Monitor dashboard token; the server admits it on /api/v1/monitor/feed/* only. */
export const DASHBOARD_TOKEN_HEADER = "X-NimBus-Dashboard-Token";

/**
 * The API client the Monitor uses. With a token, every request carries it in the header and no
 * cookies, so the wall is a token-only caller even in a browser that is signed in.
 */
export function createMonitorClient(token?: string): api.Client {
  if (!token) return new api.Client(api.CookieAuth());

  const tokenFetch = (url: RequestInfo, init?: RequestInit): Promise<Response> => {
    const headers = new Headers(init?.headers);
    headers.set(DASHBOARD_TOKEN_HEADER, token);
    return window.fetch(url, { ...init, headers, credentials: "omit" });
  };
  return new api.Client(api.CookieAuth(), undefined, { fetch: tokenFetch });
}

/** Why the feed refused the caller, from an api-client error. */
export type FeedAccessError = "unauthorized" | "forbidden";

export function feedAccessError(error: unknown): FeedAccessError | undefined {
  const status = (error as { status?: unknown } | null)?.status;
  if (status === 401) return "unauthorized";
  if (status === 403) return "forbidden";
  return undefined;
}
