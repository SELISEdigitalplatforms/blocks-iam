import { useQuery } from "@tanstack/react-query";
import { serviceInstances } from "@/lib/http-client";
import { getRuntimeEnv } from "@/lib/runtime-env";
import { extractOIDCParams } from "@blocks-idp/authentication/utils/oidc-utils";
import {
  DEFAULT_OIDC_UI_TEMPLATE,
  normalizeOidcUiTemplate,
  type IOidcUiTemplate,
} from "@blocks-idp/authentication/models/oidc-ui-template";
import type { IOidcPasswordPolicy } from "@blocks-idp/authentication/utils/password-policy.util";
import {
  useRetryUnlessClientError,
  type LoginPageQueryOptions,
} from "@blocks-idp/authentication/hooks/login-page-query-options";

export { DEFAULT_OIDC_UI_TEMPLATE } from "@blocks-idp/authentication/models/oidc-ui-template";
export type { IOidcUiTemplate } from "@blocks-idp/authentication/models/oidc-ui-template";

export interface IOidcUiCaptchaConfig {
  key: string;
  provider: string;
  generator: string;
}

/** The widget types the login pages can render (see components/captcha). */
export type LoginCaptchaType = "reCaptcha-v2-checkbox" | "hCaptcha";

/** A captcha the login pages can show before the first submit: its site key and widget type. */
export interface IUsableCaptcha {
  siteKey: string;
  type: LoginCaptchaType;
}

/** The widget for a provider name: hCaptcha for `hcaptcha` (any case), otherwise the reCAPTCHA checkbox. */
export const captchaTypeForProvider = (provider?: string | null): LoginCaptchaType =>
  provider?.trim().toLowerCase() === "hcaptcha" ? "hCaptcha" : "reCaptcha-v2-checkbox";

/**
 * The captcha a login page shows before the first submit, or null when there is none to show:
 * a config is present, its provider is reCAPTCHA or hCaptcha (any case) and it has a site key.
 * Shared by the hosted, embedded and signup-link password pages so they agree with the server,
 * which enforces the captcha on every attempt for exactly these configurations.
 */
export const getUsableCaptcha = (captcha?: IOidcUiCaptchaConfig | null): IUsableCaptcha | null => {
  const provider = captcha?.provider?.trim().toLowerCase();
  const siteKey = captcha?.key?.trim();
  if (!siteKey || (provider !== "recaptcha" && provider !== "hcaptcha")) return null;
  return { siteKey, type: captchaTypeForProvider(provider) };
};

export interface IOidcUiConfig {
  captcha: IOidcUiCaptchaConfig | null;
  template: IOidcUiTemplate | null;
  /**
   * Whether the activation page must collect a password. Absent on servers predating the
   * setting, so anything other than an explicit `false` is treated as "collect one".
   */
  collectPasswordOnActivation?: boolean;
  passwordPolicy?: IOidcPasswordPolicy | null;
}

const OIDC_UI_CONFIG_ENDPOINT = "/api/idp/oidc-ui-config";
const TENANT_PATH_PATTERNS: RegExp[] = [
  /^\/oidc\/recover\/([^/?#]+)/,
  /^\/oidc\/activate\/([^/?#]+)/,
];

const resolveTenantIdFromPath = (): string | undefined => {
  if (typeof window === "undefined") return undefined;
  const path = window.location.pathname;
  for (const pattern of TENANT_PATH_PATTERNS) {
    const match = path.match(pattern);
    if (match?.[1]) return decodeURIComponent(match[1]);
  }
  return undefined;
};

export const resolveTenantId = (override?: string): string => {
  if (override) return override;
  if (typeof window !== "undefined") {
    const fromUrl = extractOIDCParams().tenantId;
    if (fromUrl) return fromUrl;
    const fromPath = resolveTenantIdFromPath();
    if (fromPath) return fromPath;
  }
  return getRuntimeEnv("BLOCKS_X_BLOCKS_KEY") || "";
};

export const useOidcUiConfig = (tenantIdOverride?: string, options?: LoginPageQueryOptions) => {
  const tenantId = resolveTenantId(tenantIdOverride);
  const url = tenantId
    ? `${OIDC_UI_CONFIG_ENDPOINT}?tenantId=${encodeURIComponent(tenantId)}`
    : OIDC_UI_CONFIG_ENDPOINT;
  const headers: Record<string, string> = tenantId ? { "X-Blocks-Key": tenantId } : {};

  const retry = useRetryUnlessClientError();
  const query = useQuery<IOidcUiConfig>({
    queryKey: ["oidc-ui-config", tenantId],
    queryFn: () =>
      serviceInstances.idpService.get(url, headers, {
        absoluteUrl: true,
        skipBlocksKey: true,
      }) as Promise<IOidcUiConfig>,
    retry,
    ...options,
  });

  const data: IOidcUiConfig = query.data
    ? {
        ...query.data,
        template: query.data.template
          ? normalizeOidcUiTemplate(query.data.template)
          : DEFAULT_OIDC_UI_TEMPLATE,
      }
    : { captcha: null, template: DEFAULT_OIDC_UI_TEMPLATE };
  // Passed through verbatim: plain data, no compile step, no RegExp ever constructed from it.
  const passwordPolicy: IOidcPasswordPolicy | null = query.data?.passwordPolicy ?? null;

  return {
    ...query,
    data,
    captchaEnabled: data.captcha != null,
    usableCaptcha: getUsableCaptcha(data.captcha),
    captchaType: captchaTypeForProvider(data.captcha?.provider),
    collectPasswordOnActivation: data.collectPasswordOnActivation !== false,
    passwordPolicy,
  };
};
