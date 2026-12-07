import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  confirmationId: "0123456789abcdef0123456789abcdef",
  tenantId: "tenant-1",
  oidcUiConfig: undefined as unknown,
  setAuthenticated: vi.fn(),
  navigateToSameOrigin: vi.fn(() => true),
  navigateToUrl: vi.fn(() => true),
  sanitizeProviderUrl: vi.fn((url: string) => url),
}));

vi.mock("nuqs", () => ({
  parseAsString: { withDefault: (d: string) => ({ _d: d }) },
  useQueryStates: () => [{ confirmation_id: h.confirmationId, tenant_id: h.tenantId }],
}));
vi.mock("../oidc/sci-fi-background-oidc", () => ({
  SciFiBackgroundOidc: () => <div data-testid="scifi-bg" />,
}));
vi.mock("../oidc/oidc-app-handoff", () => ({
  OidcAppHandoff: ({ url }: { url: string }) => <div data-testid="app-handoff">{url}</div>,
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  useOidcUiConfig: () => ({ data: h.oidcUiConfig }),
}));
vi.mock("@blocks-idp/authentication/utils/sanitize-provider-url.util", () => ({
  sanitizeProviderUrl: h.sanitizeProviderUrl,
}));
vi.mock("@seliseblocks/genesis-os", async (importOriginal) => ({
  ...(await importOriginal<Record<string, unknown>>()),
  useAuthStore: () => ({ setAuthenticated: h.setAuthenticated }),
}));
vi.mock("@/lib/utils", async (importOriginal) => ({
  ...(await importOriginal<Record<string, unknown>>()),
  navigateToSameOrigin: h.navigateToSameOrigin,
  navigateToUrl: h.navigateToUrl,
}));

import { SsoSignupConfirmation } from "./sso-signup-confirmation";
import { DEFAULT_OIDC_UI_TEMPLATE_FIXTURE } from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";
import { OIDC_DEVICE_RETURN_URL_STORAGE_KEY } from "@blocks-idp/authentication/utils/oidc-utils";

const BASE = `/api/oidc/signup-confirmations/${"0123456789abcdef0123456789abcdef"}`;

type Answer = { status: number; body?: unknown };
type Call = { url: string; method: string; headers: Record<string, string>; credentials?: string; body?: unknown };

const DETAILS = {
  provider: "google",
  email: "jane.doe@gmail.com",
  display_name: "Jane Doe",
  asks_organization_name: false,
  suggested_organization_name: null,
  login_url: "/oidc/login?client_id=os-client&tenant_id=tenant-1",
};

let answers: Record<string, Answer>;
let calls: Call[];

const jsonResponse = ({ status, body }: Answer) =>
  ({
    ok: status >= 200 && status < 300,
    status,
    headers: { get: () => (body === undefined ? null : "application/json") },
    json: async () => body,
  }) as unknown as Response;

beforeEach(() => {
  vi.clearAllMocks();
  h.confirmationId = "0123456789abcdef0123456789abcdef";
  h.tenantId = "tenant-1";
  h.oidcUiConfig = { captcha: null, template: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE };
  h.navigateToSameOrigin.mockReturnValue(true);
  h.navigateToUrl.mockReturnValue(true);
  sessionStorage.clear();
  calls = [];
  answers = { [`GET ${BASE}`]: { status: 200, body: DETAILS } };
  globalThis.fetch = vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
    const method = init?.method ?? "GET";
    calls.push({
      url: String(url),
      method,
      headers: init?.headers as Record<string, string>,
      credentials: init?.credentials,
      body: init?.body ? JSON.parse(String(init.body)) : undefined,
    });
    return jsonResponse(answers[`${method} ${String(url)}`] ?? { status: 500, body: { error: "unexpected" } });
  }) as unknown as typeof fetch;
});

afterEach(() => {
  sessionStorage.clear();
});

const renderLoaded = async () => {
  render(<SsoSignupConfirmation />);
  await screen.findByRole("heading", { name: "No account for this email yet" });
};

