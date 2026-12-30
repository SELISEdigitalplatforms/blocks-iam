import { render, screen, fireEvent, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router";

const h = vi.hoisted(() => ({
  validate: vi.fn(),
  resend: vi.fn(),
  navigate: vi.fn(),
  isActivationPending: false,
  isResendPending: false,
  oidcUiConfig: undefined as unknown,
  collectPasswordOnActivation: true,
  isUiConfigLoading: false,
  shellProps: null as Record<string, unknown> | null,
  formProps: null as Record<string, unknown> | null,
}));

vi.mock("react-router", async (importOriginal) => ({
  ...(await importOriginal<typeof import("react-router")>()),
  useNavigate: () => h.navigate,
}));
vi.mock("@blocks-idp/iam/hooks/use-account", () => ({
  useAccountActivationCodeExpiration: () => ({
    isPending: h.isActivationPending,
    mutateAsync: h.validate,
  }),
  useAccountResendActivation: () => ({
    mutateAsync: h.resend,
    isPending: h.isResendPending,
  }),
}));
vi.mock("./activation-form", () => ({
  ActivationForm: (props: { code: string }) => {
    h.formProps = props;
    return <div data-testid="activation-form">{props.code}</div>;
  },
}));
vi.mock("../oidc/oidc-auth-shell", () => ({
  OidcAuthShell: (props: Record<string, unknown>) => {
    h.shellProps = props;
    return (
      <div>
        <h1>{props.heading as string}</h1>
        {props.children as React.ReactNode}
      </div>
    );
  },
  OidcFooter: ({ footerText }: { footerText: string }) => <span>{footerText}</span>,
}));
vi.mock("../oidc/oidc-panel-config", () => ({
  getActivatePanel: (collectPassword: boolean) => ({
    panel: collectPassword ? "with-password" : "confirm-only",
  }),
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  useOidcUiConfig: () => ({
    data: h.oidcUiConfig,
    collectPasswordOnActivation: h.collectPasswordOnActivation,
    isLoading: h.isUiConfigLoading,
  }),
}));

import { Activation } from "./activation";
import {
  DEFAULT_OIDC_UI_TEMPLATE_FIXTURE,
  OIDC_UI_TEMPLATE_FIXTURE,
} from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";

const renderCmp = (props: Parameters<typeof Activation>[0] = {}) =>
  render(
    <MemoryRouter>
      <Activation {...props} />
    </MemoryRouter>,
  );

beforeEach(() => {
  vi.clearAllMocks();
  h.isActivationPending = false;
  h.isResendPending = false;
  h.oidcUiConfig = { captcha: null, template: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE };
  h.collectPasswordOnActivation = true;
  h.isUiConfigLoading = false;
  h.shellProps = null;
  h.formProps = null;
  h.navigate.mockClear();
});

describe("Activation", () => {
  it("shows the invalid state when no code is supplied", async () => {
    renderCmp({});
    await waitFor(() => expect(screen.getByText("Invalid Activation Link")).toBeInTheDocument());
    expect(screen.getByText("Back to login")).toBeInTheDocument();
  });

  it("renders the activation form when the code validates", async () => {
    h.validate.mockResolvedValue({ isSuccess: true, userId: "u1" });
    renderCmp({ code: "good", tenantId: "t1" });
    await waitFor(() => expect(screen.getByTestId("activation-form")).toHaveTextContent("good"));
  });

  it("passes tenant-defined activation and success copy to the shell", async () => {
    h.validate.mockResolvedValue({ isSuccess: true, userId: "u1" });
    h.oidcUiConfig = {
      captcha: null,
      template: {
        ...OIDC_UI_TEMPLATE_FIXTURE,
        layout: { showAnimationPanel: false },
        branding: {
          logoUrlLight: "https://example.test/activation-light.svg",
          logoUrlDark: "https://example.test/activation-dark.svg",
          brandName: "Acme",
        },
        pages: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages,
          activation: {
            ...OIDC_UI_TEMPLATE_FIXTURE.pages.activation,
            heading: "Enable Acme account",
            successTitle: "Acme account enabled",
            successSubtitle: "You can now continue",
          },
        },
      },
    };
    renderCmp({ code: "good", tenantId: "t1" });
    await waitFor(() => expect(screen.getByText("Enable Acme account")).toBeInTheDocument());
    expect(h.shellProps).toEqual(
      expect.objectContaining({
        showAnimationPanel: false,
        successTitle: "Acme account enabled",
        successSubtitle: "You can now continue",
        logoUrlLight: "https://example.test/activation-light.svg",
        logoUrlDark: "https://example.test/activation-dark.svg",
      }),
    );
  });

  it("shows the expired state and resends the activation link", async () => {
    h.validate.mockResolvedValue({ isSuccess: false, userId: "u9" });
    h.resend.mockResolvedValue({ isSuccess: true });
    renderCmp({ code: "old", tenantId: "t1" });
    await waitFor(() => expect(screen.getByText("Link Expired")).toBeInTheDocument());
    fireEvent.click(screen.getByRole("button", { name: "Resend activation link" }));
    await waitFor(() => expect(h.resend).toHaveBeenCalledWith({ userId: "u9", tenantId: "t1" }));
    await waitFor(() =>
      expect(
        screen.getByText("A new activation link has been sent to your email."),
      ).toBeInTheDocument(),
    );
  });

  it("marks the code invalid when validation reports errors", async () => {
    h.validate.mockResolvedValue({ errors: { code: "bad" } });
    renderCmp({ code: "bad", tenantId: "t1" });
    await waitFor(() => expect(screen.getByText("Invalid Activation Link")).toBeInTheDocument());
  });

  it("passes the tenant's password setting to the form and picks the matching panel copy", async () => {
    h.validate.mockResolvedValue({ isSuccess: true, userId: "u1" });
    h.collectPasswordOnActivation = false;

    renderCmp({ code: "good", tenantId: "t1" });

    await waitFor(() => expect(screen.getByTestId("activation-form")).toBeInTheDocument());
    expect(h.formProps?.collectPassword).toBe(false);
    expect(h.shellProps?.panelConfig).toEqual({ panel: "confirm-only" });
  });

  it("sends an already-active account straight to the success page when no password is collected", async () => {
    h.validate.mockResolvedValue({ isSuccess: false, status: "AlreadyActivated", userId: "u1" });
    h.collectPasswordOnActivation = false;

    renderCmp({ code: "spent", tenantId: "t1" });

    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith(expect.stringContaining("/oidc/activate-success"), {
        replace: true,
      }),
    );
  });

  it("explains an already-active account instead of calling the link invalid", async () => {
    h.validate.mockResolvedValue({ isSuccess: false, status: "AlreadyActivated", userId: "u1" });
    h.collectPasswordOnActivation = true;

    renderCmp({ code: "spent", tenantId: "t1" });

    await waitFor(() => expect(screen.getByText("Already Activated")).toBeInTheDocument());
    expect(screen.queryByTestId("activation-form")).not.toBeInTheDocument();
    expect(h.navigate).not.toHaveBeenCalled();
  });

  it("offers a resend for an expired code, using the user id the status carries", async () => {
    h.validate.mockResolvedValue({ isSuccess: false, status: "Expired", userId: "u9" });
    h.resend.mockResolvedValue({ isSuccess: true });

    renderCmp({ code: "old", tenantId: "t1" });

    await waitFor(() => expect(screen.getByText("Link Expired")).toBeInTheDocument());
    fireEvent.click(screen.getByRole("button", { name: "Resend activation link" }));
    await waitFor(() => expect(h.resend).toHaveBeenCalledWith({ userId: "u9", tenantId: "t1" }));
  });

  it("calls an unissued code invalid", async () => {
    h.validate.mockResolvedValue({ isSuccess: false, status: "Invalid", userId: null });

    renderCmp({ code: "nonsense", tenantId: "t1" });

    await waitFor(() => expect(screen.getByText("Invalid Activation Link")).toBeInTheDocument());
  });

  it("holds the form back until the ui configuration has settled", async () => {
    h.validate.mockResolvedValue({ isSuccess: true, userId: "u1" });
    h.isUiConfigLoading = true;

    renderCmp({ code: "good", tenantId: "t1" });

    await waitFor(() => expect(h.validate).toHaveBeenCalled());
    expect(screen.queryByTestId("activation-form")).not.toBeInTheDocument();
  });
});
