import { act, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router";
import { beforeEach, afterEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  navigate: vi.fn(),
  setAuthenticated: vi.fn(),
  setTokens: vi.fn(),
  signinBySSO: vi.fn(),
  showErrorToast: vi.fn(),
  context: {} as Record<string, unknown>,
  getCurrentOIDCParams: vi.fn(),
  buildOIDCNavigationUrl: vi.fn((p: string) => `built:${p}`),
  oidcUiConfig: undefined as unknown,
  uiConfigLoading: false,
  loginOptionsLoading: false,
  signUpSettingLoading: false,
  useGetLoginOptions: vi.fn(),
  useGetSignUpSetting: vi.fn(),
  uiConfigLoaded: false,
  uiConfigError: null as unknown,
  uiConfigFetching: false,
  refetchUiConfig: vi.fn(),
  refetchLoginOptions: vi.fn(),
  refetchSignUpSetting: vi.fn(),
  forgetStoredOidcTenant: vi.fn(),
  resolveLoginReturnTarget: vi.fn(() => ({ href: "https://app.example.com", external: true })),
  // The confirmed way back (GET /api/idp/return-target), as the server answered it.
  useLoginReturnTarget: vi.fn(() => ({ href: "https://app.example.com", external: true })),
  shellProps: null as Record<string, unknown> | null,
  formProps: null as Record<string, unknown> | null,
}));

vi.mock("react-router", async (importOriginal) => {
  const actual = await importOriginal<typeof import("react-router")>();
  return { ...actual, useNavigate: () => h.navigate };
});
vi.mock("@/store/useAuthStore", () => ({
  useAuthStore: vi.fn(() => ({
    setAuthenticated: h.setAuthenticated,
    setTokens: h.setTokens,
  })),
}));
vi.mock("@blocks-idp/authentication/services/oauth.service", () => ({
  oauthService: { signinBySSO: h.signinBySSO },
}));
vi.mock("@/hooks/use-toast", () => ({ showErrorToast: h.showErrorToast }));
vi.mock("@/layouts/oidc-layout", () => ({
  useOIDCContext: () => h.context,
  forgetStoredOidcTenant: h.forgetStoredOidcTenant,
}));
vi.mock("@blocks-idp/authentication/utils/oidc-utils", () => ({
  buildOIDCNavigationUrl: h.buildOIDCNavigationUrl,
  getCurrentOIDCParams: h.getCurrentOIDCParams,
  resolveLoginReturnTarget: h.resolveLoginReturnTarget,
}));
vi.mock("@blocks-idp/authentication/hooks/use-return-target", () => ({
  getReturnTargetInputs: () => ({ needsCheck: true }),
  useLoginReturnTarget: h.useLoginReturnTarget,
  useReturnTarget: () => ({ redirectUri: null, applicationOrigin: null }),
}));
vi.mock("@blocks-idp/authentication/pages/login", () => ({
  Signin: ({ mode, ssoError }: { mode: string; ssoError?: string }) => (
    <div data-testid="signin">
      signin mode={mode} error={ssoError ?? "none"}
    </div>
  ),
}));
vi.mock("./oidc-auth-shell", () => ({
  OidcAuthShell: (props: Record<string, unknown>) => {
    h.shellProps = props;
    return <div data-testid="auth-shell">{props.children as React.ReactNode}</div>;
  },
  OidcFooter: ({ footerText }: { footerText: string }) => <span>{footerText}</span>,
  useOidcAuthAnimation: () => null,
}));
vi.mock("./oidc-login-form", () => ({
  OidcLoginForm: (props: { clientId: string; redirectUri: string }) => {
    h.formProps = props;
    return (
      <div data-testid="login-form">
        form client={props.clientId} redirect={props.redirectUri}
      </div>
    );
  },
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  useOidcUiConfig: () => ({
    data: h.oidcUiConfig,
    isLoading: h.uiConfigLoading,
    isSuccess: h.uiConfigLoaded,
    isError: h.uiConfigError != null,
    isFetching: h.uiConfigFetching,
    error: h.uiConfigError,
    refetch: h.refetchUiConfig,
  }),
}));
vi.mock("@blocks-idp/authentication/hooks/use-auth", () => ({
  useGetLoginOptions: (...args: unknown[]) => h.useGetLoginOptions(...args),
}));
vi.mock("@blocks-idp/iam/hooks/use-user", () => ({
  useGetSignUpSetting: (...args: unknown[]) => h.useGetSignUpSetting(...args),
}));

