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

/** What GET /oidc/account-links/{id} answers (snake case, as the OIDC endpoints do). */
export type SsoAccountLinkDetails = {
  provider: string;
  email: string;
  has_password: boolean;
  step: "proof" | "mfa";
  mfa_type?: string | null;
  code_sent: boolean;
  login_url: string;
};

type ErrorBody = { error?: unknown; error_description?: unknown; retry_after_seconds?: unknown } | null;

// Answers that mean the pause is gone or can no longer finish: the standalone error page offers the way back.
const ENDED_ERRORS = new Set([
  "account_link_expired",
  "account_link_invalid",
  "identity_linked_to_another_account",
  "resend_limit_reached",
]);

/** Which proof the person is giving: the account's password, or a code sent to its email. */
type Proof = "password" | "code";
type Busy = "submit" | "send" | "switch" | "back" | null;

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
 * "This email already has an account". A hosted Microsoft sign-in found an account for the email that is not
 * connected to that Microsoft identity yet. Nothing is connected and nobody is signed in until the person proves the
 * account: its password (then its second factor when it has one) or a code sent to the account's email. The server
 * holds the identity and the OIDC request; every call carries the link id from the URL and needs this browser's cookie.
 */
export const SsoAccountLink = () => {
  const { t } = useT(I18N_MODULE);
  const [{ link_id: linkId, tenant_id: urlTenantId }] = useQueryStates({
    link_id: parseAsString.withDefault(""),
    tenant_id: parseAsString.withDefault(""),
  });
  // The tenant of the sign-in, never only this bundle's own (root) project key.
  const tenantId = urlTenantId || getRuntimeEnv("BLOCKS_X_BLOCKS_KEY") || "";
  const { data: oidcUiConfig } = useOidcUiConfig(urlTenantId || undefined);
  const template = oidcUiConfig?.template;
  const resolvedTheme = useOidcResolvedTheme();
  const { setAuthenticated } = useAuthStore();

  const [details, setDetails] = useState<SsoAccountLinkDetails | null>(null);
  const [proof, setProof] = useState<Proof>("password");
  const [codeSent, setCodeSent] = useState(false);
  const [mfaType, setMfaType] = useState<string | null>(null);
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const [fieldError, setFieldError] = useState<string | null>(null);
  const [serverError, setServerError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState<Busy>(null);
  const [appHandoffUrl, setAppHandoffUrl] = useState<string | null>(null);
  const loadedFor = useRef<string | null>(null);

  const call = useCallback(
    (path: string, method: string, body?: unknown) =>
      fetch(`${AUTH_ENDPOINTS.OIDC_ACCOUNT_LINKS}/${encodeURIComponent(linkId)}${path}`, {
        method,
        credentials: "same-origin",
        headers: { "Content-Type": "application/json", "X-Blocks-Key": tenantId },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      }),
    [linkId, tenantId],
  );

  const showEnded = useCallback(
    (body: ErrorBody) => {
      navigateToSameOrigin(
        `/oidc/error?error=${encodeURIComponent(errorCode(body) || "account_link_expired")}` +
          `&error_description=${encodeURIComponent(errorText(body) || t("SSO_ACCOUNT_LINK.EXPIRED"))}` +
          `&tenant_id=${encodeURIComponent(tenantId)}`,
      );
    },
    [t, tenantId],
  );

  useEffect(() => {
    if (loadedFor.current === linkId) return;
    loadedFor.current = linkId;

    if (!linkId) {
      showEnded(null);
      return;
    }

    call("", "GET")
      .then(async (response) => {
        const body = await readJson(response);
        if (response.ok && body) {
          const loaded = body as unknown as SsoAccountLinkDetails;
          setDetails(loaded);
          setProof(loaded.has_password ? "password" : "code");
          setCodeSent(!!loaded.code_sent);
          setMfaType(loaded.step === "mfa" ? (loaded.mfa_type ?? "") : null);
          return;
        }
        showEnded(body);
      })
      .catch(() => setServerError(t("SSO_ACCOUNT_LINK.SOMETHING_WENT_WRONG")));
  }, [call, linkId, showEnded, t]);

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
    setServerError(t("SSO_ACCOUNT_LINK.NO_REDIRECT_TARGET"));
  };

  /** Shows a refused answer where it belongs: on the field, as a page message, or on the error page. */
  const showFailure = (body: ErrorBody) => {
    setBusy(null);
    const codeName = errorCode(body);
    if (ENDED_ERRORS.has(codeName)) {
      showEnded(body);
      return;
    }

    switch (codeName) {
      case "invalid_credentials":
        setFieldError(t("SSO_ACCOUNT_LINK.INVALID_PASSWORD"));
        return;
      case "invalid_code":
        setFieldError(t("SSO_ACCOUNT_LINK.INVALID_CODE"));
        return;
      case "code_expired":
        setCode("");
        setFieldError(t("SSO_ACCOUNT_LINK.CODE_EXPIRED"));
        return;
      case "too_many_attempts":
        setCode("");
        setFieldError(t("SSO_ACCOUNT_LINK.TOO_MANY_ATTEMPTS"));
        return;
      case "resend_too_soon": {
        const seconds = typeof body?.retry_after_seconds === "number" ? body.retry_after_seconds : 60;
        setNotice(t("SSO_ACCOUNT_LINK.RESEND_WAIT", { seconds }));
        return;
      }
      case "password_not_set":
        setProof("code");
        return;
      case "account_locked":
        setServerError(t("SSO_ACCOUNT_LINK.ACCOUNT_LOCKED"));
        return;
      default:
        setServerError(errorText(body) || t("SSO_ACCOUNT_LINK.SOMETHING_WENT_WRONG"));
    }
  };

  /** A proof or second factor that went through: the second factor is next, or the sign-in finishes. */
  const afterStep = (body: Record<string, unknown> | null) => {
    if (body?.status === "mfa_required") {
      setBusy(null);
      setMfaType(typeof body.mfa_type === "string" ? body.mfa_type : "");
      setCode("");
      setPassword("");
      setFieldError(null);
      return;
    }
    finish(body);
  };

  const submit = async (path: string, payload: unknown) => {
    setBusy("submit");
    setServerError(null);
    setFieldError(null);
    setNotice(null);
    try {
      const response = await call(path, "POST", payload);
      const body = await readJson(response);
      if (response.ok) {
        afterStep(body);
        return;
      }
      showFailure(body);
    } catch {
      setBusy(null);
      setServerError(t("SSO_ACCOUNT_LINK.SOMETHING_WENT_WRONG"));
    }
  };

  const sendCode = async () => {
    setBusy("send");
    setServerError(null);
    setFieldError(null);
    setNotice(null);
    try {
      const response = await call("/code", "POST");
      const body = await readJson(response);
      if (response.ok) {
        setBusy(null);
        setCodeSent(true);
        setCode("");
        setNotice(t("SSO_ACCOUNT_LINK.CODE_SENT", { email: details?.email ?? "" }));
        return;
      }
      showFailure(body);
    } catch {
      setBusy(null);
      setServerError(t("SSO_ACCOUNT_LINK.SOMETHING_WENT_WRONG"));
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
      showFailure(body);
    } catch {
      setBusy(null);
      setServerError(t("SSO_ACCOUNT_LINK.SOMETHING_WENT_WRONG"));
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
  const atMfa = mfaType !== null;
  const disabled = busy !== null;

  const submitButton = (label: string) => (
    <button type="submit" className="oidc-sci-fi-btn w-full flex items-center justify-center gap-2" disabled={disabled}>
      {busy === "submit" ? (
        <>
          <Loader size={16} className="oidc-spin-slow" />
          <span>{t("SSO_ACCOUNT_LINK.CONNECTING")}</span>
        </>
      ) : (
        <>
          <span>{label}</span>
          <ArrowRight size={16} />
        </>
      )}
    </button>
  );

  const codeField = (id: string, label: string) => (
    <div className="flex flex-col gap-2">
      <label htmlFor={id} className="oidc-sci-fi-label">
        {label}
      </label>
      <input
        id={id}
        type="text"
        inputMode="numeric"
        autoComplete="one-time-code"
        className="oidc-sci-fi-input"
        value={code}
        aria-invalid={!!fieldError}
        disabled={disabled}
        onChange={(event) => {
          setCode(event.target.value.trim());
          if (fieldError) setFieldError(null);
        }}
      />
      {fieldError && (
        <p role="alert" className="text-xs" style={{ color: "var(--danger)" }}>
          {fieldError}
        </p>
      )}
    </div>
  );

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
                  aria-label={t("SSO_ACCOUNT_LINK.LOADING")}
                />
              )}
            </div>
          ) : (
            <div className="flex flex-col gap-6">
              <div
                className="self-start flex max-w-full items-center gap-2 rounded-full border border-(--border) py-1.5 pl-1.5 pr-3 text-sm text-(--fg)"
                data-testid="sso-account-link-provider-chip">
                {provider.imageSrc ? (
                  <img src={provider.imageSrc} alt="" className="size-6 shrink-0 rounded-full object-contain" />
                ) : null}
                <span className="truncate">
                  {provider.label} · {details.email}
                </span>
              </div>

              {atMfa ? (
                <>
                  <div className="flex flex-col gap-2">
                    <h2 className="text-xl font-semibold font-sans text-(--fg)">{t("SSO_ACCOUNT_LINK.MFA_TITLE")}</h2>
                    <p className="text-sm font-sans text-(--muted)">
                      {mfaType?.toLowerCase() === "email"
                        ? t("SSO_ACCOUNT_LINK.MFA_DESCRIPTION_EMAIL")
                        : t("SSO_ACCOUNT_LINK.MFA_DESCRIPTION_APP")}
                    </p>
                  </div>
                  <form
                    className="flex flex-col gap-4"
                    onSubmit={(event) => {
                      event.preventDefault();
                      void submit("/mfa", { code });
                    }}>
                    {codeField("sso-account-link-mfa-code", t("SSO_ACCOUNT_LINK.CODE_LABEL"))}
                    {serverError && (
                      <p role="alert" className="text-sm" style={{ color: "var(--danger)" }}>
                        {serverError}
                      </p>
                    )}
                    {submitButton(t("SSO_ACCOUNT_LINK.CONFIRM_AND_CONNECT"))}
                  </form>
                </>
              ) : (
                <>
                  <div className="flex flex-col gap-2">
                    <h2 className="text-xl font-semibold font-sans text-(--fg)">{t("SSO_ACCOUNT_LINK.TITLE")}</h2>
                    <p className="text-sm font-sans text-(--muted)">
                      {t("SSO_ACCOUNT_LINK.DESCRIPTION", { provider: provider.label })}
                    </p>
                  </div>

                  {proof === "password" ? (
                    <form
                      className="flex flex-col gap-4"
                      onSubmit={(event) => {
                        event.preventDefault();
                        void submit("/password", { password });
                      }}>
                      <div className="flex flex-col gap-2">
                        <label htmlFor="sso-account-link-password" className="oidc-sci-fi-label">
                          {t("SSO_ACCOUNT_LINK.PASSWORD_LABEL", { email: details.email })}
                        </label>
                        <input
                          id="sso-account-link-password"
                          type="password"
                          autoComplete="current-password"
                          className="oidc-sci-fi-input"
                          value={password}
                          aria-invalid={!!fieldError}
                          disabled={disabled}
                          onChange={(event) => {
                            setPassword(event.target.value);
                            if (fieldError) setFieldError(null);
                          }}
                        />
                        {fieldError && (
                          <p role="alert" className="text-xs" style={{ color: "var(--danger)" }}>
                            {fieldError}
                          </p>
                        )}
                      </div>
                      {serverError && (
                        <p role="alert" className="text-sm" style={{ color: "var(--danger)" }}>
                          {serverError}
                        </p>
                      )}
                      {submitButton(t("SSO_ACCOUNT_LINK.CONFIRM_AND_CONNECT"))}
                      <button
                        type="button"
                        className="oidc-sci-fi-link self-center text-sm font-medium bg-transparent border-0 p-0"
                        disabled={disabled}
                        onClick={() => {
                          setProof("code");
                          setFieldError(null);
                          setServerError(null);
                        }}>
                        {t("SSO_ACCOUNT_LINK.EMAIL_CODE_INSTEAD")}
                      </button>
                    </form>
                  ) : codeSent ? (
                    <form
                      className="flex flex-col gap-4"
                      onSubmit={(event) => {
                        event.preventDefault();
                        void submit("/code/verify", { code });
                      }}>
                      {codeField("sso-account-link-code", t("SSO_ACCOUNT_LINK.CODE_LABEL"))}
                      {notice && <p className="text-xs text-(--muted)">{notice}</p>}
                      {serverError && (
                        <p role="alert" className="text-sm" style={{ color: "var(--danger)" }}>
                          {serverError}
                        </p>
                      )}
                      {submitButton(t("SSO_ACCOUNT_LINK.CONFIRM_AND_CONNECT"))}
                      <div className="flex flex-wrap items-center justify-center gap-4">
                        <button
                          type="button"
                          className="oidc-sci-fi-link text-sm font-medium bg-transparent border-0 p-0"
                          disabled={disabled}
                          onClick={sendCode}>
                          {t("SSO_ACCOUNT_LINK.RESEND_CODE")}
                        </button>
                        {details.has_password && (
                          <button
                            type="button"
                            className="oidc-sci-fi-link text-sm font-medium bg-transparent border-0 p-0"
                            disabled={disabled}
                            onClick={() => {
                              setProof("password");
                              setFieldError(null);
                              setServerError(null);
                              setNotice(null);
                            }}>
                            {t("SSO_ACCOUNT_LINK.USE_PASSWORD_INSTEAD")}
                          </button>
                        )}
                      </div>
                    </form>
                  ) : (
                    <div className="flex flex-col gap-4">
                      <p className="text-sm text-(--muted)">{t("SSO_ACCOUNT_LINK.SEND_CODE_HINT", { email: details.email })}</p>
                      {notice && <p className="text-xs text-(--muted)">{notice}</p>}
                      {serverError && (
                        <p role="alert" className="text-sm" style={{ color: "var(--danger)" }}>
                          {serverError}
                        </p>
                      )}
                      <button
                        type="button"
                        className="oidc-sci-fi-btn w-full flex items-center justify-center gap-2"
                        disabled={disabled}
                        onClick={sendCode}>
                        {busy === "send" ? (
                          <Loader size={16} className="oidc-spin-slow" />
                        ) : (
                          <span>{t("SSO_ACCOUNT_LINK.SEND_CODE")}</span>
                        )}
                      </button>
                      {details.has_password && (
                        <button
                          type="button"
                          className="oidc-sci-fi-link self-center text-sm font-medium bg-transparent border-0 p-0"
                          disabled={disabled}
                          onClick={() => {
                            setProof("password");
                            setServerError(null);
                            setNotice(null);
                          }}>
                          {t("SSO_ACCOUNT_LINK.USE_PASSWORD_INSTEAD")}
                        </button>
                      )}
                    </div>
                  )}
                </>
              )}

              <div className="h-px bg-(--border)" aria-hidden="true" />

              <div className="flex flex-col gap-3">
                <button
                  type="button"
                  className="oidc-sci-fi-btn-outline w-full"
                  disabled={disabled}
                  onClick={useDifferentAccount}>
                  {busy === "switch" ? (
                    <span className="inline-flex items-center gap-2 justify-center">
                      <Loader size={14} className="oidc-spin-slow" />
                      {t("SSO_ACCOUNT_LINK.USE_DIFFERENT_ACCOUNT", { provider: provider.label })}
                    </span>
                  ) : (
                    t("SSO_ACCOUNT_LINK.USE_DIFFERENT_ACCOUNT", { provider: provider.label })
                  )}
                </button>
                <button
                  type="button"
                  className="oidc-sci-fi-link self-start inline-flex items-center gap-1.5 text-sm font-medium no-underline! bg-transparent border-0 p-0"
                  disabled={disabled}
                  onClick={backToLogIn}>
                  <ArrowLeft size={14} />
                  {t("SSO_ACCOUNT_LINK.BACK_TO_LOG_IN")}
                </button>
              </div>
            </div>
          )}
        </div>
        <OidcFooter footerText={template.pages.shared.footerText} />
      </main>
    </div>
  );
};
