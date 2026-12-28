import { render, screen, fireEvent, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { beforeEach, afterEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  context: {} as Record<string, unknown>,
  template: null as unknown,
  useOidcUiConfig: vi.fn(),
}));

vi.mock("@/layouts/oidc-layout", () => ({
  useOIDCContext: () => h.context,
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  useOidcUiConfig: h.useOidcUiConfig,
}));

import { OIDCPermissionScreen } from "./permission";

const baseContext = {
  userName: "Jane Doe",
  themeColor: "#123456",
  state: "xyz-state",
  nonce: "n-once",
  scope: "openid email",
  redirectUri: "https://app.example.com/callback",
  clientId: "client-1",
  tenantId: "tenant-1",
};

let hrefSetter: ReturnType<typeof vi.fn>;
let search = "";

const renderScreen = () =>
  render(
    <MemoryRouter>
      <OIDCPermissionScreen />
    </MemoryRouter>,
  );

beforeEach(() => {
  vi.clearAllMocks();
  h.context = { ...baseContext };
  h.template = null;
  h.useOidcUiConfig.mockImplementation(() => ({ data: { captcha: null, template: h.template } }));
  hrefSetter = vi.fn();
  search = "";
  sessionStorage.clear();
  Object.defineProperty(window, "location", {
    configurable: true,
    value: {
      origin: "https://iam.example.com",
      get search() {
        return search;
      },
      get href() {
        return "https://iam.example.com/oidc/permission";
      },
      set href(value: string) {
        hrefSetter(value);
      },
    },
  });
});

afterEach(() => {
  vi.restoreAllMocks();
});

describe("OIDCPermissionScreen", () => {
  it("renders the greeting, user name and consent copy", () => {
    renderScreen();
    expect(screen.getByText("Hello")).toBeInTheDocument();
    expect(screen.getByText("Jane Doe")).toBeInTheDocument();
    expect(
      screen.getByText(/about to connect your Blocks Account/i),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Allow" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Deny" })).toBeInTheDocument();
  });

  const legalLinks = () => screen.getAllByRole("link").map((link) => link.getAttribute("href"));

  it("links to the terms and privacy pages of the tenant that signs in", () => {
    h.template = {
      pages: {
        signup: {
          termsLinkUrl: "https://tenant.example/terms",
          privacyLinkUrl: "https://tenant.example/privacy",
        },
      },
    };
    renderScreen();
    expect(h.useOidcUiConfig).toHaveBeenCalledWith("tenant-1");
    expect(legalLinks()).toEqual(["https://tenant.example/terms", "https://tenant.example/privacy"]);
    for (const link of screen.getAllByRole("link")) {
      expect(link).toHaveAttribute("rel", "noopener noreferrer");
    }
  });

  it("keeps today's terms and privacy pages when the tenant has none", () => {
    renderScreen();
    expect(legalLinks()).toEqual([
      "https://selisegroup.com/software-development-terms/",
      "https://selisegroup.com/privacy-policy/",
    ]);
  });

  it("omits the user name block when no user name is present", () => {
    h.context = { ...baseContext, userName: "" };
    renderScreen();
    expect(screen.queryByText("Jane Doe")).not.toBeInTheDocument();
  });

  it("redirects with an access_denied error when Deny is clicked", () => {
    renderScreen();
    fireEvent.click(screen.getByRole("button", { name: "Deny" }));

    expect(hrefSetter).toHaveBeenCalledTimes(1);
    const url = new URL(hrefSetter.mock.calls[0][0]);
    expect(url.origin + url.pathname).toBe("https://app.example.com/callback");
    expect(url.searchParams.get("error")).toBe("access_denied");
    expect(url.searchParams.get("state")).toBe("xyz-state");
  });

  it("does nothing on Deny when there is no redirect URI", () => {
    h.context = { ...baseContext, redirectUri: "" };
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    renderScreen();
    fireEvent.click(screen.getByRole("button", { name: "Deny" }));
    expect(hrefSetter).not.toHaveBeenCalled();
    expect(errorSpy).toHaveBeenCalledWith("No redirect URI available");
  });

  const allowAndReadUrl = async () => {
    renderScreen();
    fireEvent.click(screen.getByRole("button", { name: "Allow" }));
    await waitFor(() => expect(hrefSetter).toHaveBeenCalledTimes(1));
    return new URL(hrefSetter.mock.calls[0][0]);
  };

  it("builds the authorize URL and forwards the relying party's own PKCE challenge", async () => {
    search = "?code_challenge=rp-challenge-value&code_challenge_method=S256";
    const url = await allowAndReadUrl();

    expect(url.origin + url.pathname).toBe(
      "https://iam.example.com/api/oidc/authorize",
    );
    expect(url.searchParams.get("client_id")).toBe("client-1");
    expect(url.searchParams.get("response_type")).toBe("code");
    expect(url.searchParams.get("code_challenge")).toBe("rp-challenge-value");
    expect(url.searchParams.get("code_challenge_method")).toBe("S256");
    expect(url.searchParams.get("state")).toBe("xyz-state");
    expect(url.searchParams.get("nonce")).toBe("n-once");
    expect(url.searchParams.get("tenant_id")).toBe("tenant-1");
    // The RP holds the verifier; nothing is stashed here.
    expect(sessionStorage.getItem("oidc-code-verifier")).toBeNull();
  });

  it("makes its own PKCE pair when IAM itself is the relying party", async () => {
    h.context = { ...baseContext, redirectUri: "https://iam.example.com/callback" };
    const url = await allowAndReadUrl();

    expect(url.searchParams.get("code_challenge")).toBeTruthy();
    expect(url.searchParams.get("code_challenge_method")).toBe("S256");
    // The verifier is stashed for the token exchange step.
    expect(sessionStorage.getItem("oidc-code-verifier")).toBeTruthy();
  });

  it("adds no challenge for an outside relying party that sent none", async () => {
    const url = await allowAndReadUrl();

    expect(url.searchParams.get("code_challenge")).toBeNull();
    expect(sessionStorage.getItem("oidc-code-verifier")).toBeNull();
  });

  it("does not redirect on Allow when client id or redirect URI is missing", async () => {
    h.context = { ...baseContext, clientId: "" };
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    renderScreen();
    fireEvent.click(screen.getByRole("button", { name: "Allow" }));

    await waitFor(() =>
      expect(errorSpy).toHaveBeenCalledWith("Missing client ID or redirect URI"),
    );
    expect(hrefSetter).not.toHaveBeenCalled();
  });
});
