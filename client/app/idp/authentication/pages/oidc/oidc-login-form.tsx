import {
  Form,
  FormControl,
  FormField,
  FormItem,
  FormMessage,
} from "@/components/ui-kits/form/form";
import { getRuntimeEnv } from "@/lib/runtime-env";
import { useForm, useWatch, type Control } from "react-hook-form";
import { zodResolver } from "@hookform/resolvers/zod";
import { Link, useNavigate } from "react-router";
import { z } from "zod";
import { authService } from "@blocks-idp/authentication/services/auth.service";
import { AUTH_ENDPOINTS } from "@blocks-idp/authentication/constants/endpoint.constant";
import { GRANT_TYPES } from "@blocks-idp/authentication/constants/authentication.constant";
import React, { useEffect, useMemo, useRef, useState } from "react";
import { Captcha } from "@/components/captcha";
import { useCaptcha } from "@blocks-idp/captcha/hooks/use-captcha";
import { useOidcUiConfig } from "@blocks-idp/authentication/hooks/use-oidc-ui-config";
import { LOGIN_PAGE_QUERY_OPTIONS } from "@blocks-idp/authentication/hooks/login-page-query-options";
import { isErrorWithErrors } from "@/lib/error";
import { buildOIDCNavigationUrl } from "@blocks-idp/authentication/utils/oidc-utils";
import {
  useReturnTarget,
  type ReturnTarget,
} from "@blocks-idp/authentication/hooks/use-return-target";
import { useGetLoginOptions } from "@blocks-idp/authentication/hooks/use-auth";
import { useSignInPageExpiry } from "@blocks-idp/authentication/hooks/use-sign-in-page-expiry";
import { useGetSignUpSetting } from "@blocks-idp/iam/hooks/use-user";
import { SsoSignin } from "@blocks-idp/authentication/pages/login/sso-signin";
import type { LoginOption } from "@blocks-idp/authentication/models/auth.model";
import { sha256 } from "js-sha256";
import { OidcAccountInfo, OidcAccountSelector } from "./oidc-account-selector";
import { useOidcAuthAnimation } from "./oidc-auth-shell";
import { OidcErrorDialog } from "./oidc-error-dialog";
import { OidcLoginFormSkeleton } from "./oidc-login-skeleton";
import { getAvailableSsoProviders } from "@blocks-idp/authentication/utils/sso-providers.util";
import { SSO_PROVIDERS } from "@blocks-idp/authentication/constants/sso-providers.constant";
import {
  startOidcSocialSignIn,
  type OidcSocialSignInContext,
} from "@blocks-idp/authentication/utils/start-oidc-social-sign-in";
import { ArrowRight, Eye, EyeOff, Loader } from "lucide-react";
import { OidcAppHandoff } from "./oidc-app-handoff";
import {
  EmailFirstLink,
  OidcEmailFirstViews,
  isEmailFirstOn,
  useEmailFirstFlow,
} from "./oidc-email-step";
import { toLoginHint } from "@blocks-idp/authentication/utils/email-first.util";
import { isAppRedirectUrl, navigateToSameOrigin, navigateToUrl } from "@/lib/utils";
import { useT, type TFunction } from "@seliseblocks/genesis-os/i18n";

const OIDC_LOGIN_FORM_SELECT_ACCOUNT_FAILED = "OIDC_LOGIN_FORM.SELECT_ACCOUNT_FAILED";

const base64UrlEncode = (bytes: Uint8Array) => {
  const binary = String.fromCharCode(...bytes);
  const base64 = btoa(binary).replaceAll("+", "-").replaceAll("/", "_");
  // Base64url drops the trailing "=" padding (at most two characters).
  let end = base64.length;
  while (end > 0 && base64[end - 1] === "=") end -= 1;
  return base64.slice(0, end);
};

const generatePkcePair = async () => {
  const verifierBytes = crypto.getRandomValues(new Uint8Array(32));
  const verifier = base64UrlEncode(verifierBytes);
  const digestHex = sha256(verifier);
  const digestBytes = new Uint8Array(
    digestHex.match(/.{1,2}/g)!.map((byte: string) => parseInt(byte, 16)),
  );
  const challenge = base64UrlEncode(digestBytes);

  return { verifier, challenge };
};

/** True when the URL is on this page's origin, i.e. IAM itself is the relying party. */
const isSameOriginUrl = (url: string | undefined): boolean => {
  if (!url) return false;
  try {
    return new URL(url).origin === globalThis.location.origin;
  } catch {
    return false;
  }
};

/** The fields of an /api/oidc/login JSON response the form acts on. */
type OidcLoginResponseBody = {
  error?: string;
  error_description?: string;
  captcha_site_key?: string;
  message?: string;
  mfa_id?: string;
  user_mfa?: string;
  redirect_uri?: string;
};

// Maps the backend's `user_mfa` channel string to the integer `mfa_type` the
// /mfa-check form expects: 1 = authenticator (6 digits, no resend), 2 = email
// / SMS / OTP-with-resend (6 digits). Unknown values fall back to 2.
const mapUserMfaToType = (channel: string | undefined): number => {
  if (!channel) return 2;
  const c = channel.toLowerCase();
  if (c === "authenticator" || c === "totp") return 1;
  if (c === "email" || c === "sms") return 2;
  return 2;
};

const buildOidcLoginFormSchema = (t: TFunction) =>
  z.object({
    username: z.email(t("OIDC_LOGIN_FORM.INVALID_EMAIL")),
    password: z.string().min(1, t("OIDC_LOGIN_FORM.PASSWORD_REQUIRED")),
  });

