import { useEffect, useState } from "react";
import type * as api from "api-client";
import { fetchJson } from "lib/fetch-json";
import {
  consumeBootstrapPrefetch,
  consumeBootstrapPrefetchData,
} from "lib/bootstrap-prefetch";

// Module-level cache (mirrors use-current-user): the resolved access rarely
// changes during a page's lifetime, so every consumer shares one
// /api/v1/access-control/me round trip. Mutating pages call invalidateAccess()
// after a grant/revoke so the next consumer refetches.
let cachedAccess: api.CurrentUserAccessInfo | null | undefined;
let pendingRequest: Promise<api.CurrentUserAccessInfo | null> | null = null;

export const invalidateAccess = (): void => {
  cachedAccess = undefined;
};

const getHydratedAccess = (): api.CurrentUserAccessInfo | null | undefined => {
  if (cachedAccess !== undefined) return cachedAccess;
  const hydrated = consumeBootstrapPrefetchData<api.CurrentUserAccessInfo>(
    "access",
  );
  if (hydrated) {
    cachedAccess = hydrated;
    return cachedAccess;
  }
  return undefined;
};

const fetchAccess = (): Promise<api.CurrentUserAccessInfo | null> => {
  const existing = getHydratedAccess();
  if (existing !== undefined) return Promise.resolve(existing);
  if (pendingRequest) return pendingRequest;

  const prefetched = consumeBootstrapPrefetch<api.CurrentUserAccessInfo>(
    "access",
  );

  pendingRequest = (
    prefetched ??
    fetchJson<api.CurrentUserAccessInfo>("/api/v1/access-control/me")
  )
    .then((data) => {
      cachedAccess = data;
      return data;
    })
    .catch(() => null)
    .finally(() => {
      pendingRequest = null;
    });

  return pendingRequest;
};

/** Starts loading the caller's access early so sidebar Manage links resolve without waiting for mount. */
export const prefetchAccess = (): void => {
  void fetchAccess();
};

/**
 * True when a role value means Owner.
 *
 * The API spec declares these enums lowercase ("owner") and the generated
 * client mirrors that, but the server sends the CLR name ("Owner"):
 * System.Text.Json's JsonStringEnumConverter ignores the [EnumMember] values
 * NSwag puts on the generated enums. Compare case-insensitively so the check
 * holds whichever side of that mismatch is corrected first.
 */
export const isOwnerRole = (role?: string): boolean =>
  (role ?? "").toLowerCase() === "owner";

const ROLE_RANK: Record<string, number> = {
  reader: 1,
  contributor: 2,
  owner: 3,
};

const roleRank = (role?: string): number =>
  ROLE_RANK[(role ?? "").toLowerCase()] ?? 0;

/**
 * True when the user holds at least Contributor on the endpoint — the bar the
 * server applies to operator actions (resubmit, skip, Monitor ACK). The
 * effective role is the higher of the site role and the endpoint grant; ids
 * compare case-insensitively like the server's ACL lookup.
 */
export const canContributeTo = (
  access: api.CurrentUserAccessInfo | null,
  endpointId: string,
): boolean => {
  if (!access) return false;
  if (roleRank(access.siteRole) >= ROLE_RANK.contributor) return true;
  const id = endpointId.toLowerCase();
  return (access.endpointRoles ?? []).some(
    (grant) =>
      grant.endpointId?.toLowerCase() === id &&
      roleRank(grant.role) >= ROLE_RANK.contributor,
  );
};

/** The current user's resolved access, or null while loading / on error. */
export const useAccess = (): { access: api.CurrentUserAccessInfo | null } => {
  const [access, setAccess] = useState<api.CurrentUserAccessInfo | null>(
    () => getHydratedAccess() ?? null,
  );

  useEffect(() => {
    // The prefetch may have completed between the initial render and this effect.
    if (cachedAccess !== undefined) {
      setAccess(cachedAccess);
      return;
    }
    let cancelled = false;
    fetchAccess().then((data) => {
      if (!cancelled && data) setAccess(data);
    });
    return () => {
      cancelled = true;
    };
  }, []);

  return { access };
};
