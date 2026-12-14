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

const renderLoaded = async (heading = "Confirm it's you") => {
  render(<SsoAccountLink />);
  await screen.findByRole("heading", { name: heading });
};

const posted = (path: string) => calls.find((c) => c.method === "POST" && c.url === `${BASE}${path}`);

/** The page opened after a code was already sent (a reload, or the code step was reached earlier). */
const withSentCode = () => {
  answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, code_sent: true } };
};

const submitCode = (value = "246810") => {
  fireEvent.change(screen.getByLabelText("Code"), { target: { value } });
  fireEvent.click(screen.getByRole("button", { name: "Confirm" }));
};

describe("SsoAccountLink", () => {
  it("shows the account to prove, the email code as the way to prove it, and the ways out", async () => {
    await renderLoaded();

    expect(screen.getByTestId("sso-account-link-provider-chip")).toHaveTextContent("Microsoft · jane@acme.com");
    expect(
      screen.getByText("Confirm once that the account is yours, and next time Microsoft sign-in will take you straight in."),
    ).toBeInTheDocument();
    expect(screen.getByText("We'll send a code to jane@acme.com.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Email me a code" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Use a different Microsoft account" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Back to log in/ })).toBeInTheDocument();
  });

  it("says the code replaces the connection when the account is connected to a different Microsoft account", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, replaces_connection: true } };
    await renderLoaded();

    expect(
      screen.getByText(
        "This account is connected to a different Microsoft account. Confirm it's you to use this one instead; the other Microsoft account will be disconnected.",
      ),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Email me a code" })).toBeInTheDocument();
  });

  it("never asks for a password, even when an older server says the account has one", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, has_password: true } };
    await renderLoaded();

    expect(screen.queryByLabelText(/password/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /password/i })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Email me a code" })).toBeInTheDocument();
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

  it("sends an email code, says how long it lasts, and connects with it", async () => {
    answers[`POST ${BASE}/code`] = { status: 200, body: { sent: true } };
    answers[`POST ${BASE}/code/verify`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Email me a code" }));

    expect(await screen.findByText("We sent a code to jane@acme.com. It's valid for 5 minutes.")).toBeInTheDocument();
    // A server that does not say how long to wait: the page waits the agreed 30 seconds.
    expect(screen.getByRole("button", { name: "Send a new code in 0:30" })).toBeDisabled();
    submitCode(" 246810 ");

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalledWith("https://app.test/cb?code=abc"));
    expect(posted("/code/verify")?.body).toEqual({ code: "246810" });
    expect(h.setAuthenticated).toHaveBeenCalled();
  });

  it("counts down the server's wait before a new code can be sent", async () => {
    // The server says 30; a 2-second answer keeps the test short and shows the server's number wins.
    answers[`POST ${BASE}/code`] = { status: 200, body: { sent: true, resend_after_seconds: 2 } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Email me a code" }));

    expect(await screen.findByRole("button", { name: "Send a new code in 0:02" })).toBeDisabled();
    expect(await screen.findByRole("button", { name: "Send a new code in 0:01" }, { timeout: 2000 })).toBeDisabled();
    expect(await screen.findByRole("button", { name: "Send a new code" }, { timeout: 2000 })).toBeEnabled();
    expect(calls.filter((c) => c.method === "POST" && c.url === `${BASE}/code`)).toHaveLength(1);
  });

  it("says a new code replaces the earlier one, without promising it 5 more minutes", async () => {
    answers[`POST ${BASE}/code`] = { status: 200, body: { sent: true, resend_after_seconds: 1 } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Email me a code" }));
    await screen.findByText("We sent a code to jane@acme.com. It's valid for 5 minutes.");
    fireEvent.click(await screen.findByRole("button", { name: "Send a new code" }, { timeout: 2500 }));

    expect(
      await screen.findByText("We sent a new code to jane@acme.com. The earlier code no longer works."),
    ).toBeInTheDocument();
    expect(screen.queryByText(/valid for 5 minutes/)).not.toBeInTheDocument();
  });

  it("treats a code asked for after a reload as a new code too", async () => {
    withSentCode();
    answers[`POST ${BASE}/code`] = { status: 200, body: { sent: true } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Send a new code" }));

    expect(
      await screen.findByText("We sent a new code to jane@acme.com. The earlier code no longer works."),
    ).toBeInTheDocument();
  });

  it("asks for the account's second factor after the code, then connects", async () => {
    withSentCode();
    answers[`POST ${BASE}/code/verify`] = { status: 200, body: { status: "mfa_required", mfa_type: "TOTP" } };
    answers[`POST ${BASE}/mfa`] = { status: 200, body: { redirect_uri: "https://app.test/cb?code=abc" } };
    await renderLoaded();

    submitCode();

    await screen.findByRole("heading", { name: "One more step" });
    expect(screen.getByText("Enter the code from your authenticator app.")).toBeInTheDocument();
    expect(h.setAuthenticated).not.toHaveBeenCalled();

    submitCode("123456");

    await waitFor(() => expect(h.navigateToUrl).toHaveBeenCalledWith("https://app.test/cb?code=abc"));
    expect(posted("/mfa")?.body).toEqual({ code: "123456" });
  });

  it("keeps counting down after a reload, from what the server says is left", async () => {
    answers[`GET ${BASE}`] = { status: 200, body: { ...DETAILS, code_sent: true, resend_after_seconds: 12 } };
    await renderLoaded();

    expect(screen.getByRole("button", { name: "Send a new code in 0:12" })).toBeDisabled();
  });

  it("counts down what is left when the server still says too soon", async () => {
    withSentCode();
    answers[`POST ${BASE}/code`] = { status: 429, body: { error: "resend_too_soon", retry_after_seconds: 12 } };
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Send a new code" }));

    expect(await screen.findByRole("button", { name: "Send a new code in 0:12" })).toBeDisabled();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("shows a wrong code next to the field", async () => {
    withSentCode();
    answers[`POST ${BASE}/code/verify`] = { status: 401, body: { error: "invalid_code" } };
    await renderLoaded();

    submitCode("000000");

    expect(await screen.findByText("The code is not correct.")).toBeInTheDocument();
    expect(h.setAuthenticated).not.toHaveBeenCalled();
  });

  it("shows a locked account as a page message", async () => {
    withSentCode();
    answers[`POST ${BASE}/code/verify`] = { status: 423, body: { error: "account_locked" } };
    await renderLoaded();

    submitCode();

    expect(
      await screen.findByText("This account is temporarily locked after too many failed attempts. Try again later."),
    ).toBeInTheDocument();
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
    withSentCode();
    answers[`POST ${BASE}/code/verify`] = {
      status: 409,
      body: { error: "identity_linked_to_another_account", error_description: "Already connected." },
    };
    await renderLoaded();

    submitCode();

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
    withSentCode();
    answers[`POST ${BASE}/code/verify`] = { status: 200, body: { success: true } };
    await renderLoaded();

    submitCode();

    await waitFor(() => expect(h.navigateToSameOrigin).toHaveBeenCalledWith("/device?user_code=ABCD"));
  });

  it("hands a native-app redirect to the app hand-off", async () => {
    withSentCode();
    answers[`POST ${BASE}/code/verify`] = { status: 200, body: { redirect_uri: "com.acme.app://callback?code=abc" } };
    await renderLoaded();

    submitCode();

    expect(await screen.findByTestId("app-handoff")).toHaveTextContent("com.acme.app://callback?code=abc");
  });
});
