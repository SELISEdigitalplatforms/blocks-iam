import { ArrowLeft, ArrowRight, Loader } from "lucide-react";
import { useCallback, useEffect, useRef, useState } from "react";
import { parseAsString, useQueryStates } from "nuqs";
import { useAuthStore } from "@seliseblocks/genesis-os";
import { useT } from "@seliseblocks/genesis-os/i18n";
import { getRuntimeEnv } from "@/lib/runtime-env";
import { isAppRedirectUrl, navigateToSameOrigin, navigateToUrl } from "@/lib/utils";
import { AUTH_ENDPOINTS } from "@blocks-idp/authentication/constants/endpoint.constant";
import { SOCIAL_AUTH_PROVIDERS_CONFIG } from "@blocks-idp/authentication/constants/sso-providers.constant";
import { useOidcUiConfig } from "@blocks-idp/authentication/hooks/use-oidc-ui-config";
import { OIDC_DEVICE_RETURN_URL_STORAGE_KEY } from "@blocks-idp/authentication/utils/oidc-utils";
import { sanitizeProviderUrl } from "@blocks-idp/authentication/utils/sanitize-provider-url.util";
import { SciFiBackgroundOidc } from "../oidc/sci-fi-background-oidc";
import {
  buildOidcThemeStyle,
  OidcBrand,
  OidcFooter,
  useOidcResolvedTheme,
} from "../oidc/oidc-auth-shell";
import { OidcAppHandoff } from "../oidc/oidc-app-handoff";
import "../oidc/sci-fi-oidc.css";

const I18N_MODULE = "iam.sso";

/** What GET /oidc/signup-confirmations/{id} answers (snake case, as the OIDC endpoints do). */
export type SsoSignupConfirmationDetails = {
  provider: string;
  email: string;
  display_name?: string | null;
  asks_organization_name: boolean;
  suggested_organization_name?: string | null;
  login_url: string;
};

type ErrorBody = { error?: unknown; error_description?: unknown } | null;

// Answers that mean the pause is gone (finished, timed out, or not this browser's): nothing on this page can
// help, so the person is sent to the standalone error page, which offers the way back to the application.
const ENDED_ERRORS = new Set(["signup_confirmation_expired", "signup_confirmation_invalid"]);
const ORGANIZATION_NAME_TAKEN = "organization_name_taken";
const ACCOUNT_LINK_REQUIRED = "account_link_required";

type Busy = "create" | "switch" | "back" | null;

const readJson = async (response: Response): Promise<Record<string, unknown> | null> => {
  const contentType = response.headers.get("content-type");
  return contentType?.includes("application/json") ? await response.json().catch(() => null) : null;
};

const errorCode = (body: ErrorBody): string => (typeof body?.error === "string" ? body.error : "");

const errorText = (body: ErrorBody): string =>
  typeof body?.error_description === "string" ? body.error_description : "";

/** Provider key to the label and icon the sign-in buttons use; unknown keys fall back to the key itself. */
const providerMeta = (provider: string): { label: string; imageSrc?: string } => {
  const config = (SOCIAL_AUTH_PROVIDERS_CONFIG as Record<string, { label: string; imageSrc?: string } | undefined>)[
    provider?.toLowerCase()
  ];
  if (config) return { label: config.label, imageSrc: config.imageSrc };
  const label = provider ? provider.charAt(0).toUpperCase() + provider.slice(1) : "";
  return { label };
};

/**
 * "No account for this email yet". A hosted SSO sign-in from the log in page found no account, and the project
 * asks before one is created. The server holds the provider-verified identity and the OIDC request; this page
 * only shows them and sends one of three answers: create the account, use a different account, or go back.
 * Every call carries the confirmation id from the URL; the server also requires this browser's cookie.
 */
