import { sanitizeInternalNavigationTarget } from "@/lib/safe-navigation.util";

// Social login round-trips to an external provider and back, so the device-flow
// returnUrl (device verification page) can't be kept in React state like it is
// for password login — it's stashed here before the provider redirect and read
// back by the callback page once the provider sends the browser back to us.
export const OIDC_DEVICE_RETURN_URL_STORAGE_KEY = "oidc-device-return-url";

// Set before the provider redirect when the login started from a native-app redirect_uri, so the
// callback page asks the backend for JSON and shows the "Return to the app" hand-off instead of
// a bare navigation to a custom scheme. It only selects the response mode; the URL followed is
// always the backend's redirect_uri.
export const OIDC_APP_HANDOFF_STORAGE_KEY = "oidc_app_handoff";

// The application's {clientId, redirectUri} pair, kept before a social provider redirect. When the
// server can no longer find the sign-in (expired or already used), the error page has no application
// in its URL; the pair lets the server confirm where its "Back" link may lead.
export const OIDC_SSO_RETURN_URI_STORAGE_KEY = "oidc-sso-return-uri";

/** An application's client id and the redirect_uri it asked for, still to be confirmed by the server. */
export interface ReturnPair {
  clientId: string;
  redirectUri: string;
}

/**
 * Reads the kept pair. Anything that does not parse to two non-empty strings, such as the plain
 * address an earlier build stored, is ignored. Never throws (storage can be blocked).
 */
export const readSsoReturnPair = (): ReturnPair | undefined => {
  try {
    const raw = sessionStorage.getItem(OIDC_SSO_RETURN_URI_STORAGE_KEY);
    if (!raw) return undefined;
    const value: unknown = JSON.parse(raw);
    if (typeof value !== "object" || value === null) return undefined;
    const { clientId, redirectUri } = value as Record<string, unknown>;
    if (typeof clientId !== "string" || typeof redirectUri !== "string") return undefined;
    if (!clientId || !redirectUri) return undefined;
    return { clientId, redirectUri };
  } catch {
    return undefined;
  }
};

interface OIDCParams {
  projectKey?: string;
  userName?: string;
  logoUrl?: string;
  themeColor: string;
  clientId?: string;
  state?: string;
  nonce?: string;
  scope?: string;
  redirectUri?: string;
  returnUrl?: string;
  tenantId?: string;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  [key: string]: string | undefined;
}

/**
 * Decodes a value that may have been encoded multiple times
 */
const fullyDecodeURIComponent = (value: string): string => {
  let decoded = value;
  let previous = "";

  while (decoded !== previous && decoded.includes("%")) {
    previous = decoded;
    try {
      decoded = decodeURIComponent(decoded);
    } catch {
      break;
    }
  }

  return decoded;
};

/**
 * Normalizes a color value to #XXXXXX format
 */
const normalizeColorValue = (value: string | null | undefined): string => {
  if (!value || value === "" || value === "&") {
    return "#124091";
  }

  let color = fullyDecodeURIComponent(value);

  color = color.replace(/&.*$/, "");

  if (/^[A-Fa-f0-9]{6}$/.test(color)) {
    return `#${color}`;
  }

  if (color.startsWith("#") && /^#[A-Fa-f0-9]{6}$/.test(color)) {
    return color;
  }

  return "#124091";
};

/**
 * Extracts OIDC parameters from URL, handling both query string and hash
 * This handles cases where # in brandColor causes it to be split into hash
 */
