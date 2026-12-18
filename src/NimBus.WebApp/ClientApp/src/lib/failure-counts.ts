// Minimal failure/paused count helpers shared by the sidebar and pages without
// pulling failed-messages.functions.ts (which imports moment and api-client)
// into the eager app shell.

export interface EndpointStatusCountSummary {
  endpointId?: string;
  failedCount?: number;
  deferredCount?: number;
  pendingCount?: number;
  deadletterCount?: number;
  unsupportedCount?: number;
  eventTime?: string | Date | { valueOf(): number } | null;
  oldestFailureAt?: string | Date | { valueOf(): number } | null;
  subscriptionStatus?: string | null;
  storageStatus?: string | null;
}

/**
 * Unresolved failures in endpoint status counts. The API's failedCount already includes
 * DeadLettered and Unsupported (Mapper.EndpointStatusCountFromEndpointStateCount).
 */
export function failureBacklog(
  counts: readonly Pick<EndpointStatusCountSummary, "failedCount">[],
): number {
  return counts.reduce((sum, c) => sum + (c.failedCount ?? 0), 0);
}

/**
 * Endpoints whose receive is disabled. A null subscriptionStatus is "unknown"
 * (the metadata probe failed), never paused.
 */
export function pausedEndpointsCount(
  counts: readonly Pick<EndpointStatusCountSummary, "subscriptionStatus">[],
): number {
  return counts.filter((c) => c.subscriptionStatus === "disabled").length;
}
