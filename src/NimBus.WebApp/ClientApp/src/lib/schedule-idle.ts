/**
 * Defers non-critical shell work (e.g. secondary sidebar badges) until after
 * the initial paint in real browsers so it never contends with first paint or
 * primary page data. Falls back to a macrotask when `requestIdleCallback` is
 * unavailable (Safari, jsdom/Vitest).
 */
export function scheduleIdle(task: () => void, timeoutMs = 150): () => void {
  if (typeof window !== "undefined" && typeof window.requestIdleCallback === "function") {
    const id = window.requestIdleCallback(task, { timeout: timeoutMs });
    return () => window.cancelIdleCallback(id);
  }
  const id = setTimeout(task, 0);
  return () => clearTimeout(id);
}
