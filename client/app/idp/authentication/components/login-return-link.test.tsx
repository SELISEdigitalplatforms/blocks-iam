import { render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createWrapper } from "@/test-utils/test-providers/query-client";

const h = vi.hoisted(() => ({ get: vi.fn() }));
vi.mock("@/lib/http-client", () => ({ serviceInstances: { idpService: { get: h.get } } }));

import { LoginReturnLink } from "./login-return-link";

/**
 * The link reads the real `window.location` (via extractOIDCParams) while the router supplies the
 * pathname, so drive both. The server's return-target answer is mocked at the HTTP client.
 */
const renderAt = (pathname: string, search = "", preferOidcLogin = false) => {
  window.history.replaceState({}, "", `${pathname}${search}`);
  const Wrapper = createWrapper();
  return render(
    <Wrapper>
      <MemoryRouter initialEntries={[`${pathname}${search}`]}>
        <LoginReturnLink className="styled" preferOidcLogin={preferOidcLogin}>
          Back to login
        </LoginReturnLink>
      </MemoryRouter>
    </Wrapper>,
  );
};

const linkHref = () => screen.getByRole("link", { name: "Back to login" }).getAttribute("href");

const REGISTERED = "https%3A%2F%2Fapp.example.com%2Flogin%2Fcallback";
const UNREGISTERED = "https%3A%2F%2Felsewhere.example.net%2Fcb";

beforeEach(() => {
  h.get.mockReset();
  sessionStorage.clear();
});

afterEach(() => {
  window.history.replaceState({}, "", "/");
  sessionStorage.clear();
});

