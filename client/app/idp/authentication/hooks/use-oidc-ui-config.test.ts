import { createWrapper } from "@/test-utils/test-providers/query-client";
import { renderHook, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { mockHttpClientFactory } from "@/test-utils/__mocks__";
import { getRuntimeEnv } from "@/lib/runtime-env";
import {
  captchaTypeForProvider,
  DEFAULT_OIDC_UI_TEMPLATE,
  getUsableCaptcha,
  useOidcUiConfig,
} from "./use-oidc-ui-config";
import { OIDC_UI_TEMPLATE_FIXTURE } from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";

vi.mock("@/lib/http-client", () => mockHttpClientFactory());
vi.mock("@/lib/runtime-env", () => ({ getRuntimeEnv: vi.fn(() => "") }));
vi.mock("@blocks-idp/authentication/utils/oidc-utils", () => ({
  extractOIDCParams: vi.fn(() => ({})),
}));

const OIDC_UI_CONFIG_ENDPOINT = "/api/idp/oidc-ui-config";
const REQUEST_OPTIONS = { absoluteUrl: true, skipBlocksKey: true };

const mockConfigWithCaptcha = {
  captcha: { key: "site-key", provider: "google", generator: "v3" },
  template: null,
};
const mockConfigWithoutCaptcha = { captcha: null, template: null };

describe("useOidcUiConfig", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getRuntimeEnv).mockReturnValue("");
  });

  it("should resolve the tenant from the override argument and set captchaEnabled", async () => {
    vi.mocked(http.get).mockResolvedValue(mockConfigWithCaptcha);

    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    expect(http.get).toHaveBeenCalledWith(
      `${OIDC_UI_CONFIG_ENDPOINT}?tenantId=tenant-x`,
      { "X-Blocks-Key": "tenant-x" },
      REQUEST_OPTIONS,
    );
    expect(result.current.data).toEqual({
      ...mockConfigWithCaptcha,
      template: DEFAULT_OIDC_UI_TEMPLATE,
    });
    expect(result.current.captchaEnabled).toBe(true);
    expect(result.current.passwordPolicy).toBeNull();
  });

  it("should fall back to an empty tenant (no query, no header) when nothing resolves", async () => {
    vi.mocked(http.get).mockResolvedValue(mockConfigWithoutCaptcha);

    const { result } = renderHook(() => useOidcUiConfig(), { wrapper: createWrapper() });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    expect(http.get).toHaveBeenCalledWith(OIDC_UI_CONFIG_ENDPOINT, {}, REQUEST_OPTIONS);
    expect(result.current.data.template).toEqual(DEFAULT_OIDC_UI_TEMPLATE);
    expect(result.current.captchaEnabled).toBe(false);
  });

  it("should fall back to the runtime env tenant when no override is given", async () => {
    vi.mocked(getRuntimeEnv).mockReturnValue("env-tenant");
    vi.mocked(http.get).mockResolvedValue(mockConfigWithCaptcha);

    const { result } = renderHook(() => useOidcUiConfig(), { wrapper: createWrapper() });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    expect(http.get).toHaveBeenCalledWith(
      `${OIDC_UI_CONFIG_ENDPOINT}?tenantId=env-tenant`,
      { "X-Blocks-Key": "env-tenant" },
      REQUEST_OPTIONS,
    );
  });

  it("should surface errors", async () => {
    vi.mocked(http.get).mockRejectedValue(new Error("boom"));

    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });

    await waitFor(() => expect(result.current.isError).toBe(true));
    expect(result.current.captchaEnabled).toBe(false);
    expect(result.current.data.template).toEqual(DEFAULT_OIDC_UI_TEMPLATE);
    expect(result.current.passwordPolicy).toBeNull();
  });

  it("passes the structured public password policy through verbatim, with no compile step", async () => {
    const structuredPolicy = {
      minLength: 10,
      maxLength: 64,
      requireUppercase: false,
      requireLowercase: false,
      requireNumbers: true,
      requireSpecialChars: false,
      message: "At least 10 characters including one number.",
    };
    vi.mocked(http.get).mockResolvedValue({
      captcha: null,
      template: null,
      passwordPolicy: structuredPolicy,
    });
    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(result.current.passwordPolicy).toEqual(structuredPolicy);
  });

  it("reports null when the tenant has no structured policy configured", async () => {
    vi.mocked(http.get).mockResolvedValue({
      captcha: null,
      template: null,
      passwordPolicy: null,
    });
    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(result.current.passwordPolicy).toBeNull();
  });

  it("provides the frontend fallback template while the request is loading", () => {
    vi.mocked(http.get).mockReturnValue(new Promise(() => undefined));

    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });

    expect(result.current.isLoading).toBe(true);
    expect(result.current.data).toEqual({
      captcha: null,
      template: DEFAULT_OIDC_UI_TEMPLATE,
    });
  });

  it("falls back to the default copy for fields the stored template returns as null", async () => {
    const legacyTemplate = {
      ...OIDC_UI_TEMPLATE_FIXTURE,
      pages: {
        ...OIDC_UI_TEMPLATE_FIXTURE.pages,
        signup: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages.signup,
          heading: "Create Your KLAX Account",
          emailSentSubtitle: null,
        },
        forgotPassword: { ...OIDC_UI_TEMPLATE_FIXTURE.pages.forgotPassword, successSubtitle: null },
      },
    };
    vi.mocked(http.get).mockResolvedValue({ captcha: null, template: legacyTemplate });

    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    const pages = result.current.data.template!.pages;
    expect(pages.signup.heading).toBe("Create Your KLAX Account");
    expect(pages.signup.emailSentSubtitle).toBe(
      DEFAULT_OIDC_UI_TEMPLATE.pages.signup.emailSentSubtitle,
    );
    expect(pages.forgotPassword.successSubtitle).toBe(
      DEFAULT_OIDC_UI_TEMPLATE.pages.forgotPassword.successSubtitle,
    );
  });

  it("H11, H12: keeps saved email-first texts and fills a missing page or null fields (blocks-iam#754)", async () => {
    const { emailFirst: _omitted, ...pagesWithoutEmailFirst } = OIDC_UI_TEMPLATE_FIXTURE.pages;
    vi.mocked(http.get).mockResolvedValueOnce({
      captcha: null,
      template: { ...OIDC_UI_TEMPLATE_FIXTURE, pages: pagesWithoutEmailFirst },
    });
    const missing = renderHook(() => useOidcUiConfig("tenant-ef-missing"), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(missing.result.current.isSuccess).toBe(true));
    expect(missing.result.current.data.template!.pages.emailFirst).toEqual(
      DEFAULT_OIDC_UI_TEMPLATE.pages.emailFirst,
    );

    vi.mocked(http.get).mockResolvedValueOnce({
      captcha: null,
      template: {
        ...OIDC_UI_TEMPLATE_FIXTURE,
        pages: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages,
          emailFirst: { ...OIDC_UI_TEMPLATE_FIXTURE.pages.emailFirst, heading: null },
        },
      },
    });
    const partial = renderHook(() => useOidcUiConfig("tenant-ef-partial"), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(partial.result.current.isSuccess).toBe(true));
    const emailFirst = partial.result.current.data.template!.pages.emailFirst;
    expect(emailFirst.heading).toBe("Sign in");
    expect(emailFirst.continueButton).toBe("Next step");
    expect(emailFirst.redirectingMessage).toBe("Off to {provider} now");
  });

  it("uses the template returned by the public endpoint", async () => {
    const customTemplate = {
      ...OIDC_UI_TEMPLATE_FIXTURE,
      branding: {
        logoUrlLight: "https://example.test/logo-light.png",
        logoUrlDark: "https://example.test/logo-dark.png",
        brandName: "Acme",
      },
    };
    vi.mocked(http.get).mockResolvedValue({ captcha: null, template: customTemplate });

    const { result } = renderHook(() => useOidcUiConfig("tenant-x"), {
      wrapper: createWrapper(),
    });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(result.current.data.template).toMatchObject(customTemplate);
  });
});

