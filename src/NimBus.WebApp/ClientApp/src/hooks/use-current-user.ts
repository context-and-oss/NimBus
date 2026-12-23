import { useEffect, useState } from "react";
import { scheduleIdle } from "lib/schedule-idle";

export interface CurrentUser {
  isAuthenticated: boolean;
  email?: string;
  displayName?: string;
  /** Set for an Entra ID sign-in, which has its own sign-out. */
  signInMode?: "entra";
}

// Module-level cache: the signed-in user doesn't change during a page's
// lifetime, so every consumer shares one lookup. /api/v1/me answers in every
// sign-in mode and says which one it was; an Entra ID sign-in is complete with
// that. Otherwise /api/v1/auth/me adds the email of a NimBus Identity account
// (it is not part of the NSwag contract). Errors and 404s (identity not wired
// in, as under the local development bypass) resolve to null.
let cachedUser: CurrentUser | null | undefined;
let pendingRequest: Promise<CurrentUser | null> | null = null;

const getJson = <T>(url: string): Promise<T | null> =>
  fetch(url, {
    credentials: "include",
    headers: { Accept: "application/json" },
  }).then((res) => (res.ok ? res.json() : null));

const lookUpCurrentUser = async (): Promise<CurrentUser | null> => {
  const me = await getJson<{ name?: string | null; signInMode?: string | null }>(
    "/api/v1/me",
  ).catch(() => null);
  if (me?.signInMode === "entra") {
    return {
      isAuthenticated: true,
      displayName: me.name ?? undefined,
      signInMode: "entra",
    };
  }
  return getJson<CurrentUser>("/api/v1/auth/me");
};

const fetchCurrentUser = (): Promise<CurrentUser | null> => {
  if (cachedUser !== undefined) return Promise.resolve(cachedUser);
  if (pendingRequest) return pendingRequest;

  pendingRequest = lookUpCurrentUser()
    .then((data) => {
      cachedUser = data;
      return data;
    })
    .catch(() => null)
    .finally(() => {
      pendingRequest = null;
    });

  return pendingRequest;
};

/** The signed-in user, or null while loading / when identity is not wired in. */
export const useCurrentUser = (): { user: CurrentUser | null } => {
  const [user, setUser] = useState<CurrentUser | null>(cachedUser ?? null);

  useEffect(() => {
    let cancelled = false;
    const cancelIdle = scheduleIdle(() => {
      if (cancelled) return;
      fetchCurrentUser().then((data) => {
        if (!cancelled && data) setUser(data);
      });
    });
    return () => {
      cancelled = true;
      cancelIdle();
    };
  }, []);

  return { user };
};