type OidcLoginFormValues = z.infer<ReturnType<typeof buildOidcLoginFormSchema>>;

interface OidcLoginFormProps {
  clientId: string;
  redirectUri: string;
  // Device-flow (RFC 8628) logins have no redirect_uri — the backend login call
  // completes with `{ success: true }` instead of a redirect_uri, and returnUrl
  // (the device verification page) is where the browser goes next.
  returnUrl?: string;
  scope?: string;
  state?: string;
  nonce?: string;
  codeChallenge?: string;
  codeChallengeMethod?: string;
  tenantId?: string;
  // Error the user is arriving with rather than one they just caused — a failed
  // SSO round trip (e.g. signup disabled for the tenant) sends the browser back
  // here with `error_description`, and it belongs in the same inline slot as a
  // failed password attempt instead of being dropped.
  initialError?: string;
  /**
   * When the configured page would offer exactly one action -- no password form, no sign-up
   * link, a single social provider of any kind -- start that provider's sign-in for the user
   * instead of waiting for the one possible click. Never on a page reached with an error, in
   * device flow, or a second time for the same sign-in request. Off unless the caller opts in.
   */
  autoStartSingleProvider?: boolean;
  /**
   * `login_hint` from the page URL. Used only when the project asks for the email first: a valid
   * one is looked up as if typed (once per sign-in request), else ignored.
   */
  loginHint?: string;
  /** The shell heading for the email step's current view; undefined for the login page's own. */
  onHeadingChange?: (heading: string | undefined) => void;
}

/** One automatic start per sign-in request: the request this tab last started one for. */
const AUTO_START_STORAGE_KEY = "oidc-auto-start-attempt";

const readAutoStartAttempt = (): string | null => {
  try {
    return sessionStorage.getItem(AUTO_START_STORAGE_KEY);
  } catch {
    return null;
  }
};

const recordAutoStartAttempt = (attempt: string) => {
  try {
    sessionStorage.setItem(AUTO_START_STORAGE_KEY, attempt);
  } catch {
    // Storage blocked: the in-memory guard still holds for this page load.
  }
};

