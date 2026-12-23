import { render, screen, waitFor } from "@testing-library/react";
import { useI18nStore } from "@seliseblocks/genesis-os/i18n";
import { useAppSettingsStore } from "@seliseblocks/genesis-os/store";
import { MemoryRouter } from "react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createWrapper } from "@/test-utils/test-providers/query-client";

const h = vi.hoisted(() => ({
  get: vi.fn(),
  urlParams: {} as { clientId?: string; redirectUri?: string },
}));
vi.mock("@/lib/http-client", () => ({ serviceInstances: { idpService: { get: h.get } } }));
vi.mock("@blocks-idp/authentication/utils/oidc-utils", () => ({
  buildOIDCNavigationUrl: (path: string) => `${path}?tenant=t1`,
  extractOIDCParams: () => h.urlParams,
  readSsoReturnPair: () => undefined,
  // Used by LoginReturnLink, which this page renders for "Go to login".
  resolveLoginReturnTarget: (isOidc: boolean, options?: { applicationOrigin?: string | null }) =>
    options?.applicationOrigin
      ? { href: options.applicationOrigin, external: true }
      : { href: isOidc ? "/oidc/login?tenant=t1" : "/login", external: false },
}));
vi.mock("@blocks-idp/authentication/components/success-confirmation-card-header", () => ({
  SuccessConfirmationCardHeader: () => <div data-testid="card-header" />,
}));
vi.mock("@blocks-idp/authentication/components/success-confirmation-icon", () => ({
  SuccessConfirmationIcon: () => <div data-testid="card-icon" />,
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  resolveTenantId: (override?: string) => override ?? "t1",
  useOidcUiConfig: () => ({ data: undefined }),
}));

import { ForgotEmailSent } from "./forgot-email-sent";

const renderAt = (path: string, email: string) => {
  const Wrapper = createWrapper();
  return render(
    <Wrapper>
      <MemoryRouter initialEntries={[path]}>
        <ForgotEmailSent email={email} />
      </MemoryRouter>
    </Wrapper>,
  );
};

beforeEach(() => {
  h.get.mockReset();
  h.urlParams = {};
});

describe("ForgotEmailSent", () => {
  it("shows the email the reset link was sent to", () => {
    renderAt("/forgot-email-sent", "user@example.com");
    expect(screen.getByText("user@example.com")).toBeInTheDocument();
    expect(screen.getByText("Email sent")).toBeInTheDocument();
  });

  it("builds a plain resend link with the email appended", () => {
    renderAt("/forgot-email-sent", "user@example.com");
    const resend = screen.getByRole("link", { name: /Resend password reset email/ });
    expect(resend).toHaveAttribute("href", "/forgot-password?email=user%40example.com");
  });

  it("builds an OIDC resend link with the correct separator", () => {
    renderAt("/oidc/forgot-email-sent", "user@example.com");
    const resend = screen.getByRole("link", { name: /Resend password reset email/ });
    expect(resend).toHaveAttribute(
      "href",
      "/oidc/forgot-password?tenant=t1&email=user%40example.com",
    );
  });

  it("leads Go to login to the application only once the server confirms it (H10, C13, C14)", async () => {
    h.urlParams = { clientId: "client-1", redirectUri: "https://app.example.com/callback" };
    h.get.mockResolvedValue({
      redirectUri: "https://app.example.com/callback",
      applicationOrigin: "https://app.example.com",
    });
    renderAt("/oidc/forgot-email-sent", "user@example.com");
    const link = () => screen.getByRole("link", { name: /Go to login/ });

    expect(link()).toHaveAttribute("href", "/oidc/login?tenant=t1");
    await waitFor(() => expect(link()).toHaveAttribute("href", "https://app.example.com"));
  });

  it("keeps Go to login on IAM when the server does not confirm the address (C13)", async () => {
    h.urlParams = { clientId: "client-1", redirectUri: "https://elsewhere.example.net/cb" };
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: null });
    renderAt("/oidc/forgot-email-sent", "user@example.com");

    await waitFor(() => expect(h.get).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.getByRole("link", { name: /Go to login/ })).toHaveAttribute(
      "href",
      "/oidc/login?tenant=t1",
    );
  });

  it("falls back to placeholder copy when no email is provided", () => {
    renderAt("/forgot-email-sent", "");
    expect(screen.getByText("your email address")).toBeInTheDocument();
  });
});

describe("iam.password language", () => {
  afterEach(() => {
    useAppSettingsStore.getState().setSettings({ language: "en" });
  });

  it("shows the remote text for another language", () => {
    useI18nStore.getState().setRemote("xx", "iam.password", {
      "FORGOT_EMAIL_SENT.EMAIL_SENT": "[xx] Email sent",
    });
    useAppSettingsStore.getState().setSettings({ language: "xx" });
    renderAt("/forgot-email-sent", "user@example.com");
    expect(screen.getByText("[xx] Email sent")).toBeInTheDocument();
  });
});
