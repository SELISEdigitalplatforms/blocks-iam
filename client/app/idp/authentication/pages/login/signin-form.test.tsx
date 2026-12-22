import { render, screen, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router";
import { useI18nStore } from "@seliseblocks/genesis-os/i18n";
import { useAppSettingsStore } from "@seliseblocks/genesis-os/store";

const h = vi.hoisted(() => ({
  navigate: vi.fn(),
  setAuthenticated: vi.fn(),
  setTokens: vi.fn(),
  mutateAsync: vi.fn(),
  isPending: false,
  resetCaptcha: vi.fn(),
  showError: vi.fn(),
  captchaCode: "",
  useCaptcha: vi.fn(),
  uiConfig: vi.fn(),
}));

type UiCaptcha = { key: string; provider: string; generator: string } | null;

/** What useOidcUiConfig returns for a config captcha (the hook's own rule is tested beside it). */
const uiConfigFor = (captcha: UiCaptcha) => {
  const provider = captcha?.provider.toLowerCase();
  const usable = !!captcha?.key && (provider === "recaptcha" || provider === "hcaptcha");
  const type = provider === "hcaptcha" ? "hCaptcha" : "reCaptcha-v2-checkbox";
  return {
    data: { captcha, template: null },
    captchaEnabled: captcha != null,
    usableCaptcha: usable ? { siteKey: captcha!.key, type } : null,
    captchaType: type,
  };
};

vi.mock("react-router", async (importOriginal) => {
  const actual = await importOriginal<typeof import("react-router")>();
  return { ...actual, useNavigate: () => h.navigate };
});
vi.mock("@/lib/runtime-env", () => ({ getRuntimeEnv: () => "site-key" }));
vi.mock("@blocks-idp/authentication/hooks/use-auth", () => ({
  useSigninByEmail: () => ({ isPending: h.isPending, mutateAsync: h.mutateAsync }),
}));
vi.mock("@seliseblocks/genesis-os", () => ({
  useAuthStore: () => ({ setAuthenticated: h.setAuthenticated, setTokens: h.setTokens }),
}));
vi.mock("@/hooks/use-toast", () => ({ showErrorToast: (a: unknown) => h.showError(a) }));
vi.mock("@blocks-idp/captcha/hooks/use-captcha", () => ({
  useCaptcha: (args: unknown) => {
    h.useCaptcha(args);
    return { captcha: {}, code: h.captchaCode, reset: h.resetCaptcha };
  },
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  useOidcUiConfig: (...args: unknown[]) => h.uiConfig(...args),
}));
vi.mock("@/components/captcha", () => ({ Captcha: () => <div data-testid="captcha" /> }));
vi.mock("@blocks-idp/authentication/utils/oidc-utils", () => ({
  buildOIDCNavigationUrl: (p: string) => `/oidc${p}`,
  getCurrentOIDCParams: () => new URLSearchParams(),
}));

import { SigninForm } from "./signin-form";

const renderForm = (props = {}) =>
  render(
    <MemoryRouter>
      <SigninForm {...props} />
    </MemoryRouter>,
  );

const fillCredentials = () => {
  fireEvent.input(screen.getByPlaceholderText("Enter your email"), {
    target: { value: "user@example.com" },
  });
  fireEvent.input(screen.getByPlaceholderText("Enter your password"), {
    target: { value: "secret" },
  });
};

beforeEach(() => {
  vi.clearAllMocks();
  h.isPending = false;
  h.captchaCode = "";
  h.uiConfig.mockReturnValue(uiConfigFor(null));
});

describe("SigninForm", () => {
  it("renders the email, password fields and forgot-password link", () => {
    renderForm();
    expect(screen.getByPlaceholderText("Enter your email")).toBeInTheDocument();
    expect(screen.getByText("Forgot password?")).toBeInTheDocument();
  });

  it("signs in and navigates to the profile page on success", async () => {
    h.mutateAsync.mockResolvedValue({ mfa_required: false });
    renderForm();
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() =>
      expect(h.mutateAsync).toHaveBeenCalledWith(
        expect.objectContaining({ username: "user@example.com", password: "secret" }),
      ),
    );
    await waitFor(() => expect(h.setAuthenticated).toHaveBeenCalled());
    await waitFor(() => expect(h.navigate).toHaveBeenCalledWith("/app/profile"));
  });

  // The challenge is a 200 carrying `error: "mfa_enabled"`, so it resolves rather
  // than throwing. Previously this asserted `enable_mfa`/`mfaId`/`mfaType`, keys the
  // server never emitted -- the branch could not fire against a real response.
  it("redirects to the mfa-check page when mfa is required", async () => {
    h.mutateAsync.mockResolvedValue({
      error: "mfa_enabled",
      error_description: "Mfa code required",
      mfa_required: true,
      mfa_id: "m1",
      mfa_type: 1,
    });
    renderForm();
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() => expect(h.navigate).toHaveBeenCalledWith("/mfa-check?mfa_id=m1&mfa_type=1"));
    expect(h.setAuthenticated).not.toHaveBeenCalled();
  });

  it("url-encodes the mfa_id it carries into the mfa-check url", async () => {
    h.mutateAsync.mockResolvedValue({
      error: "mfa_enabled",
      mfa_required: true,
      mfa_id: "m/1 +2",
      mfa_type: 2,
    });
    renderForm();
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith("/mfa-check?mfa_id=m%2F1%20%2B2&mfa_type=2"),
    );
  });

  it("shows an error toast when signin fails", async () => {
    h.mutateAsync.mockRejectedValue({
      errors: { error: "invalid_grant", error_description: "Bad login" },
    });
    renderForm();
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() => expect(h.showError).toHaveBeenCalledWith({ errors: "Bad login" }));
  });

  describe("disabled organization", () => {
    const ORGANIZATION_DISABLED_MESSAGE =
      "Your organization is disabled. Please contact your administrator or support.";

    it("shows the message in the error toast for organization_disabled", async () => {
      h.mutateAsync.mockRejectedValue({
        errors: { error: "organization_disabled", error_description: "Server text" },
      });
      renderForm();
      fillCredentials();
      fireEvent.click(screen.getByRole("button", { name: "Log in" }));
      await waitFor(() =>
        expect(h.showError).toHaveBeenCalledWith({ errors: ORGANIZATION_DISABLED_MESSAGE }),
      );
      expect(h.navigate).not.toHaveBeenCalled();
    });

    it("stays on the form when the sign-in succeeds with org_status disabled", async () => {
      h.mutateAsync.mockResolvedValue({ mfa_required: false, org_status: "disabled" });
      renderForm();
      fillCredentials();
      fireEvent.click(screen.getByRole("button", { name: "Log in" }));
      await waitFor(() =>
        expect(h.showError).toHaveBeenCalledWith({ errors: ORGANIZATION_DISABLED_MESSAGE }),
      );
      expect(h.navigate).not.toHaveBeenCalled();
      expect(h.setAuthenticated).not.toHaveBeenCalled();
    });

    it("still continues an oidc sign-in that succeeds with org_status disabled", async () => {
      h.mutateAsync.mockResolvedValue({ mfa_required: false, org_status: "disabled" });
      renderForm({ mode: "oidc", oidcContext: { clientId: "c1" } });
      fillCredentials();
      fireEvent.click(screen.getByRole("button", { name: "Log in" }));
      await waitFor(() =>
        expect(h.navigate).toHaveBeenCalledWith(expect.stringContaining("/oidc/permission?")),
      );
      expect(h.showError).not.toHaveBeenCalled();
    });
  });

  it("navigates to the oidc permission page on success in oidc mode", async () => {
    h.mutateAsync.mockResolvedValue({ mfa_required: false });
    renderForm({ mode: "oidc", oidcContext: { clientId: "c1", scope: "openid" } });
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() => expect(h.setAuthenticated).toHaveBeenCalled());
    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith(expect.stringContaining("/oidc/permission?")),
    );
  });

  it("redirects to the oidc mfa-check page in oidc mode", async () => {
    h.mutateAsync.mockResolvedValue({
      error: "mfa_enabled",
      mfa_required: true,
      mfa_id: "m2",
      mfa_type: 2,
    });
    renderForm({ mode: "oidc", oidcContext: { clientId: "c1" } });
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith(
        expect.stringContaining("/oidc/mfa-check?mfa_id=m2&mfa_type=2"),
      ),
    );
  });

  it("shows the captcha when the server requires it", async () => {
    h.mutateAsync.mockRejectedValue({
      errors: {
        error: "captcha_enabled",
        captcha_site_key: "sk-1",
        error_description: "Captcha needed",
      },
    });
    renderForm();
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() => expect(h.resetCaptcha).toHaveBeenCalled());
    await waitFor(() => expect(screen.getByTestId("captcha")).toBeInTheDocument());
  });

  it("shows a generic error toast for a non-structured failure", async () => {
    h.mutateAsync.mockRejectedValue("kaput");
    renderForm();
    fillCredentials();
    fireEvent.click(screen.getByRole("button", { name: "Log in" }));
    await waitFor(() =>
      expect(h.showError).toHaveBeenCalledWith({ errors: "Something went wrong" }),
    );
  });
});