export const OidcLoginForm = ({
  clientId,
  redirectUri,
  returnUrl,
  scope,
  state,
  nonce,
  codeChallenge,
  codeChallengeMethod,
  tenantId,
  initialError,
  autoStartSingleProvider = false,
  loginHint,
  onHeadingChange,
}: OidcLoginFormProps) => {
  const { t } = useT("iam.oidc");
  const loginFormSchema = useMemo(() => buildOidcLoginFormSchema(t), [t]);
  const navigate = useNavigate();
  const animCtx = useOidcAuthAnimation();
  // Same queries as the page, read from its cache; a failed one is not asked for again just
  // because the form mounted (see LOGIN_PAGE_QUERY_OPTIONS).
  const { data: loginOption, isLoading: isLoginOptionLoading } = useGetLoginOptions(
    tenantId,
    true,
    clientId,
    LOGIN_PAGE_QUERY_OPTIONS,
  );
  const {
    data: oidcUiConfig,
    captchaEnabled,
    usableCaptcha,
    captchaType: configCaptchaType,
  } = useOidcUiConfig(tenantId, LOGIN_PAGE_QUERY_OPTIONS);
  const { data: signUpSetting, isLoading: isSignUpSettingLoading } = useGetSignUpSetting(
    tenantId,
    LOGIN_PAGE_QUERY_OPTIONS,
  );
  const isSignUpEnabled = signUpSetting?.isSignUpEnable ?? false;
  const [accounts, setAccounts] = useState<OidcAccountInfo[]>([]);
  const [isSelectingAccount, setIsSelectingAccount] = useState(false);
  const [isLoading, setIsLoading] = useState(false);
  const [showPassword, setShowPassword] = useState(false);
  const [serverError, setServerError] = useState<string | null>(null);
  // Kept apart from serverError: this one arrives from a round trip the form cannot retry, and
  // it is shown as a modal rather than a line under the password field.
  const [roundTripError, setRoundTripError] = useState<string | null>(initialError ?? null);
  const [showActivationError, setShowActivationError] = useState(false);
  const [activeCodeChallenge, setActiveCodeChallenge] = useState(codeChallenge);
  const [activeCodeChallengeMethod, setActiveCodeChallengeMethod] = useState(
    codeChallengeMethod || "S256",
  );
  // Set when the server asks for a captcha the page did not show (captcha_enabled), with the site key it sent.
  const [captchaRequired, setCaptchaRequired] = useState(false);
  const [serverCaptchaSiteKey, setServerCaptchaSiteKey] = useState<string | null>(null);
  // Set when the client is a native app: the redirect is attempted by OidcAppHandoff, which
  // replaces the form so the user has a way back if the OS does not open the app.
  const [appHandoffUrl, setAppHandoffUrl] = useState<string | null>(null);
  const formRef = useRef<HTMLFormElement>(null);
  // The application's sign-in lives ten minutes on the server. A page left open longer would sign
  // the user in here and then fail at the application, so past the limit the page stops and sends
  // the user back to the application to start again. Pages without a redirect_uri (device flow)
  // have no such sign-in to lose.
  const pageExpired = useSignInPageExpiry(state, !!state && !!redirectUri);

  const isAuthenticating =
    isLoading || animCtx?.phase === "submitting" || animCtx?.phase === "succeeded";
  // The expired dialog only closes when there is no confirmed application to go back to.
  const [expiredDismissed, setExpiredDismissed] = useState(false);
  const expiredDialogOpen = pageExpired && !isAuthenticating && !expiredDismissed;

  function shake() {
    if (!formRef.current) return;
    formRef.current.classList.remove("oidc-animate-shake");
    void formRef.current.offsetWidth;
    formRef.current.classList.add("oidc-animate-shake");
  }

  const form = useForm<OidcLoginFormValues>({
    defaultValues: {
      username: "",
      password: "",
    },
    resolver: zodResolver(loginFormSchema),
  });

  const {
    formState: { isValid },
  } = form;

  // A usable captcha is shown before the first submit (the server asks for it on every attempt);
  // otherwise only after the server answers captcha_enabled, with the site key it sent.
  const captchaSiteKey =
    usableCaptcha?.siteKey ||
    serverCaptchaSiteKey ||
    oidcUiConfig?.captcha?.key ||
    getRuntimeEnv("BLOCKS_GOOGLE_SITE_KEY") ||
    "";
  const captchaType = usableCaptcha?.type ?? configCaptchaType ?? "reCaptcha-v2-checkbox";
  const {
    captcha,
    code: captchaCode,
    reset: resetCaptcha,
  } = useCaptcha({
    siteKey: captchaSiteKey,
    type: captchaType,
    generator: oidcUiConfig?.captcha?.generator,
  });
  const isTokenNeed =
    !!usableCaptcha || (captchaRequired && (captchaEnabled || !!serverCaptchaSiteKey));

  const activationUrl = buildOIDCNavigationUrl("/oidc/activation");
  const forgotPasswordUrl = buildOIDCNavigationUrl("/oidc/forgot-password");

  const ensurePkceState = async () => {
    // External relying party (e.g. Dependency-Track) already supplied its own
    // code_challenge in the authorize/login URL. Its matching code_verifier lives
    // on the RP's own origin and is exchanged there, so we MUST forward the
    // challenge verbatim and must NOT generate our own or touch sessionStorage —
    // doing so would bind the auth code to a challenge whose verifier the RP
    // never has, causing "PKCE code_verifier is invalid" at token exchange.
    if (codeChallenge) {
      return {
        codeChallenge,
        codeChallengeMethod: codeChallengeMethod || "S256",
      };
    }

    // An outside relying party that sent no challenge redeems the code with its client secret
    // (its "PKCE Enabled" setting is off). Send no challenge for it either: one made here would
    // bind the code to a verifier the RP never has, and the token endpoint refuses such a code
    // without it ("PKCE code_verifier is required"). Make a pair only when IAM itself is the RP,
    // the same rule as the consent screen.
    if (!isSameOriginUrl(redirectUri)) {
      return { codeChallenge: undefined, codeChallengeMethod: undefined };
    }

    const existingVerifier = sessionStorage.getItem("oidc-code-verifier");

    if (existingVerifier && activeCodeChallenge) {
      return {
        codeChallenge: activeCodeChallenge,
        codeChallengeMethod: activeCodeChallengeMethod || "S256",
      };
    }

    const { verifier, challenge } = await generatePkcePair();
    sessionStorage.setItem("oidc-code-verifier", verifier);
    setActiveCodeChallenge(challenge);
    setActiveCodeChallengeMethod("S256");

    return {
      codeChallenge: challenge,
      codeChallengeMethod: "S256",
    };
  };

  /**
   * Finishes a login the server accepted (HTTP 200 JSON): on to MFA, to a native app through the
   * hand-off block, or to the client's redirect_uri (device flow: the same-origin returnUrl).
   */
  const completeLogin = async (data: OidcLoginResponseBody) => {
    // Backend may signal MFA required via a 200 with `error: "mfa_enabled"`
    // (matches /api/oidc/login contract: { error, error_description, mfa_id, user_mfa }).
    if (data?.error === "mfa_enabled" && data?.mfa_id) {
      animCtx?.resetAnimation();
      const mfaType = mapUserMfaToType(data.user_mfa);
      navigate(
        buildOIDCNavigationUrl(
          `/oidc/mfa-check?mfa_id=${encodeURIComponent(data.mfa_id)}&mfa_type=${mfaType}`,
        ),
      );
      return;
    }

    // Checked before the success animation: the shell swaps its children for the success
    // screen once that animation finishes, which would unmount the hand-off block.
    if (data.redirect_uri && isAppRedirectUrl(data.redirect_uri)) {
      animCtx?.resetAnimation();
      setAppHandoffUrl(data.redirect_uri);
      setIsLoading(false);
      return;
    }

    await animCtx?.succeedAnimation();
    // Normal flow always gets `redirect_uri` back; only device flow (RFC 8628)
    // completes with `{ success: true }` and no redirect_uri, so returnUrl is
    // only ever used as a fallback for that case, never preferred over it.
    // redirect_uri is validated by the server against the client; returnUrl comes from
    // the query string, so it may only point back at this origin.
    const navigated = data.redirect_uri
      ? navigateToUrl(data.redirect_uri)
      : !!returnUrl && navigateToSameOrigin(returnUrl);
    if (!navigated) {
      const errMsg = t("OIDC_LOGIN_FORM.NO_REDIRECT_TARGET");
      shake();
      setServerError(errMsg);
      await animCtx?.failAnimation(errMsg);
      setIsLoading(false);
    }
  };

  /** Shows why a login the server refused (non-2xx JSON) failed, by its error code. */
  const showLoginFailure = async (data: OidcLoginResponseBody | null | undefined) => {
    const errorMsg = data?.error_description || data?.message || t("OIDC_LOGIN_FORM.LOGIN_FAILED");
    const errorCode = data?.error;

    shake();
    if (errorCode === "account_locked") {
      const msg = t("OIDC_LOGIN_FORM.ACCOUNT_LOCKED");
      setServerError(msg);
      await animCtx?.failAnimation(msg);
    } else if (errorCode === "organization_disabled") {
      const msg = t("iam.shared:ORGANIZATION.DISABLED_MESSAGE");
      setServerError(msg);
      await animCtx?.failAnimation(msg);
    } else if (errorCode === "account_not_verified") {
      animCtx?.resetAnimation();
      setShowActivationError(true);
    } else if (errorCode === "captcha_enabled") {
      const msg = t("OIDC_LOGIN_FORM.CAPTCHA_REQUIRED");
      setServerError(msg);
      await animCtx?.failAnimation(msg);
      setCaptchaRequired(true);
      if (data?.captcha_site_key) setServerCaptchaSiteKey(data.captcha_site_key);
      resetCaptcha();
    } else if (errorCode === "invalid_credentials" || errorCode === "captcha_invalid") {
      const msg =
        errorCode === "captcha_invalid"
          ? t("OIDC_LOGIN_FORM.CAPTCHA_FAILED")
          : t("OIDC_LOGIN_FORM.INVALID_CREDENTIALS");
      setServerError(msg);
      await animCtx?.failAnimation(msg);
      resetCaptcha();
    } else {
      setServerError(errorMsg);
      await animCtx?.failAnimation(errorMsg);
    }
  };

  const onSubmitHandler = async (values: OidcLoginFormValues) => {
    setIsLoading(true);
    setShowActivationError(false);
    setServerError(null);
    animCtx?.startAnimation();

    try {
      // The RP's own challenge, IAM's own pair when IAM is the RP, or none for an RP that sent none.
      const {
        codeChallenge: effectiveCodeChallenge,
        codeChallengeMethod: effectiveCodeChallengeMethod,
      } = await ensurePkceState();

      // Use provided tenantId; if absent, fallback to configured tenant key when available.
      const finalTenantId = tenantId || getRuntimeEnv("BLOCKS_X_BLOCKS_KEY") || undefined;

      const payload = {
        username: values.username,
        password: values.password,
        client_id: clientId,
        redirect_uri: redirectUri,
        // Omitted rather than sent empty when the page was reached without a full
        // authorize request (e.g. the "log in" link on an activation email) — an empty
        // scope is rejected as missing, whereas an absent one takes the server default.
        ...(scope ? { scope } : {}),
        state: state || "",
        nonce: nonce || "",
        code_challenge: effectiveCodeChallenge,
        code_challenge_method: effectiveCodeChallengeMethod,
        tenant_id: finalTenantId || "",
        // binds the JSON field name "captcha_code" — not "captchaCode".
        ...(isTokenNeed && captchaCode ? { captcha_code: captchaCode } : {}),
      };

      const response = await fetch(AUTH_ENDPOINTS.OIDC_LOGIN, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "X-Blocks-Key": finalTenantId || "",
        },
        body: JSON.stringify(payload),
      });

      if (response.ok) {
        const data = await response.json();
        setCaptchaRequired(false);
        await completeLogin(data);
        return;
      }

      let data;
      try {
        const contentType = response.headers.get("content-type");
        if (contentType && contentType.includes("application/json")) {
          data = await response.json();
        } else if (!response.ok) {
          const errMsg = t("OIDC_LOGIN_FORM.SERVER_ERROR", { status: response.status });
          shake();
          setServerError(errMsg);
          await animCtx?.failAnimation(errMsg);
          setIsLoading(false);
          return;
        } else {
          // Success but no JSON content - code is in URL
          await animCtx?.succeedAnimation();
          return;
        }
      } catch (parseError) {
        console.error("Error parsing response:", parseError);
        animCtx?.resetAnimation();
        setIsLoading(false);
        return;
      }

      if (response.ok || response.status === 200) {
        if (data?.status === "account_selection_required" && data?.accounts?.length > 0) {
          animCtx?.resetAnimation();
          setAccounts(data.accounts);
          setIsSelectingAccount(true);
          setIsLoading(false);
          setCaptchaRequired(false);
          return;
        }

        setCaptchaRequired(false);
        await animCtx?.succeedAnimation();
        return;
      }

      await showLoginFailure(data);
    } catch (error) {
      console.error("Login error:", error);
      const msg = t("OIDC_LOGIN_FORM.UNEXPECTED_ERROR");
      shake();
      setServerError(msg);
      await animCtx?.failAnimation(msg);
    } finally {
      setIsLoading(false);
    }
  };

  const handleAccountSelect = async (account: OidcAccountInfo) => {
    try {
      const {
        codeChallenge: effectiveCodeChallenge,
        codeChallengeMethod: effectiveCodeChallengeMethod,
      } = await ensurePkceState();
      const effectiveTenantId =
        account.tenant_id || tenantId || getRuntimeEnv("BLOCKS_X_BLOCKS_KEY") || "";

      // Continue account selection with the same PKCE challenge to keep flow consistent.
      const response = await authService.selectOidcAccount({
        userId: account.user_id,
        tenantId: effectiveTenantId,
        clientId,
        redirectUri,
        scope,
        state,
        nonce,
        code_challenge: effectiveCodeChallenge,
        code_challenge_method: effectiveCodeChallengeMethod,
      });

      // Redirect to permission screen or authorization endpoint
      if (response.redirect_url) {
        window.location.href = response.redirect_url;
      } else {
        setServerError(t(OIDC_LOGIN_FORM_SELECT_ACCOUNT_FAILED));
      }
    } catch (error: unknown) {
      if (isErrorWithErrors(error)) {
        const errorCode = error.errors?.error;
        const errorDesc = error.errors?.error_description;
        const message = Array.isArray(errorDesc)
          ? errorDesc[0]
          : ((errorDesc || errorCode || t(OIDC_LOGIN_FORM_SELECT_ACCOUNT_FAILED)) as string);
        setServerError(message);
      } else {
        setServerError(t(OIDC_LOGIN_FORM_SELECT_ACCOUNT_FAILED));
      }
    }
  };

  useEffect(() => {
    if (!isValid && captchaCode) resetCaptcha();
  }, [captchaCode, isValid, resetCaptcha]);

  // The project and this application decide the methods. If the options fail to load, the
  // password form stays: the server still refuses a method that is turned off.
  const isOptionsLoading = isLoginOptionLoading || isSignUpSettingLoading;
  const allowedGrantTypes = loginOption?.allowedGrantTypes;
  const showPasswordLogin = !allowedGrantTypes || allowedGrantTypes.includes(GRANT_TYPES.password);
  const showSocialLogin = !!loginOption?.ssoInfo?.length;
  const noSignInMethod = !showPasswordLogin && !showSocialLogin;
  const ssoProviders = getAvailableSsoProviders(loginOption);

  // The request the provider buttons (and the automatic start) sign in for.
  const ssoContext = useMemo<OidcSocialSignInContext>(
    () => ({
      clientId,
      redirectUri,
      scope,
      state,
      nonce,
      code_challenge: activeCodeChallenge,
      code_challenge_method: activeCodeChallengeMethod,
      tenantId,
      returnUrl,
    }),
    [
      clientId,
      redirectUri,
      scope,
      state,
      nonce,
      activeCodeChallenge,
      activeCodeChallengeMethod,
      tenantId,
      returnUrl,
    ],
  );

  // The email step (blocks-iam#754): only when IAM says it can change the outcome (rule 10).
  // Decided once the options are in; with it, the page never starts the only provider by itself.
  const emailFirst = isEmailFirstOn(loginOption, isOptionsLoading);

  // One provider and nothing else to choose (see autoStartSingleProvider): the only provider.
  const onlyProvider = pickOnlyProvider(ssoProviders, [
    autoStartSingleProvider,
    !emailFirst,
    !pageExpired,
    !isOptionsLoading,
    !!loginOption,
    !showPasswordLogin,
    !isSignUpEnabled,
    !initialError,
    !returnUrl,
  ]);
  // Keyed by the sign-in request: once it has been tried (and the user is back here, e.g.
  // having left the provider without finishing), the page waits for their click instead. The
  // last attempt is read once, as this page loads, so recording this one does not hide it.
  const autoStartAttempt = `${clientId}|${state ?? ""}|${nonce ?? ""}`;
  const [attemptBeforeThisPage] = useState(readAutoStartAttempt);
  const [autoStartFailed, setAutoStartFailed] = useState(false);
  const autoStartedRef = useRef(false);
  // The provider being started, while the page leaves for it.
  const autoStartProvider = pickOnlyProvider(onlyProvider ? [onlyProvider] : [], [
    attemptBeforeThisPage !== autoStartAttempt,
    !autoStartFailed,
  ]);
  const autoStartProviderId = autoStartProvider?.provider;
  const autoStartProviderClientId = autoStartProvider?.clientId;

  useEffect(() => {
    if (!autoStartProviderId || !autoStartProviderClientId || autoStartedRef.current) return;
    autoStartedRef.current = true;
    recordAutoStartAttempt(autoStartAttempt);
    void startOidcSocialSignIn({
      provider: autoStartProviderId,
      providerClientId: autoStartProviderClientId,
      oidcContext: ssoContext,
      // Back from the provider returns to the application, not to this page.
      replace: true,
    }).then((leaving) => {
      // It failed and said why in a toast; the provider's button below is the way on.
      if (!leaving) setAutoStartFailed(true);
    });
  }, [autoStartProviderId, autoStartProviderClientId, autoStartAttempt, ssoContext]);

  const step2ProvidersRef = useRef<HTMLDivElement>(null);
  const emailFlow = useEmailFirstFlow({
    enabled: emailFirst,
    optionsLoading: isOptionsLoading,
    clientId,
    tenantId,
    loginHint,
    hintBlocked: !!initialError || pageExpired,
    hintAlreadyStarted: attemptBeforeThisPage === autoStartAttempt,
    recordHintStart: () => recordAutoStartAttempt(autoStartAttempt),
    ssoContext,
    showPasswordLogin,
    onStep2: (email) => prefillStepTwo(form, showPasswordLogin, email),
    copy: oidcUiConfig?.template?.pages.emailFirst,
    onHeadingChange,
    focusStep2: () => focusStepTwo(form, showPasswordLogin, step2ProvidersRef.current),
  });

  if (appHandoffUrl) return <OidcAppHandoff url={appHandoffUrl} />;

  if (!oidcUiConfig?.template) return null;
  const loginCopy = oidcUiConfig.template.pages.login;

  // Which methods to draw is the server's answer, so none is drawn before it arrives: drawing
  // the password form first and removing it once a social-only answer lands reads as a blink.
  // OIDCSignin normally has both answers cached before this form mounts.
  if (emailFlow.showSkeleton) {
    return <OidcLoginFormSkeleton />;
  }

  if (isSelectingAccount && accounts.length > 0) {
    return (
      <OidcAccountSelector
        accounts={accounts}
        onAccountSelect={handleAccountSelect}
        isLoading={isLoading}
      />
    );
  }

  /**
   * Hands the user back to the application that sent them, through the address the server
   * confirmed as registered (decided on click, from the answer held then). Until it is confirmed,
   * or when it is not, the modal is dismissed: the form behind is better than a dead modal, and
   * an address only the URL names is never followed.
   */
  const leaveToApplication = (returnTarget: ReturnTarget) => {
    if (returnTarget.redirectUri && navigateToUrl(returnTarget.redirectUri)) return;
    setRoundTripError(null);
  };

  /**
   * Leaves an expired page for the application's confirmed origin, where the application starts
   * a new sign-in; its redirect_uri is a callback that needs a code. A confirmed app-scheme
   * address has no web origin and is handed back as it is. Without either the dialog closes.
   */
  const backToApplication = (returnTarget: ReturnTarget) => {
    if (returnTarget.applicationOrigin) {
      globalThis.location.href = returnTarget.applicationOrigin;
      return;
    }
    if (returnTarget.redirectUri && navigateToUrl(returnTarget.redirectUri)) return;
    setExpiredDismissed(true);
  };

  // Not over a sign-in already under way: one that started before the limit still has time left.

  if (showActivationError) {
    return (
      <div className="flex flex-col gap-4">
        <div
          className="rounded-lg p-4"
          style={{ background: "var(--danger-soft)", border: "1px solid var(--danger-border)" }}
        >
          <p
            className="mb-1 text-sm font-semibold oidc-font-orbitron"
            style={{ color: "var(--danger)" }}
          >
            {loginCopy.activationErrorTitle}
          </p>
          <p className="text-xs oidc-font-rajdhani" style={{ color: "var(--danger)" }}>
            {loginCopy.activationErrorMessage}
          </p>
        </div>
        <div className="flex flex-col gap-2">
          <button
            type="button"
            onClick={() => (window.location.href = activationUrl)}
            className="oidc-sci-fi-btn-outline w-full"
          >
            {loginCopy.activateAccountButton}
          </button>
          <button
            type="button"
            onClick={() => {
              setShowActivationError(false);
              form.reset();
            }}
            className="oidc-sci-fi-btn-outline w-full"
            style={{ opacity: 0.7 }}
          >
            {loginCopy.backToLoginButton}
          </button>
        </div>
      </div>
    );
  }

  const dialogs = (
    <OidcLoginDialogs
      expired={expiredDialogOpen}
      roundTripError={roundTripError}
      returnTargetRequest={{ clientId, redirectUri, tenantId }}
      backToLoginLabel={loginCopy.backToLoginButton}
      onExpiredAction={backToApplication}
      onErrorAction={leaveToApplication}
    />
  );

  const signupLine = (
    <OidcSignupLine
      enabled={isSignUpEnabled}
      tenantId={tenantId}
      prompt={loginCopy.signupPrompt}
      linkText={loginCopy.signupLink}
    />
  );

  // The email step's own views (step 1, the redirect and the choice); step 2 is the form below.
  const emailFirstCopy = oidcUiConfig.template.pages.emailFirst;
  if (emailFlow.ownView) {
    return (
      <>
        {dialogs}
        <OidcEmailFirstViews
          flow={emailFlow}
          copy={emailFirstCopy}
          ssoContext={ssoContext}
          signupLine={signupLine}
        />
      </>
    );
  }

  const isEmailFirstStep2 = emailFlow.isStep2;
  // "Use a different email" on step 2: back to step 1 with the email as it now stands.
  const backToEmailStep = () => {
    setServerError(null);
    emailFlow.chooseDifferentEmail(leaveStepTwo(form, showPasswordLogin));
  };

  return (
    <>
      {dialogs}

      {isEmailFirstStep2 && (
        <div className="mb-4">
          <EmailFirstLink onClick={backToEmailStep}>
            {emailFirstCopy.useDifferentEmailLink}
          </EmailFirstLink>
        </div>
      )}

      {noSignInMethod && (
        <p className="text-sm" style={{ color: "var(--muted)" }} data-testid="no-sign-in-method">
          {t("OIDC_LOGIN_FORM.NO_SIGN_IN_METHOD")}
        </p>
      )}

      {showPasswordLogin && (
        <Form {...form}>
          <form
            ref={formRef}
            onSubmit={(event) => form.handleSubmit(onSubmitHandler, shake)(event)}
            className="flex flex-col gap-5 w-full"
            noValidate
          >
            {/* Email */}
            <FormField
              control={form.control}
              name="username"
              render={({ field }) => (
                <FormItem>
                  <div className="flex flex-col gap-2">
                    <label htmlFor="oidc-email" className="oidc-sci-fi-label">
                      {loginCopy.emailLabel}
                    </label>
                    <FormControl>
                      <input
                        id="oidc-email"
                        type="email"
                        autoComplete="email"
                        placeholder={t("OIDC_LOGIN_FORM.EMAIL_PLACEHOLDER")}
                        className="oidc-sci-fi-input"
                        aria-invalid={!!form.formState.errors.username}
                        disabled={isAuthenticating}
                        {...field}
                      />
                    </FormControl>
                    <FormMessage
                      className="text-xs oidc-font-rajdhani"
                      style={{ color: "var(--danger)" }}
                    />
                  </div>
                </FormItem>
              )}
            />

            {/* Password */}
            <FormField
              control={form.control}
              name="password"
              render={({ field }) => (
                <FormItem>
                  <div className="flex flex-col gap-2">
                    <div className="flex justify-between items-center">
                      <label htmlFor="oidc-password" className="oidc-sci-fi-label">
                        {loginCopy.passwordLabel}
                      </label>
                      <Link
                        to={forgotPasswordUrl}
                        className="oidc-sci-fi-link"
                        style={{ fontSize: "0.75rem" }}
                      >
                        {loginCopy.forgotPasswordLink}
                      </Link>
                    </div>
                    <FormControl>
                      <div className="relative">
                        <input
                          id="oidc-password"
                          type={showPassword ? "text" : "password"}
                          autoComplete="current-password"
                          placeholder="••••••••"
                          className="oidc-sci-fi-input"
                          style={{ paddingRight: "2.75rem" }}
                          aria-invalid={!!form.formState.errors.password}
                          disabled={isAuthenticating}
                          {...field}
                        />
                        <button
                          type="button"
                          tabIndex={-1}
                          onClick={() => setShowPassword((v) => !v)}
                          className="absolute right-3 top-1/2 -translate-y-1/2"
                          style={{
                            color: "var(--muted)",
                            background: "none",
                            border: "none",
                            cursor: "pointer",
                            padding: 0,
                          }}
                          aria-label={
                            showPassword
                              ? t("OIDC_LOGIN_FORM.HIDE_PASSWORD")
                              : t("OIDC_LOGIN_FORM.SHOW_PASSWORD")
                          }
                        >
                          {showPassword ? <EyeOff size={16} /> : <Eye size={16} />}
                        </button>
                      </div>
                    </FormControl>
                    <FormMessage
                      className="text-xs oidc-font-rajdhani"
                      style={{ color: "var(--danger)" }}
                    />
                  </div>
                </FormItem>
              )}
            />

            {/* CAPTCHA: before the first submit when usable, or after the server asked for one */}
            {isTokenNeed && isValid && <Captcha {...captcha} />}

            {/* Inline server error */}
            {serverError && (
              <p
                role="alert"
                className="text-sm"
                style={{ color: "var(--danger)", fontFamily: "system-ui, sans-serif" }}
              >
                {serverError}
              </p>
            )}

            {/* Submit */}
            <button
              type="submit"
              disabled={isAuthenticating || (isTokenNeed && !captchaCode)}
              className="oidc-sci-fi-btn mt-3 w-full flex items-center justify-center gap-2"
            >
              {isAuthenticating ? (
                <>
                  <Loader size={16} className="oidc-spin-slow" />
                  <span>{t("OIDC_LOGIN_FORM.AUTHENTICATING")}</span>
                </>
              ) : (
                <>
                  <span>{loginCopy.submitButton}</span>
                  <ArrowRight size={16} />
                </>
              )}
            </button>
          </form>
        </Form>
      )}

      {showPasswordLogin && showSocialLogin && (
        <div className="my-2 mt-4 flex items-center gap-3">
          <div className="flex-1 border-t" style={{ borderColor: "var(--border)" }} />
          <span className="text-xs oidc-font-rajdhani" style={{ color: "var(--muted)" }}>
            {loginCopy.ssoSeparatorText}
          </span>
          <div className="flex-1 border-t" style={{ borderColor: "var(--border)" }} />
        </div>
      )}

      {/* While the page leaves for the only provider, this row says so plainly and the
          provider's button below holds still; if the start fails the row goes and the button
          comes back as the way on. */}
      {autoStartProvider && (
        <div
          role="status"
          data-testid="oidc-auto-start"
          className="mb-4 flex items-center gap-3 rounded-lg px-4 py-3"
          // Tinted from the accent over the card's own surface rather than --accent-soft,
          // which tenants set freely (sometimes a solid colour): the text keeps the theme's
          // --fg-on---surface contrast whatever the palette.
          style={{
            background: "color-mix(in srgb, var(--accent) 8%, var(--surface))",
            border: "1px solid color-mix(in srgb, var(--accent) 35%, var(--surface))",
          }}
        >
          <Loader
            size={18}
            className="oidc-spin-slow shrink-0"
            style={{ color: "var(--accent)" }}
            aria-hidden
          />
          <span className="text-sm font-semibold" style={{ color: "var(--fg)" }}>
            {/* A tenant's own SSO has no brand name here ("Bring your own SSO" is a setup
                label), so it gets a generic line. */}
            {autoStartProvider.provider === SSO_PROVIDERS.ownsso
              ? t("OIDC_LOGIN_FORM.REDIRECTING_TO_SIGN_IN")
              : t("OIDC_LOGIN_FORM.REDIRECTING_TO_PROVIDER", { provider: autoStartProvider.label })}
          </span>
        </div>
      )}

      {emailFlow.showNoMatch && (
        // <output> is a live status region (role "status").
        <output className="mb-4 block text-sm" style={{ color: "var(--muted)" }}>
          {emailFirstCopy.noMatchMessage}
        </output>
      )}

      {showSocialLogin && isEmailFirstStep2 && (
        <div ref={step2ProvidersRef} className="contents">
          <EmailFirstSsoSignin
            control={form.control}
            showPasswordLogin={showPasswordLogin}
            stepOneEmail={emailFlow.state.email}
            loginOption={loginOption}
            oidcContext={ssoContext}
          />
        </div>
      )}

      {showSocialLogin && !isEmailFirstStep2 && (
        <SsoSignin
          loginOption={loginOption}
          mode="oidc"
          oidcContext={ssoContext}
          disabled={!!autoStartProvider}
        />
      )}

      {signupLine}
    </>
  );
};

