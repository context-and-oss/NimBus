// Lightweight same-origin JSON fetch helper for the application shell and
// landing page so initial boot never pulls the generated NSwag api-client
// monolith (and moment.js) into the entry bundle.

const CSRF_COOKIE = "NimBus.CSRF";
const CSRF_HEADER = "X-NimBus-CSRF";
const SAFE_METHODS = new Set(["GET", "HEAD", "OPTIONS", "TRACE"]);

function readCsrfToken(): string | undefined {
  if (typeof document === "undefined") return undefined;
  const prefix = `${CSRF_COOKIE}=`;
  const cookie = document.cookie
    .split("; ")
    .find((part) => part.startsWith(prefix));
  return cookie ? decodeURIComponent(cookie.slice(prefix.length)) : undefined;
}

export class FetchHttpError extends Error {
  readonly status: number;
  readonly body: string;

  constructor(status: number, body: string) {
    super(`HTTP ${status}`);
    this.name = "FetchHttpError";
    this.status = status;
    this.body = body;
  }
}

async function performFetch(
  url: string,
  init: RequestInit = {},
): Promise<Response> {
  const method = (init.method ?? "GET").toUpperCase();
  const headers = new Headers(init.headers);
  if (!headers.has("Accept")) {
    headers.set("Accept", "application/json");
  }
  if (!SAFE_METHODS.has(method) && !headers.has(CSRF_HEADER)) {
    const csrfToken = readCsrfToken();
    if (csrfToken) {
      headers.set(CSRF_HEADER, csrfToken);
    }
  }

  const fetchImpl =
    typeof window !== "undefined" && typeof window.fetch === "function"
      ? window.fetch.bind(window)
      : fetch;

  const response = await fetchImpl(url, {
    credentials: "include",
    ...init,
    method,
    headers,
  });

  if (!response.ok) {
    const body = await response.text().catch(() => "");
    throw new FetchHttpError(response.status, body);
  }

  return response;
}

export async function fetchJson<T>(
  url: string,
  init: RequestInit = {},
): Promise<T> {
  const response = await performFetch(url, init);
  if (response.status === 204) {
    return undefined as T;
  }

  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

/** Whether `answer` is a list without empty entries. */
export function isList<T>(answer: T[] | null | undefined): answer is T[] {
  return Array.isArray(answer) && answer.every((entry) => entry != null);
}

/** Returns `answer` when it is a list; anything else is a failed read, never an empty list. */
export function requireList<T>(answer: T[]): T[] {
  if (!isList(answer)) {
    throw new TypeError("The answer is not a list");
  }
  return answer;
}

export async function fetchVoid(
  url: string,
  init: RequestInit = {},
): Promise<void> {
  const response = await performFetch(url, init);
  await response.text().catch(() => "");
}