describe("SigninForm captcha before the first submit (SPEC36 H12, C15, C16)", () => {
  const loginButton = () => screen.getByRole("button", { name: "Log in" });

  it.each([
    ["recaptcha", "reCaptcha-v2-checkbox"],
    ["hCaptcha", "hCaptcha"],
  ])(
    "a usable %s config shows its widget before any submit, with Log in disabled",
    (provider, type) => {
      h.uiConfig.mockReturnValue(uiConfigFor({ key: "cfg-key", provider, generator: "" }));

      renderForm();

      expect(screen.getByTestId("captcha")).toBeInTheDocument();
      expect(loginButton()).toBeDisabled();
      expect(h.useCaptcha).toHaveBeenLastCalledWith({ siteKey: "cfg-key", type });
      expect(h.mutateAsync).not.toHaveBeenCalled();
    },
  );

  it("sends the solved code with the first attempt", async () => {
    h.uiConfig.mockReturnValue(
      uiConfigFor({ key: "cfg-key", provider: "recaptcha", generator: "" }),
    );
    h.captchaCode = "solved-token";
    h.mutateAsync.mockResolvedValue({});

    renderForm();
    fillCredentials();
    expect(loginButton()).toBeEnabled();
    fireEvent.click(loginButton());

    await waitFor(() => expect(h.mutateAsync).toHaveBeenCalledTimes(1));
    expect(h.mutateAsync.mock.calls[0][0]).toMatchObject({ captchaCode: "solved-token" });
  });

  it.each([
    ["an unknown provider", { key: "cfg-key", provider: "bcaptcha", generator: "" }],
    ["an empty key", { key: "", provider: "recaptcha", generator: "" }],
    ["no captcha", null],
  ])("%s: no widget, and the submit carries no code", async (_name, captcha) => {
    h.uiConfig.mockReturnValue(uiConfigFor(captcha as UiCaptcha));
    h.captchaCode = "stale";
    h.mutateAsync.mockResolvedValue({});

    renderForm();
    expect(screen.queryByTestId("captcha")).not.toBeInTheDocument();
    fillCredentials();
    fireEvent.click(loginButton());

    await waitFor(() => expect(h.mutateAsync).toHaveBeenCalledTimes(1));
    expect(h.mutateAsync.mock.calls[0][0]).not.toHaveProperty("captchaCode");
  });

  it("falls back to the server's site key when it asks for a captcha the page did not show", async () => {
    h.mutateAsync.mockRejectedValue({
      errors: { error: "captcha_enabled", captcha_site_key: "server-key", error_description: "x" },
    });

    renderForm();
    fillCredentials();
    fireEvent.click(loginButton());

    await waitFor(() => expect(screen.getByTestId("captcha")).toBeInTheDocument());
    expect(h.useCaptcha).toHaveBeenLastCalledWith({
      siteKey: "server-key",
      type: "reCaptcha-v2-checkbox",
    });
    expect(loginButton()).toBeDisabled();
  });

  it.each(["default", "oidc"] as const)(
    "%s mode reads the config for the tenant it signs in to (no override)",
    (mode) => {
      renderForm({ mode });
      expect(h.uiConfig).toHaveBeenCalledWith();
    },
  );
});

describe("SigninForm language", () => {
  afterEach(() => {
    useAppSettingsStore.getState().setSettings({ language: "en" });
  });

  it("shows the remote text for another language", () => {
    useI18nStore.getState().setRemote("xx", "iam.login", {
      "SIGNIN_FORM.EMAIL_PLACEHOLDER": "[xx] Enter your email",
      "SIGNIN_FORM.FORGOT_PASSWORD": "[xx] Forgot password?",
    });
    useAppSettingsStore.getState().setSettings({ language: "xx" });
    renderForm();
    expect(screen.getByPlaceholderText("[xx] Enter your email")).toBeInTheDocument();
    expect(screen.getByText("[xx] Forgot password?")).toBeInTheDocument();
  });
});