type OidcLoginFormApi = ReturnType<typeof useForm<OidcLoginFormValues>>;

/** Step 2 of the email step: the password form starts with the step's email. */
const prefillStepTwo = (form: OidcLoginFormApi, showPasswordLogin: boolean, email: string) => {
  if (showPasswordLogin) form.setValue("username", email);
};

/** Step 2 appeared: on to the password when the email is filled in, else the first provider. */
const focusStepTwo = (
  form: OidcLoginFormApi,
  showPasswordLogin: boolean,
  providers: HTMLElement | null,
) => {
  if (!showPasswordLogin) {
    providers?.querySelector("button")?.focus();
    return;
  }
  form.setFocus(form.getValues("username") ? "password" : "username");
};

/** Leaving step 2 for step 1: clears the password and errors; returns the email as typed there. */
const leaveStepTwo = (form: OidcLoginFormApi, showPasswordLogin: boolean): string => {
  const typed = showPasswordLogin ? form.getValues("username").trim() : "";
  form.setValue("password", "");
  form.clearErrors();
  return typed;
};

/** The single provider when there is exactly one and every condition holds, else undefined. */
const pickOnlyProvider = <T,>(providers: readonly T[], conditions: readonly boolean[]) =>
  providers.length === 1 && conditions.every(Boolean) ? providers[0] : undefined;