export const extractOIDCParams = (debug = false): OIDCParams => {
  if (typeof window === "undefined") {
    return { themeColor: "#124091" };
  }

  const searchParams = new URLSearchParams(window.location.search);
  const hash = window.location.hash;
  const fullUrl = window.location.href;

  let projectKey = searchParams.get("x-blocks-key") || undefined;
  let userName = searchParams.get("userName") || undefined;
  let clientId = searchParams.get("client_id") || searchParams.get("clientId") || undefined;
  let logoUrl = searchParams.get("logoUrl") || undefined;
  let themeColor = searchParams.get("brandColor") || undefined;
  let state = searchParams.get("state") || undefined;
  let nonce = searchParams.get("nonce") || undefined;
  let scope = searchParams.get("scope") || undefined;
  let redirectUri = searchParams.get("redirect_uri") || undefined;
  let returnUrl = searchParams.get("returnUrl") || undefined;
  let tenantId = searchParams.get("tenant_id") || searchParams.get("tenantId") || undefined;

  if (!themeColor || themeColor === "" || themeColor === "&") {
    const brandColorMatch = fullUrl.match(/[?&]brandColor=([^&#]*)/)?.[1];
    if (brandColorMatch && brandColorMatch !== "" && brandColorMatch !== "&") {
      themeColor = brandColorMatch;
    }
  }

  if (hash) {
    const hashContent = hash.substring(1);

    const colorMatch = hashContent.match(/^([A-Fa-f0-9]{6})/)?.[1];
    if (colorMatch) {
      if (!themeColor || themeColor === "" || themeColor === "&") {
        themeColor = `#${colorMatch}`;
      }

      const remainingHash = hashContent.substring(6);

      if (remainingHash.startsWith("&")) {
        const hashParams = new URLSearchParams(remainingHash.substring(1));

        if (!logoUrl) {
          logoUrl = hashParams.get("logoUrl") || undefined;
        }
        if (!projectKey) {
          projectKey = hashParams.get("x-blocks-key") || undefined;
        }
        if (!clientId) {
          clientId = hashParams.get("client_id") || hashParams.get("clientId") || undefined;
        }
        if (!userName) {
          userName = hashParams.get("userName") || undefined;
        }
        if (!state) {
          state = hashParams.get("state") || undefined;
        }
        if (!nonce) {
          nonce = hashParams.get("nonce") || undefined;
        }
        if (!scope) {
          scope = hashParams.get("scope") || undefined;
        }
        if (!redirectUri) {
          redirectUri = hashParams.get("redirect_uri") || undefined;
        }
        if (!returnUrl) {
          returnUrl = hashParams.get("returnUrl") || undefined;
        }
        if (!tenantId) {
          tenantId = hashParams.get("tenant_id") || hashParams.get("tenantId") || undefined;
        }
      } else {
        try {
          const hashParams = new URLSearchParams(hashContent);

          if (!themeColor && hashParams.has("brandColor")) {
            themeColor = hashParams.get("brandColor") || undefined;
          }
          if (!logoUrl && hashParams.has("logoUrl")) {
            logoUrl = hashParams.get("logoUrl") || undefined;
          }
          if (!projectKey && hashParams.has("x-blocks-key")) {
            projectKey = hashParams.get("x-blocks-key") || undefined;
          }
          if (!clientId && (hashParams.has("client_id") || hashParams.has("clientId"))) {
            clientId = hashParams.get("client_id") || hashParams.get("clientId") || undefined;
          }
          if (!userName && hashParams.has("userName")) {
            userName = hashParams.get("userName") || undefined;
          }
          if (!state && hashParams.has("state")) {
            state = hashParams.get("state") || undefined;
          }
          if (!nonce && hashParams.has("nonce")) {
            nonce = hashParams.get("nonce") || undefined;
          }
          if (!scope && hashParams.has("scope")) {
            scope = hashParams.get("scope") || undefined;
          }
          if (!redirectUri && hashParams.has("redirect_uri")) {
            redirectUri = hashParams.get("redirect_uri") || undefined;
          }
          if (!returnUrl && hashParams.has("returnUrl")) {
            returnUrl = hashParams.get("returnUrl") || undefined;
          }
          if (!tenantId && (hashParams.has("tenant_id") || hashParams.has("tenantId"))) {
            tenantId = hashParams.get("tenant_id") || hashParams.get("tenantId") || undefined;
          }
        } catch (e) {
          if (debug) console.error("Failed to parse hash as params:", e);
        }
      }
    }
  }

  if (!logoUrl) {
    const logoUrlMatch = fullUrl.match(/[&#]logoUrl=([^&#]*)/)?.[1];
    if (logoUrlMatch) {
      logoUrl = fullyDecodeURIComponent(logoUrlMatch);
    }
  } else {
    logoUrl = fullyDecodeURIComponent(logoUrl);
  }

  const normalizedThemeColor = normalizeColorValue(themeColor);

  const result = {
    projectKey,
    userName,
    logoUrl,
    themeColor: normalizedThemeColor,
    clientId,
    state,
    nonce,
    scope,
    redirectUri,
    returnUrl,
    tenantId,
  };

  return result;
};

/**
 * Builds a navigation URL with current OIDC params preserved
 * IMPORTANT: Only encodes values ONCE, even if called multiple times
 */
export const buildOIDCNavigationUrl = (path: string): string => {
  const safePath = sanitizeInternalNavigationTarget(path, "/oidc/login");
  const params = extractOIDCParams();
  const searchParams = new URLSearchParams();

  if (params.projectKey) searchParams.set("x-blocks-key", params.projectKey);
  if (params.userName) searchParams.set("userName", params.userName);
  if (params.clientId) searchParams.set("clientId", params.clientId);
  if (params.logoUrl) searchParams.set("logoUrl", params.logoUrl);

  if (params.themeColor) {
    searchParams.set("brandColor", params.themeColor);
  }
  if (params.state) searchParams.set("state", params.state);
  if (params.nonce) searchParams.set("nonce", params.nonce);
  if (params.scope) searchParams.set("scope", params.scope);
  if (params.redirectUri) searchParams.set("redirect_uri", params.redirectUri);
  if (params.returnUrl) searchParams.set("returnUrl", params.returnUrl);
  if (params.tenantId) searchParams.set("tenant_id", params.tenantId);

  // The relying party's PKCE challenge travels with the flow, as in getCurrentOIDCParams. A page
  // that leads back to /oidc/login (MFA, error, signup) must hand the login form the challenge the
  // RP holds the verifier for; without it the form makes its own, and the RP's exchange fails.
  const current = new URLSearchParams(globalThis.location?.search ?? "");
  const codeChallenge = current.get("code_challenge");
  if (codeChallenge) {
    searchParams.set("code_challenge", codeChallenge);
    searchParams.set("code_challenge_method", current.get("code_challenge_method") || "S256");
  }

  const queryString = searchParams.toString();
  if (!queryString) return safePath;

  // `path` may already carry its own query -- the MFA hand-off passes
  // `/oidc/mfa-check?mfa_id=...&mfa_type=...`. Joining with a second `?` produced
  // `...&mfa_type=2?clientId=...`, which swallowed clientId into mfa_type's value:
  // clientId stopped being a parameter at all, and mfa_type only still parsed as 2
  // because parseInt stops at the `?`. Merge into the existing query instead, and
  // keep any fragment last so the query never lands after the `#`.
  const hashIndex = safePath.indexOf("#");
  const base = hashIndex >= 0 ? safePath.slice(0, hashIndex) : safePath;
  const hash = hashIndex >= 0 ? safePath.slice(hashIndex) : "";
  const separator = base.includes("?") ? "&" : "?";

  return `${base}${separator}${queryString}${hash}`;
};

/**
 * Where a "back to login" / "log in" control should send the user.
 *
 * `external` targets are the originating application's origin and need a real document
 * navigation (`<a href>`); internal ones stay inside IAM and can use react-router.
 *
 * Every page reached from an emailed activation or recovery link can end in a state whose only
 * way out is a login link. When the server has confirmed the application the link came from
 * (`applicationOrigin`, from `GET /api/idp/return-target`; see useLoginReturnTarget), the user
 * goes back there and the application opens its own OIDC request: an emailed link can never
 * carry `state`, `nonce` or a PKCE verifier, so IAM must not start one on its behalf. An address
 * that only the URL names is never followed: anyone can build such a link.
 *
 * Order of preference:
 *   0. `/oidc/login`, when the caller passes `preferOidcLogin` (see below);
 *   1. the confirmed application origin;
 *   2. `/oidc/login` with the OIDC params carried across, when we still hold a clientId. Its
 *      `redirect_uri` is kept only when the server confirmed that exact address; otherwise it is
 *      left out, so no rendered link carries an address the server has not confirmed;
 *   3. IAM's own `/login`.
 *
 * `preferOidcLogin` is for pages reached from inside a live flow rather than from an email
 * (signup, invitation, the MFA page's second link, the error page). There the params came from a
 * request that cached a flow context, so `/oidc/login` can complete on its own.
 *
 * Step 3 matters because `/oidc/login` without a clientId renders "this sign-in link is missing
 * the application it belongs to", a dead end. `/login` is a relative path, so it resolves against
 * whichever IAM host is serving this bundle.
 */
export const resolveLoginReturnTarget = (
  isOidc: boolean,
  options?: {
    preferOidcLogin?: boolean;
    applicationOrigin?: string | null;
    confirmedRedirectUri?: string | null;
  },
): { href: string; external: boolean } => {
  const { clientId } = extractOIDCParams();

  if (options?.preferOidcLogin && isOidc && clientId) {
    return { href: buildOIDCNavigationUrl("/oidc/login"), external: false };
  }

  if (options?.applicationOrigin) {
    return { href: options.applicationOrigin, external: true };
  }

  return {
    href:
      isOidc && clientId
        ? withoutUnconfirmedRedirectUri(
            buildOIDCNavigationUrl("/oidc/login"),
            options?.confirmedRedirectUri,
          )
        : "/login",
    external: false,
  };
};

/** Drops `redirect_uri` from an IAM path unless it is exactly the address the server confirmed. */
const withoutUnconfirmedRedirectUri = (path: string, confirmed?: string | null): string => {
  const url = new URL(path, "https://iam.invalid");
  const redirectUri = url.searchParams.get("redirect_uri");
  if (redirectUri === null || (confirmed && redirectUri === confirmed)) return path;
  url.searchParams.delete("redirect_uri");
  return `${url.pathname}${url.search}${url.hash}`;
};

/**
 * Adds `tenant_id` to a URL built by buildOIDCNavigationUrl.
 *
 * Needed on the activation and recovery pages, where the tenant arrives as a path
 * segment (`/oidc/activate/:tenantId`) rather than a query parameter — so
 * extractOIDCParams, which only reads the query string, never sees it. Without this
 * the next page falls back to the default tenant.
 */
export const appendTenantId = (url: string, tenantId?: string): string => {
  if (!tenantId || /[?&]tenant_id=/.test(url)) return url;

  const separator = url.includes("?") ? "&" : "?";
  return `${url}${separator}tenant_id=${encodeURIComponent(tenantId)}`;
};

/**
 * Gets current params as URLSearchParams for redirects
 */
export const getCurrentOIDCParams = (): URLSearchParams => {
  const params = extractOIDCParams();
  const searchParams = new URLSearchParams();

  if (params.projectKey) searchParams.set("x-blocks-key", params.projectKey);
  if (params.userName) searchParams.set("userName", params.userName);
  if (params.clientId) searchParams.set("clientId", params.clientId);
  if (params.logoUrl) searchParams.set("logoUrl", params.logoUrl);
  if (params.state) searchParams.set("state", params.state);
  if (params.nonce) searchParams.set("nonce", params.nonce);
  if (params.scope) searchParams.set("scope", params.scope);
  if (params.redirectUri) searchParams.set("redirect_uri", params.redirectUri);
  if (params.returnUrl) searchParams.set("returnUrl", params.returnUrl);
  if (params.tenantId) searchParams.set("tenant_id", params.tenantId);

  // The relying party's own PKCE challenge must reach the consent step unchanged: its verifier
  // lives on the RP, so any other challenge makes its token exchange fail.
  const current = new URLSearchParams(globalThis.location.search);
  const codeChallenge = current.get("code_challenge");
  if (codeChallenge) {
    searchParams.set("code_challenge", codeChallenge);
    searchParams.set("code_challenge_method", current.get("code_challenge_method") || "S256");
  }

  if (params.themeColor) {
    searchParams.set("brandColor", params.themeColor);
  }

  return searchParams;
};
