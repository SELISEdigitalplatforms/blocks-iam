import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  linkId: "fedcba9876543210fedcba9876543210",
  tenantId: "tenant-1",
  oidcUiConfig: undefined as unknown,
  setAuthenticated: vi.fn(),
  navigateToSameOrigin: vi.fn(() => true),
  navigateToUrl: vi.fn(() => true),
  sanitizeProviderUrl: vi.fn((url: string) => url),
}));

vi.mock("nuqs", () => ({
  parseAsString: { withDefault: (d: string) => ({ _d: d }) },
  useQueryStates: () => [{ link_id: h.linkId, tenant_id: h.tenantId }],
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

import { SsoAccountLink } from "./sso-account-link";
import { DEFAULT_OIDC_UI_TEMPLATE_FIXTURE } from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";
import { OIDC_DEVICE_RETURN_URL_STORAGE_KEY } from "@blocks-idp/authentication/utils/oidc-utils";

const BASE = `/api/oidc/account-links/${"fedcba9876543210fedcba9876543210"}`;

type Answer = { status: number; body?: unknown };
type Call = { url: string; method: string; headers: Record<string, string>; credentials?: string; body?: unknown };

const DETAILS = {
  provider: "microsoft",
  email: "jane@acme.com",
  has_password: true,
  step: "proof",
  mfa_type: null,
  code_sent: false,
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
  h.linkId = "fedcba9876543210fedcba9876543210";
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

const renderLoaded = async (heading = "This email already has an account") => {
  render(<SsoAccountLink />);
  await screen.findByRole("heading", { name: heading });
};

const posted = (path: string) => calls.find((c) => c.method === "POST" && c.url === `${BASE}${path}`);

describe("SsoAccountLink", () => {
  it("shows the account to prove, the password, and the ways out", async () => {
    await renderLoaded();

    expect(screen.getByTestId("sso-account-link-provider-chip")).toHaveTextContent("Microsoft · jane@acme.com");
    expect(
      screen.getByText("To use Microsoft sign-in with it, first confirm it's you. You only need to do this once."),
    ).toBeInTheDocument();
    expect(screen.getByLabelText("Password for jane@acme.com")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Confirm and connect/ })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Email me a code instead" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Use a different Microsoft account" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Back to log in/ })).toBeInTheDocument();
  });

  it("asks for the details in the sign-in's tenant, with this browser's cookies", async () => {
    await renderLoaded();

    expect(calls[0]).toMatchObject({
      url: BASE,
      method: "GET",
      credentials: "same-origin",
      headers: expect.objectContaining({ "X-Blocks-Key": "tenant-1" }),
    });
  });

  it("connects with the password and returns to the application", async () => {
    answers[`POST ${BASE}/password`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Password for jane@acme.com"), { target: { value: "s3cret" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalledWith("https://app.test/cb?code=abc"));
    expect(posted("/password")?.body).toEqual({ password: "s3cret" });
    expect(h.setAuthenticated).toHaveBeenCalled();
  });

  it("shows a wrong password next to the field and stays", async () => {
    answers[`POST ${BASE}/password`] = { status: 401, body: { error: "invalid_credentials", error_description: "x" } };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Password for jane@acme.com"), { target: { value: "nope" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    expect(await screen.findByText("The password is not correct.")).toBeInTheDocument();
    expect(h.navigateToUrl).not.toHaveBeenCalled();
    expect(h.setAuthenticated).not.toHaveBeenCalled();
  });

  it("asks for the account's second factor after the password, then connects", async () => {
    answers[`POST ${BASE}/password`] = { status: 200, body: { status: "mfa_required", mfa_type: "TOTP" } };
    answers[`POST ${BASE}/mfa`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Password for jane@acme.com"), { target: { value: "s3cret" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    await screen.findByRole("heading", { name: "One more step" });
    expect(screen.getByText("Enter the code from your authenticator app.")).toBeInTheDocument();
    expect(h.setAuthenticated).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Code"), { target: { value: "123456" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalledWith("https://app.test/cb?code=abc"));
    expect(posted("/mfa")?.body).toEqual({ code: "123456" });
  });

  it("sends an email code and connects with it", async () => {
    answers[`POST ${BASE}/code`] = { status: 200, body: { sent: true } };
    answers[`POST ${BASE}/code/verify`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Email me a code instead" }));
    expect(screen.getByText("We'll send a code to jane@acme.com.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Email me a code" }));

    expect(await screen.findByText("We sent a code to jane@acme.com.")).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Code"), { target: { value: " 246810 " } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalledWith("https://app.test/cb?code=abc"));
    expect(posted("/code/verify")?.body).toEqual({ code: "246810" });
  });

  it("offers only the email code to an account without a password", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, has_password: false } };
    await renderLoaded();

    expect(screen.queryByLabelText("Password for jane@acme.com")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Email me a code" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Use your password instead" })).not.toBeInTheDocument();
  });

  it("says how long to wait when a new code is asked for too soon", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, code_sent: true } };
    answers[`POST ${BASE}/code`] = { status: 429, body: { error: "resend_too_soon", retry_after_seconds: 42 } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Email me a code instead" }));
    fireEvent.click(screen.getByRole("button", { name: "Send a new code" }));

    expect(await screen.findByText("Wait 42 seconds before sending another code.")).toBeInTheDocument();
  });

  it("shows a wrong code next to the field", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, code_sent: true } };
    answers[`POST ${BASE}/code/verify`] = { status: 401, body: { error: "invalid_code" } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Email me a code instead" }));
    fireEvent.change(screen.getByLabelText("Code"), { target: { value: "000000" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    expect(await screen.findByText("The code is not correct.")).toBeInTheDocument();
    expect(h.setAuthenticated).not.toHaveBeenCalled();
  });

  it("sends an ended or foreign link to the error page", async () => {
    answers[`GET ${BASE}`] = { status: 403, body: { error: "account_link_invalid", error_description: "Other browser." } };

    render(<SsoAccountLink />);

    await waitFor(() =>
      expect(h.navigateToSameOrigin).toHaveBeenCalledWith(
        "/oidc/error?error=account_link_invalid&error_description=Other%20browser.&tenant_id=tenant-1",
      ),
    );
  });

  it("sends a Microsoft identity linked elsewhere to the error page", async () => {
    answers[`POST ${BASE}/password`] = {
      status: 409,
      body: { error: "identity_linked_to_another_account", error_description: "Already connected." },
    };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Password for jane@acme.com"), { target: { value: "s3cret" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    await waitFor(() =>
      expect(h.navigateToSameOrigin).toHaveBeenCalledWith(
        "/oidc/error?error=identity_linked_to_another_account&error_description=Already%20connected.&tenant_id=tenant-1",
      ),
    );
  });

  it("restarts Microsoft with its account chooser", async () => {
    answers[`POST ${BASE}/switch-account`] = {
      status: 200,
      body: { authorizationUrl: "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?prompt=select_account" },
    };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Use a different Microsoft account" }));

    await waitFor(() =>
      expect(h.sanitizeProviderUrl).toHaveBeenCalledWith(
        "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?prompt=select_account",
      ),
    );
  });

  it("goes back to log in after dropping the link", async () => {
    answers[`DELETE ${BASE}`] = { status: 204 };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: /Back to log in/ }));

    await waitFor(() => expect(h.navigateToSameOrigin).toHaveBeenCalledWith(DETAILS.login_url));
    expect(calls.some((c) => c.method === "DELETE")).toBe(true);
  });

  it("finishes a device-flow sign-in on the device page", async () => {
    sessionStorage.setItem(OIDC_DEVICE_RETURN_URL_STORAGE_KEY, "/device?user_code=ABCD");
    answers[`POST ${BASE}/password`] = { status: 200, body: { success: true } };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Password for jane@acme.com"), { target: { value: "s3cret" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    await waitFor(() => expect(h.navigateToSameOrigin).toHaveBeenCalledWith("/device?user_code=ABCD"));
  });

  it("hands a native-app redirect to the app hand-off", async () => {
    answers[`POST ${BASE}/password`] = { status: 200, body: { redirect_uri: "com.acme.app://callback?code=abc" } };
    await renderLoaded();

    fireEvent.change(screen.getByLabelText("Password for jane@acme.com"), { target: { value: "s3cret" } });
    fireEvent.click(screen.getByRole("button", { name: /Confirm and connect/ }));

    expect(await screen.findByTestId("app-handoff")).toHaveTextContent("com.acme.app://callback?code=abc");
  });
});
