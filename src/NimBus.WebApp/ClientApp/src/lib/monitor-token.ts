// Pure URL-fragment helpers for Monitor dashboard token mode. Kept separate
// from monitor-access.ts so the eager entry shell (main.tsx / app.tsx) never
// pulls api-client (and moment.js) into the initial bundle.

/**
 * The dashboard token in the URL fragment, `/Monitor#token=nbdt_…`. A fragment is never sent to
 * the server, so the token stays out of request logs and Referer headers. It is read once per
 * page load and kept in memory; it is never written to storage, logs or error messages.
 */
export function readDashboardToken(hash: string = window.location.hash): string | undefined {
  const params = new URLSearchParams(hash.startsWith("#") ? hash.slice(1) : hash);
  const token = params.get("token")?.trim();
  return token ? token : undefined;
}

export function isMonitorPath(pathname: string): boolean {
  return /^\/monitor\/*$/i.test(pathname);
}

/** True when the page is the Monitor opened with a dashboard token: the read-only wall mode. */
export function isDashboardTokenMode(
  location: { pathname: string; hash: string } = window.location,
): boolean {
  return isMonitorPath(location.pathname) && readDashboardToken(location.hash) !== undefined;
}