type ReturnTargetRequest = { clientId?: string; redirectUri?: string; tenantId?: string };

type OidcLoginDialogProps = {
  expired: boolean;
  returnTargetRequest: ReturnTargetRequest;
  backToLoginLabel: string;
  onExpiredAction: (target: ReturnTarget) => void;
  onErrorAction: (target: ReturnTarget) => void;
};

/**
 * The page's dialogs: the expired sign-in, else the error the sign-in request arrived with. The way
 * back is asked of the server only while one of them is open, so a plain view of the page asks
 * nothing; each action reads the answer held when it is clicked.
 */
const OidcLoginDialogs = ({
  roundTripError,
  ...props
}: OidcLoginDialogProps & { roundTripError: string | null }) => {
  if (!props.expired && !roundTripError) return null;
  return <OpenOidcLoginDialog roundTripError={roundTripError ?? ""} {...props} />;
};

const OpenOidcLoginDialog = ({
  expired,
  roundTripError,
  returnTargetRequest,
  backToLoginLabel,
  onExpiredAction,
  onErrorAction,
}: OidcLoginDialogProps & { roundTripError: string }) => {
  const { t } = useT("iam.oidc");
  const returnTarget = useReturnTarget(returnTargetRequest);
  if (expired) {
    const leavesToApplication = !!returnTarget.applicationOrigin || !!returnTarget.redirectUri;
    return (
      <OidcErrorDialog
        title={t("ERROR_SCREEN.SIGN_IN_EXPIRED_TITLE")}
        message={t("ERROR_SCREEN.FLOW_EXPIRED_MESSAGE")}
        actionLabel={
          leavesToApplication
            ? t("ERROR_SCREEN.BACK_TO_APPLICATION")
            : t("ERROR_SCREEN.BACK_TO_SIGN_IN")
        }
        onAction={() => onExpiredAction(returnTarget)}
      />
    );
  }
  return (
    <OidcErrorDialog
      title={t("OIDC_LOGIN_FORM.SIGN_IN_UNAVAILABLE")}
      message={roundTripError}
      actionLabel={backToLoginLabel}
      onAction={() => onErrorAction(returnTarget)}
    />
  );
};