import { OIDCSignin } from "./oidc-signin";
import {
  DEFAULT_OIDC_UI_TEMPLATE_FIXTURE,
  OIDC_UI_TEMPLATE_FIXTURE,
} from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";

const setPath = (pathname: string) => {
  Object.defineProperty(window, "location", {
    configurable: true,
    value: { pathname, origin: "https://iam.example.com", href: "" },
  });
};

const renderAt = (entry: string) =>
  render(
    <MemoryRouter initialEntries={[entry]}>
      <OIDCSignin />
    </MemoryRouter>,
  );

beforeEach(() => {
  vi.clearAllMocks();
  h.context = {};
  h.getCurrentOIDCParams.mockReturnValue(new URLSearchParams());
  h.oidcUiConfig = { captcha: null, template: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE };
  h.uiConfigLoading = false;
  h.uiConfigLoaded = false;
  h.uiConfigError = null;
  h.uiConfigFetching = false;
  h.formProps = null;
  localStorage.clear();
  h.loginOptionsLoading = false;
  h.signUpSettingLoading = false;
  h.useGetLoginOptions.mockImplementation(() => ({ isLoading: h.loginOptionsLoading }));
  h.useGetSignUpSetting.mockImplementation(() => ({ isLoading: h.signUpSettingLoading }));
  h.shellProps = null;
  setPath("/oidc/callback");
});

afterEach(() => {
  vi.restoreAllMocks();
});

