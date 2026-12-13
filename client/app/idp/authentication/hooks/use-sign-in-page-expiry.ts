import { useEffect, useState } from "react";

/**
 * How long the hosted login page may stay open before a sign-in started from it is likely to fail.
 *
 * An application starts a sign-in with /api/idp/initiate, and IAM keeps it for ten minutes
 * (IdpConstants.IdpFlowCacheTtlSeconds). After that IAM still signs the user in, but the
 * application's /api/idp/callback answers invalid_state and the user lands back on the
 * application's login page, not signed in. Eight minutes leaves two for the provider or MFA step.
 */
export const SIGN_IN_PAGE_LIMIT_MS = 8 * 60 * 1000;

/** How often an open page compares the clock with the limit. */
const CHECK_INTERVAL_MS = 15_000;

/** The sign-in this tab last showed and when it first showed it: `{ state, at }`. */
export const SIGN_IN_PAGE_OPENED_STORAGE_KEY = "oidc-sign-in-page-opened";

type OpenedEntry = { state?: unknown; at?: unknown };

const readEntry = (): OpenedEntry | null => {
  try {
    return JSON.parse(sessionStorage.getItem(SIGN_IN_PAGE_OPENED_STORAGE_KEY) ?? "null") as OpenedEntry | null;
  } catch {
    return null;
  }
};

/**
 * When this tab first showed the sign-in `state`. Kept in sessionStorage because a reload carries
 * the same state, and so the same server-side clock: counting from the reload would draw a page
 * that looks fresh and fails anyway. A new sign-in replaces the entry, so it never grows. When
 * storage is blocked the count starts at this load.
 */
const readOpenedAt = (state: string): number => {
  const now = Date.now();
  const saved = readEntry();
  if (saved?.state === state && typeof saved.at === "number" && saved.at <= now) return saved.at;

  try {
    sessionStorage.setItem(SIGN_IN_PAGE_OPENED_STORAGE_KEY, JSON.stringify({ state, at: now }));
  } catch {
    // Storage blocked: the count starts at this load.
  }
  return now;
};

const isPastLimit = (openedAt: number | null): boolean =>
  openedAt !== null && Date.now() - openedAt >= SIGN_IN_PAGE_LIMIT_MS;

/**
 * True once the sign-in this page belongs to has been open longer than SIGN_IN_PAGE_LIMIT_MS.
 * Works in the browser only: no request is made. `enabled` is false for pages that have no
 * application sign-in to lose, such as the device flow (no redirect_uri).
 */
export function useSignInPageExpiry(state: string | undefined, enabled: boolean): boolean {
  const [openedAt] = useState<number | null>(() => (enabled && state ? readOpenedAt(state) : null));
  // Decided at the first render, so a page reloaded after the limit never starts a sign-in.
  const [expired, setExpired] = useState(() => isPastLimit(openedAt));

  useEffect(() => {
    if (openedAt === null || expired) return;

    const check = () => {
      if (isPastLimit(openedAt)) setExpired(true);
    };
    const timer = setInterval(check, CHECK_INTERVAL_MS);
    // A hidden tab's timers are slowed down; look again the moment it is shown.
    document.addEventListener("visibilitychange", check);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", check);
    };
  }, [openedAt, expired]);

  return expired;
}
