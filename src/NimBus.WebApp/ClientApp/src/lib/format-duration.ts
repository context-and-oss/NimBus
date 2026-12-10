/**
 * Duration formatting shared by the WebApp pages, so a latency or an age reads the same everywhere.
 */

/**
 * A latency or processing time: "850 ms", "1.3 s", "4.1 min", "2.0 h"; "—" when missing or not finite.
 * The unit is chosen from the unrounded value, so 59 999 ms reads "60.0 s".
 */
export function formatLatencyMs(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || !Number.isFinite(ms)) return "—";
  if (ms < 1_000) return `${Math.round(ms)} ms`;
  if (ms < 60_000) return `${(ms / 1_000).toFixed(1)} s`;
  if (ms < 3_600_000) return `${(ms / 60_000).toFixed(1)} min`;
  return `${(ms / 3_600_000).toFixed(1)} h`;
}

/** How long ago something happened: "45s", "1m 05s", "2h 03m", "1d 04h". Negative ages read "0s". */
export function formatElapsed(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m ${(s % 60).toString().padStart(2, "0")}s`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h}h ${(m % 60).toString().padStart(2, "0")}m`;
  return `${Math.floor(h / 24)}d ${(h % 24).toString().padStart(2, "0")}h`;
}
