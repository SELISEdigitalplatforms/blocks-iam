import { render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createWrapper } from "@/test-utils/test-providers/query-client";

// The server's return-target answer (GET /api/idp/return-target).
const h = vi.hoisted(() => ({ get: vi.fn() }));
vi.mock("@/lib/http-client", () => ({ serviceInstances: { idpService: { get: h.get } } }));
vi.mock("./oidc-auth-shell", () => ({
  OidcAuthShell: ({ children }: { children?: React.ReactNode }) => <div>{children}</div>,
  OidcFooter: () => null,
  useOidcAuthAnimation: () => null,
}));

import { OidcLoginUnavailable } from "./oidc-login-unavailable";

const LOGIN_URL =
  "/oidc/login?client_id=client-1&redirect_uri=https%3A%2F%2Fapp.example.com%2Fcallback&tenant_id=t1";

const renderPage = (reason: "not-found" | "failed" = "not-found") => {
  window.history.replaceState({}, "", LOGIN_URL);
  const Wrapper = createWrapper();
  return render(
    <Wrapper>
      <MemoryRouter initialEntries={[LOGIN_URL]}>
        <OidcLoginUnavailable reason={reason} onRetry={() => {}} />
      </MemoryRouter>
    </Wrapper>,
  );
};

const settle = async () => {
  await waitFor(() => expect(h.get).toHaveBeenCalled());
  await new Promise((resolve) => setTimeout(resolve, 0));
};

describe("OidcLoginUnavailable: the way back (spec Q2, C13, C14)", () => {
  beforeEach(() => {
    h.get.mockReset();
  });
  afterEach(() => window.history.replaceState({}, "", "/"));

  it("shows no return link while the check is pending", () => {
    h.get.mockReturnValue(new Promise(() => {}));
    renderPage();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
  });

  it("shows no return link when the check fails", async () => {
    h.get.mockRejectedValue(Object.assign(new Error("down"), { status: 500 }));
    renderPage("failed");
    await settle();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Try again" })).toBeInTheDocument();
  });

  it("shows no return link when the server confirms no application origin", async () => {
    h.get.mockResolvedValue({ redirectUri: "com.example.app://callback", applicationOrigin: null });
    renderPage();
    await settle();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
  });

  it("leads back to the confirmed application origin", async () => {
    h.get.mockResolvedValue({
      redirectUri: "https://app.example.com/callback",
      applicationOrigin: "https://app.example.com",
    });
    renderPage();
    const link = await screen.findByRole("link", { name: "Back to application" });
    expect(link).toHaveAttribute("href", "https://app.example.com");
    expect(h.get).toHaveBeenCalledWith(
      "/api/idp/return-target?clientId=client-1&redirectUri=https%3A%2F%2Fapp.example.com%2Fcallback",
      { "X-Blocks-Key": "t1" },
      { absoluteUrl: true, skipBlocksKey: true },
    );
  });
});