describe("getUsableCaptcha (SPEC36: captcha usable on the login pages)", () => {
  it.each([
    ["recaptcha", "reCaptcha-v2-checkbox"],
    ["ReCaptcha", "reCaptcha-v2-checkbox"],
    ["hcaptcha", "hCaptcha"],
    ["HCAPTCHA", "hCaptcha"],
  ])("%s with a key is usable as %s", (provider, type) => {
    expect(getUsableCaptcha({ key: "site-key", provider, generator: "" })).toEqual({
      siteKey: "site-key",
      type,
    });
  });

  it.each([
    ["no config", null],
    ["an unknown provider", { key: "site-key", provider: "bcaptcha", generator: "" }],
    ["an empty provider", { key: "site-key", provider: "", generator: "" }],
    ["an empty key", { key: " ", provider: "recaptcha", generator: "" }],
  ])("%s is not usable", (_name, captcha) => {
    expect(getUsableCaptcha(captcha)).toBeNull();
  });

  it("maps a provider to its widget type, reCAPTCHA by default", () => {
    expect(captchaTypeForProvider("hcaptcha")).toBe("hCaptcha");
    expect(captchaTypeForProvider("recaptcha")).toBe("reCaptcha-v2-checkbox");
    expect(captchaTypeForProvider(undefined)).toBe("reCaptcha-v2-checkbox");
  });
});