describe("SsoSignupConfirmation", () => {
  it("shows who signed in and the three ways out, with nothing created yet", async () => {
    await renderLoaded();

    expect(screen.getByTestId("sso-signup-provider-chip")).toHaveTextContent("Google · jane.doe@gmail.com");
    expect(
      screen.getByText(
        "You signed in with Google as jane.doe@gmail.com, but there's no account for it yet. Nothing has been created.",
      ),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Create account/ })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Use a different Google account" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Back to log in/ })).toBeInTheDocument();
    expect(screen.queryByLabelText("Organization name")).not.toBeInTheDocument();
  });

  it("asks the server for the details in the sign-in's tenant, with this browser's cookies", async () => {
    await renderLoaded();

    expect(calls[0]).toMatchObject({
      url: BASE,
      method: "GET",
      credentials: "same-origin",
      headers: expect.objectContaining({ "X-Blocks-Key": "tenant-1" }),
    });
  });

  it("creates the account and returns to the application", async () => {
    answers[`POST ${BASE}/confirm`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalledWith("https://app.test/cb?code=abc"));
    expect(calls.find((c) => c.method === "POST")?.body).toEqual({ organization_name: null });
    expect(h.setAuthenticated).toHaveBeenCalled();
  });

  it("moves on to the account-link page when an account for the email appeared meanwhile", async () => {
    answers[`POST ${BASE}/confirm`] = {
      status: 200,
      body: { status: "account_link_required", redirect_uri: "/oidc/account-link?link_id=l1&tenant_id=tenant-1" },
    };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    await waitFor(() =>
      expect(h.navigateToSameOrigin).toHaveBeenCalledWith("/oidc/account-link?link_id=l1&tenant_id=tenant-1"),
    );
    expect(h.setAuthenticated).not.toHaveBeenCalled();
    expect(h.navigateToUrl).not.toHaveBeenCalled();
  });

  it("asks the organization name when one is created, and sends the trimmed name", async () => {
    answers[`GET ${BASE}`] = {
      status: 200,
      body: { ...DETAILS, asks_organization_name: true, suggested_organization_name: "Jane Doe Organization" },
    };
    answers[`POST ${BASE}/confirm`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    const input = screen.getByLabelText("Organization name");
    expect(input).toHaveAttribute("placeholder", "Jane Doe Organization");
    expect(screen.getByText('Your team will see this name. Leave it blank to use "Jane Doe Organization".')).toBeInTheDocument();

    fireEvent.change(input, { target: { value: "  Acme Labs " } });
    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalled());
    expect(calls.find((c) => c.method === "POST")?.body).toEqual({ organization_name: "Acme Labs" });
  });

  it("shows a taken organization name next to the field and stays", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, asks_organization_name: true } };
    answers[`POST ${BASE}/confirm`] = {
      status: 409,
      body: { error: "organization_name_taken", error_description: "taken" },
    };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Organization name"), { target: { value: "Taken Inc" } });
    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    expect(
      await screen.findByText("An organization with this name already exists. Choose another name."),
    ).toBeInTheDocument();
    expect(h.navigateToUrl).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: /Create account/ })).toBeEnabled();
  });

  it("shows any other refusal and keeps the way back", async () => {
    answers[`POST ${BASE}/confirm`] = {
      status: 403,
      body: { error: "signup_disabled", error_description: "Signing up with SSO is turned off." },
    };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Signing up with SSO is turned off.");
    expect(screen.getByRole("button", { name: /Back to log in/ })).toBeEnabled();
  });

  it("hands a native-app redirect to the app hand-off", async () => {
    answers[`POST ${BASE}/confirm`] = { status: 200, body: { redirect_uri: "com.acme.app://callback?code=abc" } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    expect(await screen.findByTestId("app-handoff")).toHaveTextContent("com.acme.app://callback?code=abc");
    expect(h.navigateToUrl).not.toHaveBeenCalled();
  });

  it("returns a device-flow sign-in to its device page", async () => {
    sessionStorage.setItem(OIDC_DEVICE_RETURN_URL_STORAGE_KEY, "/device/tenant-1?user_code=ABCD");
    answers[`POST ${BASE}/confirm`] = { status: 200, body: { success: true } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    await waitFor(() => expect(h.navigateToSameOrigin).toHaveBeenCalledWith("/device/tenant-1?user_code=ABCD"));
    expect(sessionStorage.getItem(OIDC_DEVICE_RETURN_URL_STORAGE_KEY)).toBeNull();
  });

  it("restarts the provider for a different account", async () => {
    answers[`POST ${BASE}/switch-account`] = {
      status: 200,
      body: { authorizationUrl: "https://accounts.google.com/o/oauth2/v2/auth?prompt=select_account" },
    };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Use a different Google account" }));

    await waitFor(() =>
      expect(h.sanitizeProviderUrl).toHaveBeenCalledWith(
        "https://accounts.google.com/o/oauth2/v2/auth?prompt=select_account",
      ),
    );
  });

  it("drops the pause and goes back to the log in page of the same request", async () => {
    answers[`DELETE ${BASE}`] = { status: 204 };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Back to log in/ }));

    await waitFor(() => expect(h.navigateToSameOrigin).toHaveBeenCalledWith(DETAILS.login_url));
    expect(calls.some((c) => c.method === "DELETE" && c.url === BASE)).toBe(true);
  });

  it("sends an expired or foreign pause to the error page", async () => {
    answers[`GET ${BASE}`] = {
      status: 400,
      body: { error: "signup_confirmation_expired", error_description: "This sign-up has expired." },
    };

    render(<SsoSignupConfirmation />);

    await waitFor(() =>
      expect(h.navigateToSameOrigin).toHaveBeenCalledWith(
        "/oidc/error?error=signup_confirmation_expired" +
          `&error_description=${encodeURIComponent("This sign-up has expired.")}` +
          "&tenant_id=tenant-1",
      ),
    );
  });

  it("treats a link without a confirmation as expired, without asking the server", async () => {
    h.confirmationId = "";

    render(<SsoSignupConfirmation />);

    await waitFor(() => expect(h.navigateToSameOrigin).toHaveBeenCalled());
    expect(String(h.navigateToSameOrigin.mock.calls[0][0])).toContain("/oidc/error?error=signup_confirmation_expired");
    expect(calls).toHaveLength(0);
  });

  it("sends a pause that expired while the page was open to the error page", async () => {
    answers[`POST ${BASE}/confirm`] = { status: 400, body: { error: "signup_confirmation_expired" } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Create account/ }));

    await waitFor(() =>
      expect(String(h.navigateToSameOrigin.mock.calls.at(-1)?.[0])).toContain("/oidc/error?error=signup_confirmation_expired"),
    );
  });
});