describe("OIDCSignin", () => {
  it("falls back to the standard Signin when not in the password flow", () => {
    renderAt("/oidc/callback?error=denied");
    const signin = screen.getByTestId("signin");
    expect(signin).toHaveTextContent("mode=oidc");
    expect(signin).toHaveTextContent("error=denied");
  });

  it("renders the sci-fi shell + login form for the OIDC password flow", () => {
    setPath("/oidc/login");
    h.context = { clientId: "client-1", redirectUri: "https://app/cb" };
    renderAt("/oidc/login?client_id=client-1&redirect_uri=https://app/cb");

    expect(screen.getByTestId("auth-shell")).toBeInTheDocument();
    const form = screen.getByTestId("login-form");
    expect(form).toHaveTextContent("client=client-1");
  });

  it("passes tenant-defined login heading, theme and branding to the shell", () => {
    setPath("/oidc/login");
    h.context = { clientId: "client-1", redirectUri: "https://app/cb" };
    h.oidcUiConfig = {
      captcha: null,
      template: {
        ...OIDC_UI_TEMPLATE_FIXTURE,
        layout: { showAnimationPanel: false },
        branding: {
          logoUrlLight: "https://example.test/logo-light.svg",
          logoUrlDark: "https://example.test/logo-dark.svg",
          brandName: "Acme",
        },
        pages: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages,
          login: { ...OIDC_UI_TEMPLATE_FIXTURE.pages.login, heading: "Welcome to Acme" },
        },
      },
    };
    renderAt("/oidc/login?client_id=client-1&redirect_uri=https://app/cb");
    expect(h.shellProps).toEqual(
      expect.objectContaining({
        showAnimationPanel: false,
        heading: "Welcome to Acme",
        logoUrlLight: "https://example.test/logo-light.svg",
        logoUrlDark: "https://example.test/logo-dark.svg",
        brandName: "Acme",
        theme: OIDC_UI_TEMPLATE_FIXTURE.theme,
      }),
    );
  });

  describe("loading the page's configuration", () => {
    const LOGIN_URL =
      "/oidc/login?client_id=client-1&redirect_uri=https://app/cb&tenant_id=tenant-1";

    beforeEach(() => {
      setPath("/oidc/login");
      h.context = { tenantId: "tenant-1" };
    });

    const expectSkeletonOnly = () => {
      expect(screen.getByTestId("oidc-login-page-skeleton")).toBeInTheDocument();
      expect(screen.getByRole("status")).toHaveTextContent("Loading sign-in options…");
      expect(screen.queryByTestId("auth-shell")).not.toBeInTheDocument();
      expect(screen.queryByTestId("login-form")).not.toBeInTheDocument();
    };

    it("shows the page skeleton while the tenant's template loads", () => {
      h.uiConfigLoading = true;
      renderAt(LOGIN_URL);
      expectSkeletonOnly();
    });

    it("shows the page skeleton while the application's login options load", () => {
      h.loginOptionsLoading = true;
      renderAt(LOGIN_URL);
      expectSkeletonOnly();
    });

    it("shows the page skeleton while the sign-up setting loads", () => {
      h.signUpSettingLoading = true;
      renderAt(LOGIN_URL);
      expectSkeletonOnly();
    });

    it("renders the configured page in one step once all three are in", () => {
      renderAt(LOGIN_URL);
      expect(screen.queryByTestId("oidc-login-page-skeleton")).not.toBeInTheDocument();
      expect(screen.getByTestId("auth-shell")).toBeInTheDocument();
      expect(screen.getByTestId("login-form")).toBeInTheDocument();
    });

    it("asks for the login options and sign-up setting alongside the template, keyed like the form", () => {
      h.uiConfigLoading = true;
      renderAt(LOGIN_URL);
      // Same (tenant, client) as the form's own calls, so the form reads them from the cache.
      expect(h.useGetLoginOptions).toHaveBeenCalledWith("tenant-1", true, "client-1", {
        retryOnMount: false,
      });
      expect(h.useGetSignUpSetting).toHaveBeenCalledWith("tenant-1", {
        enabled: true,
        retryOnMount: false,
      });
    });

    it("shapes the skeleton like this tenant's last-seen layout", () => {
      localStorage.setItem("oidc-login-side-panel:tenant-1", "false");
      h.uiConfigLoading = true;
      const { container } = renderAt(LOGIN_URL);
      expect(container.querySelector("main > div")).toHaveClass("max-w-lg");
    });

    it("uses the default layout for the skeleton on a first visit", () => {
      h.uiConfigLoading = true;
      const { container } = renderAt(LOGIN_URL);
      expect(container.querySelector("main > div")).toHaveClass("md:flex-row");
    });

    it("remembers the tenant's side-panel setting once the template is in", () => {
      h.uiConfigLoaded = true;
      h.oidcUiConfig = {
        captcha: null,
        template: { ...OIDC_UI_TEMPLATE_FIXTURE, layout: { showAnimationPanel: false } },
      };
      renderAt(LOGIN_URL);
      expect(localStorage.getItem("oidc-login-side-panel:tenant-1")).toBe("false");
    });

    it("lets the form start a single provider by itself", () => {
      renderAt(LOGIN_URL);
      expect(h.formProps).toEqual(expect.objectContaining({ autoStartSingleProvider: true }));
    });

    it("does not let it on a return trip that carries a provider code", async () => {
      h.signinBySSO.mockRejectedValue(new Error("expired"));
      renderAt(`${LOGIN_URL}&code=abc&state=xyz`);
      await waitFor(() => expect(h.formProps).not.toBeNull());
      expect(h.formProps).toEqual(expect.objectContaining({ autoStartSingleProvider: false }));
    });

    it("passes the login_hint from the URL to the form (blocks-iam#754, rule 8)", () => {
      renderAt(`${LOGIN_URL}&login_hint=rafi%40selisegroup.com`);
      expect(h.formProps).toEqual(expect.objectContaining({ loginHint: "rafi@selisegroup.com" }));
    });

    it("passes no login_hint when the URL has none (blocks-iam#754)", () => {
      renderAt(LOGIN_URL);
      expect(h.formProps).toEqual(expect.objectContaining({ loginHint: undefined }));
    });

    it("passes no login_hint on a return trip that carries a provider code (blocks-iam#754)", async () => {
      h.signinBySSO.mockRejectedValue(new Error("expired"));
      renderAt(`${LOGIN_URL}&login_hint=rafi%40selisegroup.com&code=abc&state=xyz`);
      await waitFor(() => expect(h.formProps).not.toBeNull());
      expect(h.formProps).toEqual(expect.objectContaining({ loginHint: undefined }));
    });

    it("shows the email step's heading for its view, and the login heading again without one (§4.2)", () => {
      renderAt(LOGIN_URL);
      expect(h.shellProps).toEqual(
        expect.objectContaining({ heading: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE.pages.login.heading }),
      );
      const onHeadingChange = h.formProps!.onHeadingChange as (heading?: string) => void;
      act(() => onHeadingChange("Choose how to sign in"));
      expect(h.shellProps).toEqual(expect.objectContaining({ heading: "Choose how to sign in" }));
      act(() => onHeadingChange(undefined));
      expect(h.shellProps).toEqual(
        expect.objectContaining({ heading: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE.pages.login.heading }),
      );
    });

    it("does not ask for them outside the sign-in form flow", () => {
      setPath("/oidc/callback");
      renderAt("/oidc/callback?error=denied");
      expect(h.useGetLoginOptions).toHaveBeenCalledWith("tenant-1", false, "", {
        retryOnMount: false,
      });
      expect(h.useGetSignUpSetting).toHaveBeenCalledWith("tenant-1", {
        enabled: false,
        retryOnMount: false,
      });
      expect(screen.queryByTestId("oidc-login-page-skeleton")).not.toBeInTheDocument();
    });
  });

  describe("when the page's configuration cannot be loaded", () => {
    const LOGIN_URL =
      "/oidc/login?client_id=client-1&redirect_uri=https://app/cb&tenant_id=WRONG-TENANT";
    const notFound = Object.assign(new Error("HttpError 404"), { status: 404 });
    const serverError = Object.assign(new Error("HttpError 500"), { status: 500 });

    beforeEach(() => {
      setPath("/oidc/login");
      h.context = { clientId: "client-1", redirectUri: "https://app/cb", tenantId: "WRONG-TENANT" };
    });

    it("says the sign-in page was not found when the tenant is unknown (404), instead of loading forever", () => {
      h.uiConfigError = notFound;
      renderAt(LOGIN_URL);

      expect(screen.getByTestId("oidc-login-unavailable")).toHaveTextContent(
        "We couldn't find the organization or application this sign-in link points to.",
      );
      expect(screen.queryByTestId("oidc-login-page-skeleton")).not.toBeInTheDocument();
      // The form never mounts, so nothing re-reads the failed queries.
      expect(screen.queryByTestId("login-form")).not.toBeInTheDocument();
      expect(h.shellProps).toEqual(expect.objectContaining({ heading: "Sign-in page not found" }));
      // A 404 is final: no "Try again", only the way back to the application.
      expect(screen.queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
      expect(screen.getByRole("link", { name: "Back to application" })).toHaveAttribute(
        "href",
        "https://app.example.com",
      );
    });

    it("treats an unknown application (login options 404) the same way", () => {
      h.useGetLoginOptions.mockImplementation(() => ({
        isLoading: false,
        isError: true,
        error: notFound,
        refetch: h.refetchLoginOptions,
      }));
      renderAt(LOGIN_URL);
      expect(h.shellProps).toEqual(expect.objectContaining({ heading: "Sign-in page not found" }));
      // Only an unknown tenant is forgotten; an unknown client says nothing about the tenant.
      expect(h.forgetStoredOidcTenant).not.toHaveBeenCalled();
    });

    it("forgets the remembered tenant once the server says it does not exist", () => {
      h.uiConfigError = notFound;
      renderAt(LOGIN_URL);
      expect(h.forgetStoredOidcTenant).toHaveBeenCalledWith("WRONG-TENANT");
    });

    it("offers to try again after any other failure, and asks again only for what failed", () => {
      h.uiConfigError = serverError;
      renderAt(LOGIN_URL);

      expect(h.shellProps).toEqual(expect.objectContaining({ heading: "Sign-in is unavailable" }));
      expect(h.forgetStoredOidcTenant).not.toHaveBeenCalled();
      act(() => screen.getByRole("button", { name: "Try again" }).click());
      expect(h.refetchUiConfig).toHaveBeenCalledTimes(1);
      expect(h.refetchLoginOptions).not.toHaveBeenCalled();
    });

    it("shows the skeleton while trying again", () => {
      h.uiConfigError = serverError;
      h.uiConfigFetching = true;
      renderAt(LOGIN_URL);
      expect(screen.queryByTestId("oidc-login-unavailable")).not.toBeInTheDocument();
      expect(screen.queryByTestId("login-form")).not.toBeInTheDocument();
    });

    it("still shows the form when only the sign-up setting failed (it just hides the sign-up link)", () => {
      h.useGetSignUpSetting.mockImplementation(() => ({
        isLoading: false,
        isError: true,
        error: notFound,
        refetch: h.refetchSignUpSetting,
      }));
      renderAt(LOGIN_URL);
      expect(screen.getByTestId("login-form")).toBeInTheDocument();
      expect(screen.queryByTestId("oidc-login-unavailable")).not.toBeInTheDocument();
    });
  });

  it("uses url client_id / redirect_uri when the context lacks them", () => {
    setPath("/oidc/login");
    h.context = {};
    renderAt("/oidc/login?client_id=url-client&redirect_uri=https://app/url-cb");

    const form = screen.getByTestId("login-form");
    expect(form).toHaveTextContent("client=url-client");
    expect(form).toHaveTextContent("redirect=https://app/url-cb");
  });

  describe("/oidc/login with no application", () => {
    const renderWithLoginRoute = (entry: string) =>
      render(
        <MemoryRouter initialEntries={[entry]}>
          <Routes>
            <Route path="/oidc/login" element={<OIDCSignin />} />
            <Route path="/login" element={<div data-testid="iam-login" />} />
          </Routes>
        </MemoryRouter>,
      );

    beforeEach(() => setPath("/oidc/login"));

    it("redirects to IAM's own /login instead of the dead-end card", () => {
      renderWithLoginRoute("/oidc/login?brandColor=%23124091");
      expect(screen.getByTestId("iam-login")).toBeInTheDocument();
      expect(screen.queryByTestId("signin")).not.toBeInTheDocument();
    });

    it("stays when the link names a tenant", () => {
      renderWithLoginRoute("/oidc/login?tenant_id=tenant-1");
      expect(screen.queryByTestId("iam-login")).not.toBeInTheDocument();
      expect(screen.getByTestId("signin")).toBeInTheDocument();
    });

    it("stays when the flow context holds a client", () => {
      h.context = { clientId: "client-1" };
      renderWithLoginRoute("/oidc/login");
      expect(screen.queryByTestId("iam-login")).not.toBeInTheDocument();
    });

    it("stays for a device-flow return trip", () => {
      renderWithLoginRoute("/oidc/login?returnUrl=https%3A%2F%2Fiam.example.com%2Fdevice%2Ft");
      expect(screen.queryByTestId("iam-login")).not.toBeInTheDocument();
    });

    it("stays while a social sign-in code is being redeemed", () => {
      h.signinBySSO.mockReturnValue(new Promise(() => {}));
      renderWithLoginRoute("/oidc/login?code=abc&state=xyz");
      expect(screen.queryByTestId("iam-login")).not.toBeInTheDocument();
    });
  });

  it("completes social sign-in and navigates to the permission screen", async () => {
    h.context = { clientId: "client-1", userName: "jane" };
    h.signinBySSO.mockResolvedValue({});
    renderAt("/oidc/callback?code=abc&state=xyz");

    // Loader while activating.
    await waitFor(() =>
      expect(h.signinBySSO).toHaveBeenCalledWith({
        code: "abc",
        state: "xyz",
        clientId: "client-1",
      }),
    );
    expect(h.setAuthenticated).toHaveBeenCalled();
    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith(expect.stringContaining("/oidc/permission?")),
    );
  });

  it("redirects to the MFA check when the SSO response requires MFA", async () => {
    h.context = { clientId: "client-1" };
    h.signinBySSO.mockResolvedValue({
      error: "mfa_enabled",
      mfa_required: true,
      mfa_id: "m1",
      mfa_type: 2,
    });
    renderAt("/oidc/callback?code=abc&state=xyz");

    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith("built:/mfa-check?mfa_id=m1&mfa_type=2"),
    );
    // The session is only marked authenticated once the second factor clears.
    expect(h.setAuthenticated).not.toHaveBeenCalled();
  });

  it("follows the SSO redirect url when the response supplies one", async () => {
    h.context = { clientId: "client-1" };
    h.signinBySSO.mockResolvedValue({ redirect_url: "https://done.example.com" });
    renderAt("/oidc/callback?code=abc&state=xyz");

    await waitFor(() => expect(window.location.href).toBe("https://done.example.com"));
  });

  it("shows an error toast when social sign-in fails", async () => {
    h.context = { clientId: "client-1" };
    h.signinBySSO.mockRejectedValue(new Error("boom"));
    renderAt("/oidc/callback?code=abc&state=xyz");

    await waitFor(() =>
      expect(h.showErrorToast).toHaveBeenCalledWith({
        errors: "Social sign in failed. Please try again.",
      }),
    );
  });
});
