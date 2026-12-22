import { useEffect, useState } from 'react';
import { getCurrentUser, signOut, type CurrentUser } from '../auth';
import { BarPill, initials } from './shell/ui';

// Avatar + "Sign out" for the dark app bar. Renders nothing when sign-in is off (local runs).
export default function SignedInBadge() {
  const [user, setUser] = useState<CurrentUser | null>(null);
  const [signOutFailed, setSignOutFailed] = useState(false);

  useEffect(() => {
    let active = true;
    getCurrentUser()
      .then((u) => { if (active) setUser(u); })
      .catch(() => { /* sign-in is off or the API is unreachable */ });
    return () => { active = false; };
  }, []);

  if (!user?.isAuthenticated) return null;
  const onSignOut = () => {
    setSignOutFailed(false);
    signOut().catch(() => setSignOutFailed(true));
  };
  const name = user.displayName || user.email || '';
  return (
    <span className="flex items-center gap-2 text-xs text-white/80">
      <span title={`Signed in as ${name}`} className="grid h-7 w-7 place-items-center rounded-full bg-white/20 text-[11px] font-semibold text-white">
        {initials(name.replace(/@.*/, '').replace(/[._-]+/g, ' '))}
      </span>
      <button type="button" onClick={onSignOut} className="underline-offset-2 hover:underline">
        Sign out
      </button>
      {signOutFailed && (
        <span role="alert">
          <BarPill tone="bad" title="You are still signed in.">Sign-out failed. Reload the page and try again.</BarPill>
        </span>
      )}
    </span>
  );
}