describe("LoginReturnLink", () => {
  it("points at IAM's sign-in while the check is pending, then at the confirmed origin (H10, C14)", async () => {
    let answer: (value: unknown) => void = () => {};
    h.get.mockReturnValue(new Promise((resolve) => (answer = resolve)));
    renderAt("/oidc/activate/tenant-1", `?code=abc&clientId=client-1&redirect_uri=${REGISTERED}`);

    expect(linkHref()).toMatch(/^\/oidc\/login\?/);

    answer({
      redirectUri: "https://app.example.com/login/callback",
      applicationOrigin: "https://app.example.com",
    });
    await waitFor(() => expect(linkHref()).toBe("https://app.example.com"));
  });

  it("asks the server about the URL's pair in the page's tenant", async () => {
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: null });
    renderAt("/oidc/activate/tenant-1", `?code=abc&clientId=client-1&redirect_uri=${REGISTERED}`);

    await waitFor(() => expect(h.get).toHaveBeenCalledTimes(1));
    const [url, headers, options] = h.get.mock.calls[0];
    expect(url).toBe(
      `/api/idp/return-target?clientId=client-1&redirectUri=${REGISTERED}`,
    );
    expect(headers).toEqual({ "X-Blocks-Key": "tenant-1" });
    expect(options).toEqual({ absoluteUrl: true, skipBlocksKey: true });
  });

  it("never links to an address the server did not return (C13)", async () => {
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: null });
    renderAt("/oidc/activate/tenant-1", `?code=abc&clientId=client-1&redirect_uri=${UNREGISTERED}`);

    expect(linkHref()).toMatch(/^\/oidc\/login\?/);
    expect(linkHref()).not.toContain("elsewhere.example.net");
    await waitFor(() => expect(h.get).toHaveBeenCalled());
    await waitFor(() => expect(linkHref()).toMatch(/^\/oidc\/login\?/));
    expect(linkHref()).toContain("clientId=client-1");
    expect(linkHref()).not.toContain("elsewhere.example.net");
  });

  it("stays on IAM's sign-in when the check fails (C14)", async () => {
    h.get.mockRejectedValue(Object.assign(new Error("down"), { status: 500 }));
    renderAt("/oidc/activate/tenant-1", `?code=abc&clientId=client-1&redirect_uri=${REGISTERED}`);

    await waitFor(() => expect(h.get).toHaveBeenCalled());
    expect(linkHref()).toMatch(/^\/oidc\/login\?/);
  });

  it("stays on IAM's sign-in when only an app-scheme address is confirmed", async () => {
    h.get.mockResolvedValue({ redirectUri: "com.example.app://callback", applicationOrigin: null });
    renderAt(
      "/oidc/activate/tenant-1",
      "?code=abc&clientId=client-1&redirect_uri=com.example.app%3A%2F%2Fcallback",
    );

    await waitFor(() => expect(linkHref()).toContain("redirect_uri=com.example.app"));
    expect(linkHref()).toMatch(/^\/oidc\/login\?/);
  });

  it("keeps the user in the OIDC flow when the link carries a clientId but no address, without asking", () => {
    renderAt("/oidc/activate/tenant-1", "?code=abc&clientId=client-1");
    expect(linkHref()).toContain("/oidc/login");
    expect(h.get).not.toHaveBeenCalled();
  });

  it("falls back to IAM's own login when there is no redirect_uri and no clientId", () => {
    // /oidc/login without a clientId renders "this sign-in link is missing the
    // application it belongs to" — a dead end, so send them somewhere usable.
    renderAt("/oidc/activate/tenant-1", "?code=abc");
    expect(linkHref()).toBe("/login");
    expect(h.get).not.toHaveBeenCalled();
  });

  it("falls back to the plain login outside the OIDC routes", () => {
    renderAt("/activate", "?code=abc");
    expect(linkHref()).toBe("/login");
  });

  it("does not ask without a client id, whatever the address", () => {
    renderAt("/oidc/activate/tenant-1", "?redirect_uri=javascript%3Aalert(1)");
    expect(linkHref()).toBe("/login");
    expect(h.get).not.toHaveBeenCalled();
  });

  it("stays on /oidc/login when the caller is inside a live flow, without asking", () => {
    // The signup page: its params came from an initiate that cached a flow context, so
    // the state is redeemable and /oidc/login completes on its own.
    renderAt(
      "/oidc/signup/tenant-1",
      `?clientId=client-1&redirect_uri=${REGISTERED}&state=s1`,
      true,
    );
    const href = linkHref();
    expect(href).toContain("/oidc/login");
    expect(href).toContain("clientId=client-1");
    expect(href).toContain("state=s1");
    expect(h.get).not.toHaveBeenCalled();
  });

  it("hands back to the confirmed application when the flow preference is not set", async () => {
    h.get.mockResolvedValue({
      redirectUri: "https://app.example.com/login/callback",
      applicationOrigin: "https://app.example.com",
    });
    renderAt("/oidc/signup/tenant-1", `?clientId=client-1&redirect_uri=${REGISTERED}`);
    await waitFor(() => expect(linkHref()).toBe("https://app.example.com"));
  });

  it("ignores the flow preference when there is no clientId to carry", () => {
    renderAt("/oidc/signup/tenant-1", "?state=s1", true);
    expect(linkHref()).toBe("/login");
  });

  it("asks about the pair kept before a social sign-in when the URL has no address (C15)", async () => {
    sessionStorage.setItem(
      "oidc-sso-return-uri",
      JSON.stringify({ clientId: "client-9", redirectUri: "https://app.example.com/cb" }),
    );
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: "https://app.example.com" });
    renderAt("/oidc/error", "?error=invalid_state");

    await waitFor(() => expect(linkHref()).toBe("https://app.example.com"));
    expect(h.get.mock.calls[0][0]).toBe(
      "/api/idp/return-target?clientId=client-9&redirectUri=https%3A%2F%2Fapp.example.com%2Fcb",
    );
  });

  it("ignores a kept plain address from an earlier build (C15)", () => {
    sessionStorage.setItem("oidc-sso-return-uri", "https://app.example.com/cb");
    renderAt("/oidc/error", "?error=invalid_state");
    expect(linkHref()).toBe("/login");
    expect(h.get).not.toHaveBeenCalled();
  });

  it("passes className through so <Button asChild> keeps its styling", async () => {
    h.get.mockResolvedValue({
      redirectUri: "https://app.example.com/login/callback",
      applicationOrigin: "https://app.example.com",
    });
    renderAt("/oidc/activate/tenant-1", `?clientId=client-1&redirect_uri=${REGISTERED}`);
    expect(screen.getByRole("link", { name: "Back to login" })).toHaveClass("styled");
    await waitFor(() => expect(linkHref()).toBe("https://app.example.com"));
    expect(screen.getByRole("link", { name: "Back to login" })).toHaveClass("styled");
  });
});
