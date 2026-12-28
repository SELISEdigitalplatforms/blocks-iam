import { describe, expect, it, vi } from "vitest";
import { renderHook, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import {
  DEFAULT_OIDC_UI_TEMPLATE,
  normalizeOidcUiTemplate,
  type IOidcUiTemplate,
} from "./oidc-ui-template";
import { useOidcUiConfig } from "../hooks/use-oidc-ui-config";

const h = vi.hoisted(() => ({ get: vi.fn() }));
vi.mock("@/lib/http-client", () => ({ serviceInstances: { idpService: { get: h.get } } }));

const wrapper = ({ children }: { children: React.ReactNode }) => (
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    {children}
  </QueryClientProvider>
);

describe("OIDC layout defaults", () => {
  it.each([undefined, null, {}, { showAnimationPanel: undefined }, { showAnimationPanel: null }])(
    "defaults legacy layout %j to visible",
    (layout) => {
      const input = {
        branding: { brandName: "Legacy tenant" },
        layout,
      } as unknown as IOidcUiTemplate;
      const normalized = normalizeOidcUiTemplate(input);
      expect(normalized.layout.showAnimationPanel).toBe(true);
      expect(normalized.branding.brandName).toBe("Legacy tenant");
    },
  );

  it.each([true, false])("preserves the explicit value %s", (showAnimationPanel) => {
    const normalized = normalizeOidcUiTemplate({
      ...DEFAULT_OIDC_UI_TEMPLATE,
      layout: { showAnimationPanel },
    });
    expect(normalized.layout.showAnimationPanel).toBe(showAnimationPanel);
    expect(DEFAULT_OIDC_UI_TEMPLATE.layout.showAnimationPanel).toBe(true);
  });

  it("keeps the panel visible while configuration loads and when no template is stored", async () => {
    let resolve!: (value: unknown) => void;
    h.get.mockReturnValue(
      new Promise((value) => {
        resolve = value;
      }),
    );
    const { result } = renderHook(() => useOidcUiConfig("layout-loading"), { wrapper });
    expect(result.current.data.template!.layout.showAnimationPanel).toBe(true);
    resolve({ captcha: null, template: null });
    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(result.current.data.template!.layout.showAnimationPanel).toBe(true);
  });

  it("falls back to the visible default after a configuration request fails", async () => {
    h.get.mockRejectedValue(new Error("Config unavailable"));
    const { result } = renderHook(() => useOidcUiConfig("layout-failure"), { wrapper });
    await waitFor(() => expect(result.current.isError).toBe(true));
    expect(result.current.data.template!.layout.showAnimationPanel).toBe(true);
  });
});

describe("Terms and privacy addresses (blocks-iam#738)", () => {
  const signupWith = (urls: Record<string, unknown>) =>
    normalizeOidcUiTemplate({ pages: { signup: urls } } as unknown as IOidcUiTemplate).pages.signup;

  it("keeps the tenant's addresses", () => {
    const signup = signupWith({
      termsLinkUrl: "https://tenant.example/terms",
      privacyLinkUrl: "https://tenant.example/privacy",
    });
    expect(signup.termsLinkUrl).toBe("https://tenant.example/terms");
    expect(signup.privacyLinkUrl).toBe("https://tenant.example/privacy");
  });

  it.each([{}, { termsLinkUrl: null, privacyLinkUrl: null }])(
    "keeps today's pages when none are stored: %j",
    (urls) => {
      const signup = signupWith(urls);
      expect(signup.termsLinkUrl).toBe("https://selisegroup.com/software-development-terms/");
      expect(signup.privacyLinkUrl).toBe("https://selisegroup.com/privacy-policy/");
    },
  );
});

describe("Support address (blocks-iam#738)", () => {
  const supportWith = (shared: Record<string, unknown>) =>
    normalizeOidcUiTemplate({ pages: { shared } } as unknown as IOidcUiTemplate).pages.shared
      .supportLinkUrl;

  it("keeps the tenant's address", () => {
    expect(supportWith({ supportLinkUrl: "mailto:support@tenant.example" })).toBe(
      "mailto:support@tenant.example",
    );
  });

  it.each([{}, { supportLinkUrl: null }])("keeps today's page when none is stored: %j", (shared) => {
    expect(supportWith(shared)).toBe("https://docs.seliseblocks.com/");
  });
});

describe("Email-first page (blocks-iam#754, §6.5, H11, H12)", () => {
  const ENGLISH_DEFAULTS = {
    heading: "Sign in",
    emailLabel: "Email",
    continueButton: "Continue",
    providerChoiceHeading: "Choose how to sign in",
    redirectingMessage: "Taking you to {provider}\u2026",
    signInAnotherWayLink: "Sign in another way",
    useDifferentEmailLink: "Use a different email",
    noMatchMessage: "We couldn't find a company sign-in for this email. Choose how to sign in.",
  };

  it("the built-in texts are the spec's English defaults from iam.shared", () => {
    expect(DEFAULT_OIDC_UI_TEMPLATE.pages.emailFirst).toEqual(ENGLISH_DEFAULTS);
  });

  it.each([undefined, null, {}])("fills a missing page (%j) with the defaults", (emailFirst) => {
    const input = {
      ...DEFAULT_OIDC_UI_TEMPLATE,
      pages: { ...DEFAULT_OIDC_UI_TEMPLATE.pages, emailFirst },
    } as unknown as IOidcUiTemplate;
    expect(normalizeOidcUiTemplate(input).pages.emailFirst).toEqual(ENGLISH_DEFAULTS);
  });

  it("keeps saved texts and fills missing or null fields one by one", () => {
    const input = {
      ...DEFAULT_OIDC_UI_TEMPLATE,
      pages: {
        ...DEFAULT_OIDC_UI_TEMPLATE.pages,
        emailFirst: {
          heading: "Welcome back",
          continueButton: null,
          redirectingMessage: "Off to {provider}",
        },
      },
    } as unknown as IOidcUiTemplate;
    const emailFirst = normalizeOidcUiTemplate(input).pages.emailFirst;
    expect(emailFirst).toEqual({
      ...ENGLISH_DEFAULTS,
      heading: "Welcome back",
      redirectingMessage: "Off to {provider}",
    });
  });

  it("a template saved without the page keeps its other pages as saved", () => {
    const { emailFirst: _omitted, ...pages } = DEFAULT_OIDC_UI_TEMPLATE.pages;
    const input = {
      ...DEFAULT_OIDC_UI_TEMPLATE,
      pages: { ...pages, login: { ...pages.login, heading: "Saved login heading" } },
    } as unknown as IOidcUiTemplate;
    const normalized = normalizeOidcUiTemplate(input);
    expect(normalized.pages.login.heading).toBe("Saved login heading");
    expect(normalized.pages.emailFirst).toEqual(ENGLISH_DEFAULTS);
  });
});