export const SsoSignupConfirmation = () => {
  const { t } = useT(I18N_MODULE);
  const [{ confirmation_id: confirmationId, tenant_id: urlTenantId }] = useQueryStates({
    confirmation_id: parseAsString.withDefault(""),
    tenant_id: parseAsString.withDefault(""),
  });
  // The tenant of the sign-in, never only this bundle's own (root) project key.
  const tenantId = urlTenantId || getRuntimeEnv("BLOCKS_X_BLOCKS_KEY") || "";
  const { data: oidcUiConfig } = useOidcUiConfig(urlTenantId || undefined);
  const template = oidcUiConfig?.template;
  const resolvedTheme = useOidcResolvedTheme();
  const { setAuthenticated } = useAuthStore();

  const [details, setDetails] = useState<SsoSignupConfirmationDetails | null>(null);
  const [organizationName, setOrganizationName] = useState("");
  const [organizationError, setOrganizationError] = useState<string | null>(null);
  const [serverError, setServerError] = useState<string | null>(null);
  const [busy, setBusy] = useState<Busy>(null);
  const [appHandoffUrl, setAppHandoffUrl] = useState<string | null>(null);
  const loadedFor = useRef<string | null>(null);

  const call = useCallback(
    (path: string, method: string, body?: unknown) =>
      fetch(`${AUTH_ENDPOINTS.OIDC_SIGNUP_CONFIRMATIONS}/${encodeURIComponent(confirmationId)}${path}`, {
        method,
        credentials: "same-origin",
        headers: { "Content-Type": "application/json", "X-Blocks-Key": tenantId },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      }),
    [confirmationId, tenantId],
  );

  const showEnded = useCallback(
    (body: ErrorBody) => {
      navigateToSameOrigin(
        `/oidc/error?error=${encodeURIComponent(errorCode(body) || "signup_confirmation_expired")}` +
          `&error_description=${encodeURIComponent(errorText(body) || t("SSO_SIGNUP_CONFIRMATION.EXPIRED"))}` +
          `&tenant_id=${encodeURIComponent(tenantId)}`,
      );
    },
    [t, tenantId],
  );

  useEffect(() => {
    if (loadedFor.current === confirmationId) return;
    loadedFor.current = confirmationId;

    if (!confirmationId) {
      showEnded(null);
      return;
    }

    call("", "GET")
      .then(async (response) => {
        const body = await readJson(response);
        if (response.ok && body) {
          setDetails(body as unknown as SsoSignupConfirmationDetails);
          return;
        }
        showEnded(body);
      })
      .catch(() => setServerError(t("SSO_SIGNUP_CONFIRMATION.SOMETHING_WENT_WRONG")));
  }, [call, confirmationId, showEnded, t]);

  /** Sends a finished sign-in on: to the application, the native-app hand-off, or the device-flow page. */
  const finish = (body: Record<string, unknown> | null) => {
    const redirectUrl = typeof body?.redirect_uri === "string" ? body.redirect_uri : "";
    setAuthenticated();

    if (redirectUrl) {
      if (isAppRedirectUrl(redirectUrl)) {
        setAppHandoffUrl(redirectUrl);
        return;
      }
      if (navigateToUrl(redirectUrl)) return;
    }

    const deviceReturnUrl = sessionStorage.getItem(OIDC_DEVICE_RETURN_URL_STORAGE_KEY);
    if (deviceReturnUrl) {
      sessionStorage.removeItem(OIDC_DEVICE_RETURN_URL_STORAGE_KEY);
      if (navigateToSameOrigin(deviceReturnUrl)) return;
    }

    setBusy(null);
    setServerError(t("SSO_SIGNUP_CONFIRMATION.NO_REDIRECT_TARGET"));
  };

  const createAccount = async () => {
    setBusy("create");
    setServerError(null);
    setOrganizationError(null);
    try {
      const response = await call("/confirm", "POST", {
        organization_name: details?.asks_organization_name ? organizationName.trim() || null : null,
      });
      const body = await readJson(response);
      // An account for this email appeared meanwhile and must be proven first: nobody is signed in yet.
      if (response.ok && body?.status === ACCOUNT_LINK_REQUIRED && typeof body.redirect_uri === "string") {
        if (!navigateToSameOrigin(body.redirect_uri)) {
          setBusy(null);
          showEnded(null);
        }
        return;
      }
      if (response.ok) {
        finish(body);
        return;
      }

      setBusy(null);
      const code = errorCode(body);
      if (ENDED_ERRORS.has(code)) {
        showEnded(body);
      } else if (code === ORGANIZATION_NAME_TAKEN) {
        setOrganizationError(t("SSO_SIGNUP_CONFIRMATION.ORGANIZATION_NAME_TAKEN"));
      } else {
        setServerError(errorText(body) || t("SSO_SIGNUP_CONFIRMATION.SOMETHING_WENT_WRONG"));
      }
    } catch {
      setBusy(null);
      setServerError(t("SSO_SIGNUP_CONFIRMATION.SOMETHING_WENT_WRONG"));
    }
  };

  const useDifferentAccount = async () => {
    setBusy("switch");
    setServerError(null);
    try {
      const response = await call("/switch-account", "POST");
      const body = await readJson(response);
      const authorizationUrl = typeof body?.authorizationUrl === "string" ? body.authorizationUrl : "";
      if (response.ok && authorizationUrl) {
        window.location.href = sanitizeProviderUrl(authorizationUrl);
        return;
      }

      setBusy(null);
      if (ENDED_ERRORS.has(errorCode(body))) {
        showEnded(body);
      } else {
        setServerError(errorText(body) || t("SSO_SIGNUP_CONFIRMATION.SOMETHING_WENT_WRONG"));
      }
    } catch {
      setBusy(null);
      setServerError(t("SSO_SIGNUP_CONFIRMATION.SOMETHING_WENT_WRONG"));
    }
  };

  const backToLogIn = async () => {
    setBusy("back");
    // Best effort: the pause expires by itself, so a failed drop must not keep the person here.
    await call("", "DELETE").catch(() => undefined);
    if (!details?.login_url || !navigateToSameOrigin(details.login_url)) {
      setBusy(null);
      showEnded(null);
    }
  };

  if (appHandoffUrl) return <OidcAppHandoff url={appHandoffUrl} />;

  if (!template) {
    return (
      <div className="oidc-scifi-root min-h-screen flex items-center justify-center bg-(--bg)">
        <Loader className="h-8 w-8 animate-spin" style={{ color: "var(--accent)" }} />
      </div>
    );
  }

  const provider = details ? providerMeta(details.provider) : null;
  const suggestedName = details?.suggested_organization_name || "";

  return (
    <div
      className="oidc-scifi-root min-h-screen overflow-hidden relative bg-(--bg)"
      data-theme={resolvedTheme}
      style={buildOidcThemeStyle(template.theme[resolvedTheme])}>
      <SciFiBackgroundOidc showCorners={false} />
      <main className="relative z-10 min-h-screen flex flex-col items-center justify-center px-4 gap-6">
        <div className="w-full max-w-lg rounded-2xl border border-(--border) bg-(--node-bg) p-10 backdrop-blur-lg">
          <div className="mb-8 flex items-start justify-between gap-4">
            <OidcBrand
              logoUrl={resolvedTheme === "dark" ? template.branding.logoUrlDark : template.branding.logoUrlLight}
              brandName={template.branding.brandName}
            />
          </div>

          {!details || !provider ? (
            <div className="flex flex-col items-center gap-4">
              {serverError ? (
                <p role="alert" className="text-sm" style={{ color: "var(--danger)" }}>
                  {serverError}
                </p>
              ) : (
                <Loader
                  className="h-6 w-6 animate-spin"
                  style={{ color: "var(--accent)" }}
                  aria-label={t("SSO_SIGNUP_CONFIRMATION.LOADING")}
                />
              )}
            </div>
          ) : (
            <div className="flex flex-col gap-6">
              <div
                className="self-start flex max-w-full items-center gap-2 rounded-full border border-(--border) py-1.5 pl-1.5 pr-3 text-sm text-(--fg)"
                data-testid="sso-signup-provider-chip">
                {provider.imageSrc ? (
                  <img src={provider.imageSrc} alt="" className="size-6 shrink-0 rounded-full object-contain" />
                ) : null}
                <span className="truncate">
                  {provider.label} · {details.email}
                </span>
              </div>

              <div className="flex flex-col gap-2">
                <h2 className="text-xl font-semibold font-sans text-(--fg)">{t("SSO_SIGNUP_CONFIRMATION.TITLE")}</h2>
                <p className="text-sm font-sans text-(--muted)">
                  {t("SSO_SIGNUP_CONFIRMATION.DESCRIPTION", { provider: provider.label, email: details.email })}
                </p>
              </div>

              {details.asks_organization_name && (
                <div className="flex flex-col gap-2">
                  <label htmlFor="sso-signup-organization-name" className="oidc-sci-fi-label">
                    {t("SSO_SIGNUP_CONFIRMATION.ORGANIZATION_NAME_LABEL")}
                  </label>
                  <input
                    id="sso-signup-organization-name"
                    type="text"
                    autoComplete="organization"
                    className="oidc-sci-fi-input"
                    placeholder={suggestedName}
                    value={organizationName}
                    aria-invalid={!!organizationError}
                    disabled={busy !== null}
                    onChange={(event) => {
                      setOrganizationName(event.target.value);
                      if (organizationError) setOrganizationError(null);
                    }}
                  />
                  {organizationError ? (
                    <p role="alert" className="text-xs" style={{ color: "var(--danger)" }}>
                      {organizationError}
                    </p>
                  ) : (
                    <p className="text-xs text-(--muted)">
                      {suggestedName
                        ? t("SSO_SIGNUP_CONFIRMATION.ORGANIZATION_NAME_HINT", { name: suggestedName })
                        : t("SSO_SIGNUP_CONFIRMATION.ORGANIZATION_NAME_HINT_GENERATED")}
                    </p>
                  )}
                </div>
              )}

              {serverError && (
                <p role="alert" className="text-sm" style={{ color: "var(--danger)" }}>
                  {serverError}
                </p>
              )}

              <div className="flex flex-col gap-3">
                <button
                  type="button"
                  className="oidc-sci-fi-btn w-full flex items-center justify-center gap-2"
                  disabled={busy !== null}
                  onClick={createAccount}>
                  {busy === "create" ? (
                    <>
                      <Loader size={16} className="oidc-spin-slow" />
                      <span>{t("SSO_SIGNUP_CONFIRMATION.CREATING_ACCOUNT")}</span>
                    </>
                  ) : (
                    <>
                      <span>{t("SSO_SIGNUP_CONFIRMATION.CREATE_ACCOUNT")}</span>
                      <ArrowRight size={16} />
                    </>
                  )}
                </button>
                <button
                  type="button"
                  className="oidc-sci-fi-btn-outline w-full"
                  disabled={busy !== null}
                  onClick={useDifferentAccount}>
                  {busy === "switch" ? (
                    <span className="inline-flex items-center gap-2 justify-center">
                      <Loader size={14} className="oidc-spin-slow" />
                      {t("SSO_SIGNUP_CONFIRMATION.USE_DIFFERENT_ACCOUNT", { provider: provider.label })}
                    </span>
                  ) : (
                    t("SSO_SIGNUP_CONFIRMATION.USE_DIFFERENT_ACCOUNT", { provider: provider.label })
                  )}
                </button>
              </div>

              <p className="text-xs text-(--muted)">{t("SSO_SIGNUP_CONFIRMATION.OTHER_EMAIL_HINT")}</p>

              <button
                type="button"
                className="oidc-sci-fi-link self-start inline-flex items-center gap-1.5 text-sm font-medium no-underline! bg-transparent border-0 p-0"
                disabled={busy !== null}
                onClick={backToLogIn}>
                <ArrowLeft size={14} />
                {t("SSO_SIGNUP_CONFIRMATION.BACK_TO_LOG_IN")}
              </button>
            </div>
          )}
        </div>
        <OidcFooter footerText={template.pages.shared.footerText} />
      </main>
    </div>
  );
};