/** The login page's "create an account" line. The link keeps the sign-in request, never an email. */
const OidcSignupLine = ({
  enabled,
  tenantId,
  prompt,
  linkText,
}: {
  enabled: boolean;
  tenantId?: string;
  prompt: string;
  linkText: string;
}) => {
  if (!enabled) return null;
  const signupUrl = buildOIDCNavigationUrl("/oidc/signup");
  const signupQuery = signupUrl.includes("?") ? `?${signupUrl.split("?")[1]}` : "";
  const to = tenantId
    ? `/oidc/signup/${encodeURIComponent(tenantId)}${signupQuery}`
    : "/oidc/signup";
  return (
    <div className="mt-4">
      <p className="text-xs oidc-font-rajdhani" style={{ color: "var(--muted)" }}>
        {prompt}{" "}
        <Link to={to} className="oidc-sci-fi-link" style={{ fontSize: "0.75rem" }}>
          {linkText}
        </Link>
      </p>
    </div>
  );
};

/**
 * Step 2's provider buttons: today's one button per kind, each sending the email as `login_hint`
 * (T4): the email field's value when the password form shows and it is valid, else step 1's.
 * Its own component, so typing in the email field re-renders only these buttons.
 */
const EmailFirstSsoSignin = ({
  control,
  showPasswordLogin,
  stepOneEmail,
  loginOption,
  oidcContext,
}: {
  control: Control<OidcLoginFormValues>;
  showPasswordLogin: boolean;
  stepOneEmail: string;
  loginOption: LoginOption;
  oidcContext: OidcSocialSignInContext;
}) => {
  const typed = useWatch({ control, name: "username" });
  const hint = (showPasswordLogin && toLoginHint(typed)) || toLoginHint(stepOneEmail);
  return (
    <SsoSignin loginOption={loginOption} mode="oidc" oidcContext={oidcContext} loginHint={hint} />
  );
};
