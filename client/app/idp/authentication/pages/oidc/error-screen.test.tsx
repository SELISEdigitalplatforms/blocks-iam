import { render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createWrapper } from "@/test-utils/test-providers/query-client";

// The server's return-target answer (GET /api/idp/return-target).
const h = vi.hoisted(() => ({ get: vi.fn() }));
vi.mock("@/lib/http-client", () => ({ serviceInstances: { idpService: { get: h.get } } }));

vi.mock("@/layouts/oidc-layout", () => ({
  useOIDCContext: () => ({ themeColor: "#123456" }),
}));

vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  resolveTenantId: (override?: string) => override ?? "",
  useOidcUiConfig: () => ({
    data: {
      template: {
        layout: { showAnimationPanel: true },
        theme: {},
        branding: { brandName: "Blocks" },
        pages: { shared: { footerText: "" } },
      },
    },
  }),
}));

vi.mock("./oidc-auth-shell", () => ({
  OidcAuthShell: ({ children, heading }: { children?: React.ReactNode; heading?: string }) => (
    <div data-testid="shell">
      <h1>{heading}</h1>
      {children}
    </div>
  ),
  OidcFooter: () => null,
  useOidcAuthAnimation: () => null,
}));

import { OIDCErrorScreen } from "./error-screen";

const renderAt = (path: string) => {
  const Wrapper = createWrapper();
  return render(
    <Wrapper>
      <MemoryRouter initialEntries={[path]}>
        <OIDCErrorScreen />
      </MemoryRouter>
    </Wrapper>,
  );
};

const keepPair = (redirectUri: string) =>
  sessionStorage.setItem(
    "oidc-sso-return-uri",
    JSON.stringify({ clientId: "client-1", redirectUri }),
  );

describe("OIDCErrorScreen", () => {
  beforeEach(() => {
    h.get.mockReset();
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: null });
  });

  afterEach(() => {
    sessionStorage.clear();
    window.history.replaceState(null, "", "/");
  });

  it("shows the generic blocked message when there is no api error", () => {
    renderAt("/oidc/error");
    expect(screen.getByTestId("shell")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Access Blocked" })).toBeInTheDocument();
    expect(screen.getByText(/couldn.t sign you in/i)).toBeInTheDocument();
  });

  it("shows the api error description and formatted error code", () => {
    renderAt("/oidc/error?error=invalid_request&error_description=Bad%20thing");
    expect(screen.getByRole("heading", { name: "Sign In Failed" })).toBeInTheDocument();
    expect(screen.getByText("Bad thing")).toBeInTheDocument();
    expect(screen.getByText("Invalid Request")).toBeInTheDocument();
  });

  it("explains an expired sign-in in plain words instead of the server text", () => {
    renderAt(
      "/oidc/error?error=invalid_state&error_description=Invalid%20or%20expired%20OIDC%20state",
    );
    expect(screen.getByRole("heading", { name: "Sign-in expired" })).toBeInTheDocument();
    expect(screen.queryByText("Invalid or expired OIDC state")).not.toBeInTheDocument();
  });

  it("tells the user a reopened callback was already completed", () => {
    renderAt("/oidc/error?error=state_already_used");
    expect(screen.getByRole("heading", { name: "Already signed in" })).toBeInTheDocument();
  });

  it("shows the organization disabled copy from the shared keys, not the query description", () => {
    renderAt("/oidc/error?error=organization_disabled&error_description=Server%20text");
    expect(screen.getByRole("heading", { name: "Organization disabled" })).toBeInTheDocument();
    expect(
      screen.getByText(
        "Your organization is disabled. Please contact your administrator or support.",
      ),
    ).toBeInTheDocument();
    expect(screen.queryByText("Server text")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: /Back to Sign In/ })).toBeInTheDocument();
  });

  // The link reads the flow off the real URL (window.location), not the router entry.
  const atUrl = (url: string, name: RegExp = /Back to Sign In/) => {
    window.history.replaceState(null, "", url);
    renderAt(url);
    return screen.getByRole("link", { name });
  };

  it("links back into the sign-in flow when it still holds a client", () => {
    const href = atUrl("/oidc/error?clientId=client-1&state=s1").getAttribute("href");
    expect(href).toMatch(/^\/oidc\/login\?/);
    expect(href).toContain("clientId=client-1");
  });

  it("does not link to an application address that only the URL names (C13)", () => {
    expect(atUrl("/oidc/error?redirect_uri=https%3A%2F%2Fapp.example.com%2Fcb")).toHaveAttribute(
      "href",
      "/login",
    );
    expect(h.get).not.toHaveBeenCalled();
  });

  it("links back to the application kept before the provider redirect once the server confirms it (H13)", async () => {
    h.get.mockResolvedValue({
      redirectUri: "https://app.example.com/login/callback",
      applicationOrigin: "https://app.example.com",
    });
    keepPair("https://app.example.com/login/callback");
    // Pending: IAM's sign-in with the sign-in label (C14).
    atUrl("/oidc/error?error=invalid_state&tenant_id=t1");
    const link = await screen.findByRole("link", { name: /Back to application/ });
    expect(link).toHaveAttribute("href", "https://app.example.com");
    expect(h.get).toHaveBeenCalledWith(
      "/api/idp/return-target?clientId=client-1&redirectUri=https%3A%2F%2Fapp.example.com%2Flogin%2Fcallback",
      { "X-Blocks-Key": "t1" },
      { absoluteUrl: true, skipBlocksKey: true },
    );
  });

  it("stays on IAM's sign-in when the server does not confirm the kept pair (C13)", async () => {
    keepPair("https://elsewhere.example.net/cb");
    atUrl("/oidc/error?error=invalid_state&tenant_id=t1");
    await waitFor(() => expect(h.get).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.getByRole("link", { name: /Back to Sign In/ })).toHaveAttribute("href", "/login");
    expect(screen.queryByRole("link", { name: /Back to application/ })).not.toBeInTheDocument();
  });

  it("stays on IAM's sign-in when the check fails (C14)", async () => {
    h.get.mockRejectedValue(Object.assign(new Error("down"), { status: 503 }));
    keepPair("https://app.example.com/login/callback");
    atUrl("/oidc/error?error=invalid_state&tenant_id=t1");
    await waitFor(() => expect(h.get).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.getByRole("link", { name: /Back to Sign In/ })).toHaveAttribute("href", "/login");
  });

  it("ignores a kept plain address from an earlier build (C15)", () => {
    sessionStorage.setItem("oidc-sso-return-uri", "https://app.example.com/login/callback");
    expect(atUrl("/oidc/error?error=invalid_state")).toHaveAttribute("href", "/login");
    expect(h.get).not.toHaveBeenCalled();
  });

  it("never links to a bare /oidc/login with no application", () => {
    expect(atUrl("/oidc/error")).toHaveAttribute("href", "/login");
  });

  it("ignores a kept return address that is not an http(s) url", () => {
    sessionStorage.setItem("oidc-sso-return-uri", "javascript:alert(1)");
    expect(atUrl("/oidc/error")).toHaveAttribute("href", "/login");
  });
});
