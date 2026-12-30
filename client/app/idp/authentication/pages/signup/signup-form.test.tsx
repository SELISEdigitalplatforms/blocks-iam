import { render, screen, fireEvent, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router";

const h = vi.hoisted(() => ({
  navigate: vi.fn(),
  mutateAsync: vi.fn(),
  isPending: false,
  resetCaptcha: vi.fn(),
  captchaEnabled: false,
  oidcUiConfig: undefined as unknown,
}));

vi.mock("react-router", async (importOriginal) => {
  const actual = await importOriginal<typeof import("react-router")>();
  return { ...actual, useNavigate: () => h.navigate };
});
vi.mock("@/lib/runtime-env", () => ({ getRuntimeEnv: () => "" }));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  useOidcUiConfig: () => ({ data: h.oidcUiConfig, captchaEnabled: h.captchaEnabled }),
}));
vi.mock("@blocks-idp/authentication/hooks/use-auth", () => ({
  useSignupByEmail: () => ({ isPending: h.isPending, mutateAsync: h.mutateAsync }),
}));
vi.mock("@blocks-idp/captcha/hooks/use-captcha", () => ({
  useCaptcha: () => ({ code: "", captcha: {}, reset: h.resetCaptcha }),
}));
vi.mock("@/components/captcha", () => ({ Captcha: () => <div data-testid="captcha" /> }));
vi.mock("@blocks-idp/authentication/pages/oidc/oidc-auth-shell", () => ({
  useOidcAuthAnimation: () => null,
}));
vi.mock("../login/sso-signin", () => ({
  SsoSignin: ({ intent }: { intent?: string }) => <div data-testid="sso-signin" data-intent={intent} />,
}));

import { SignupForm } from "./signup-form";
import {
  DEFAULT_OIDC_UI_TEMPLATE_FIXTURE,
  OIDC_UI_TEMPLATE_FIXTURE,
} from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";

const renderForm = (props: Partial<Parameters<typeof SignupForm>[0]> = {}) =>
  render(
    <MemoryRouter>
      <SignupForm
        emailSignUpEnabled={props.emailSignUpEnabled ?? true}
        ssoSignUpEnabled={props.ssoSignUpEnabled ?? false}
        loginOption={props.loginOption}
        tenantId={props.tenantId ?? "tenant-1"}
        collectOrganizationName={props.collectOrganizationName}
        signupAutoJoinEnabled={props.signupAutoJoinEnabled}
      />
    </MemoryRouter>,
  );

const fillForm = () => {
  fireEvent.input(screen.getByPlaceholderText("Jane"), { target: { value: "Jane" } });
  fireEvent.input(screen.getByPlaceholderText("Doe"), { target: { value: "Doe" } });
  fireEvent.input(screen.getByPlaceholderText("name@company.com"), {
    target: { value: "jane@example.com" },
  });
  fireEvent.click(screen.getByLabelText(/I agree to the/));
};

beforeEach(() => {
  vi.clearAllMocks();
  h.isPending = false;
  h.captchaEnabled = false;
  h.oidcUiConfig = { captcha: null, template: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE };
});

describe("SignupForm", () => {
  it("renders the name and email fields when email signup is enabled", () => {
    renderForm();
    expect(screen.getByPlaceholderText("Jane")).toBeInTheDocument();
    expect(screen.getByPlaceholderText("name@company.com")).toBeInTheDocument();
  });

  it("renders tenant-defined signup labels and legal copy", () => {
    h.oidcUiConfig = {
      captcha: null,
      template: {
        ...OIDC_UI_TEMPLATE_FIXTURE,
        pages: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages,
          signup: {
            ...OIDC_UI_TEMPLATE_FIXTURE.pages.signup,
            firstNameLabel: "Given name",
            lastNameLabel: "Family name",
            emailLabel: "Business address",
            termsPrefix: "I accept",
            termsLinkText: "Service Rules",
            privacyLinkText: "Data Policy",
            submitButton: "Join Acme",
          },
        },
      },
    };
    renderForm();
    expect(screen.getByText("Given name")).toBeInTheDocument();
    expect(screen.getByText("Family name")).toBeInTheDocument();
    expect(screen.getByText("Business address")).toBeInTheDocument();
    expect(screen.getByText("Service Rules")).toBeInTheDocument();
    expect(screen.getByText("Data Policy")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Join Acme/ })).toBeInTheDocument();
  });

  it("links to the tenant's own terms and privacy pages", () => {
    h.oidcUiConfig = {
      captcha: null,
      template: {
        ...OIDC_UI_TEMPLATE_FIXTURE,
        pages: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages,
          signup: {
            ...OIDC_UI_TEMPLATE_FIXTURE.pages.signup,
            termsLinkUrl: "https://tenant.example/terms",
            privacyLinkUrl: "https://tenant.example/privacy",
          },
        },
      },
    };
    renderForm();
    const terms = screen.getByRole("link", { name: "Terms" });
    const privacy = screen.getByRole("link", { name: "Privacy" });
    expect(terms).toHaveAttribute("href", "https://tenant.example/terms");
    expect(privacy).toHaveAttribute("href", "https://tenant.example/privacy");
    for (const link of [terms, privacy]) {
      expect(link).toHaveAttribute("rel", "noopener noreferrer");
    }
  });

  it("hides the form when email signup is disabled", () => {
    renderForm({ emailSignUpEnabled: false });
    expect(screen.queryByPlaceholderText("Jane")).toBeNull();
  });

  it("renders the social login option when sso is enabled", () => {
    renderForm({
      ssoSignUpEnabled: true,
      loginOption: { ssoInfo: [{ provider: "google" }] } as unknown as Parameters<typeof SignupForm>[0]["loginOption"],
    });
    expect(screen.getByTestId("sso-signin")).toBeInTheDocument();
  });

  it("marks its social buttons as a sign-up, so no 'No account yet' question is asked", () => {
    renderForm({
      ssoSignUpEnabled: true,
      loginOption: { ssoInfo: [{ provider: "google" }] } as unknown as Parameters<typeof SignupForm>[0]["loginOption"],
    });
    expect(screen.getByTestId("sso-signin")).toHaveAttribute("data-intent", "signup");
  });

  it("submits the registration and navigates to the confirmation page", async () => {
    h.mutateAsync.mockResolvedValue({ isSuccess: true });
    renderForm();
    fillForm();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Create Account/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Create Account/ }));
    await waitFor(() =>
      expect(h.mutateAsync).toHaveBeenCalledWith(
        expect.objectContaining({ email: "jane@example.com", firstName: "Jane" }),
      ),
    );
    await waitFor(() =>
      expect(h.navigate).toHaveBeenCalledWith(
        expect.stringContaining("/oidc/signup-email-sent"),
      ),
    );
  });

  it("shows the server error when registration fails", async () => {
    h.mutateAsync.mockResolvedValue({ isSuccess: false, errors: { email: "Already exists" } });
    renderForm();
    fillForm();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Create Account/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Create Account/ }));
    await waitFor(() => expect(screen.getByText("Already exists")).toBeInTheDocument());
  });

  it("shows the first error from an array error response", async () => {
    h.mutateAsync.mockResolvedValue({ isSuccess: false, errors: ["Array error first"] });
    renderForm();
    fillForm();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Create Account/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Create Account/ }));
    await waitFor(() => expect(screen.getByText("Array error first")).toBeInTheDocument());
  });

  it("shows the mapped error when registration throws with structured errors", async () => {
    h.mutateAsync.mockRejectedValue({ errors: { email: "Thrown object error" } });
    renderForm();
    fillForm();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Create Account/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Create Account/ }));
    await waitFor(() => expect(screen.getByText("Thrown object error")).toBeInTheDocument());
  });

  it("shows a generic error when registration throws a plain value", async () => {
    h.mutateAsync.mockRejectedValue("plain failure");
    renderForm();
    fillForm();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Create Account/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Create Account/ }));
    await waitFor(() => expect(screen.getByText("Something went wrong")).toBeInTheDocument());
  });

  it("shows the translated generic error, not the browser text, when the request never gets an answer", async () => {
    h.mutateAsync.mockRejectedValue({
      status: 500,
      errors: { general: "Failed to fetch", message: "Failed to fetch" },
    });
    renderForm();
    fillForm();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Create Account/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Create Account/ }));
    await waitFor(() => expect(screen.getByText("Something went wrong")).toBeInTheDocument());
    expect(screen.queryByText("Failed to fetch")).not.toBeInTheDocument();
  });

  // ---------- Create-organization opt-in ----------

  describe("organization choice", () => {
    const COPY = {
      create: "Create a new organization",
      createHint: "Start your own workspace and invite your team.",
      nameRequired: "One more step: name your organization to finish signing up.",
      unavailable: "Sign-up isn't available right now. Please contact your administrator.",
    };
    // The page must never tell the user about the organization they join by default.
    const PROJECT_ORGANIZATION = /this project's organization|join this/i;
    const submitButton = () => screen.getByRole("button", { name: /Create Account/ });
    const nameField = () => screen.queryByPlaceholderText("Acme Inc.");
    const createBox = () => screen.queryByRole("checkbox", { name: COPY.create });
    const submit = async () => {
      await waitFor(() => expect(submitButton()).toBeEnabled());
      fireEvent.click(submitButton());
    };

    it("H12: offers an unticked create-organization box and no name field when auto-join and creation are on", () => {
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });

      expect(createBox()).not.toBeChecked();
      expect(createBox()).toHaveAccessibleDescription(COPY.createHint);
      expect(screen.queryByRole("radio")).toBeNull();
      expect(screen.queryByText(PROJECT_ORGANIZATION)).toBeNull();
      expect(nameField()).toBeNull();
    });

    it("H13: ticking reveals a required name field; unticking hides it and drops its value and errors", async () => {
      h.mutateAsync.mockResolvedValue({ isSuccess: false, errors: { name_already_exists: "Name taken" } });
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });
      fillForm();

      fireEvent.click(createBox()!);
      expect(createBox()).toBeChecked();
      expect(nameField()).toBeInTheDocument();
      // Required: the form cannot be submitted until a name is typed.
      await waitFor(() => expect(submitButton()).toBeDisabled());

      fireEvent.input(nameField()!, { target: { value: "Acme" } });
      await submit();
      await waitFor(() => expect(nameField()).toHaveAttribute("aria-invalid", "true"));

      fireEvent.click(createBox()!);
      expect(createBox()).not.toBeChecked();
      expect(nameField()).toBeNull();
      await waitFor(() => expect(submitButton()).toBeEnabled());

      fireEvent.click(createBox()!);
      expect(nameField()).toHaveValue("");
      expect(nameField()).toHaveAttribute("aria-invalid", "false");
    });

    it("H14: an unticked box passes createOrganizationDuringSignup=false and no name to the hook", async () => {
      h.mutateAsync.mockResolvedValue({ isSuccess: true });
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });
      fillForm();

      await submit();

      await waitFor(() => expect(h.mutateAsync).toHaveBeenCalledTimes(1));
      const payload = h.mutateAsync.mock.calls[0][0];
      // The service layer drops a false flag from the wire (auth.service signupByEmail).
      expect(payload.createOrganizationDuringSignup).toBe(false);
      expect(payload.organizationName).toBeUndefined();
      expect(payload).not.toHaveProperty("organizationChoice");
    });

    it("H14: a ticked box sends the creation flag with the name", async () => {
      h.mutateAsync.mockResolvedValue({ isSuccess: true });
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });
      fillForm();
      fireEvent.click(createBox()!);
      fireEvent.input(nameField()!, { target: { value: "AJ Org 2" } });

      await submit();

      await waitFor(() =>
        expect(h.mutateAsync).toHaveBeenCalledWith(
          expect.objectContaining({ createOrganizationDuringSignup: true, organizationName: "AJ Org 2" }),
        ),
      );
    });

    it("H15: auto-join on and creation off renders no organization UI", () => {
      renderForm({ collectOrganizationName: false, signupAutoJoinEnabled: true });

      expect(createBox()).toBeNull();
      expect(screen.queryByRole("radio")).toBeNull();
      expect(nameField()).toBeNull();
    });

    it("H16: auto-join off and creation on renders today's required name field and no opt-in", async () => {
      h.mutateAsync.mockResolvedValue({ isSuccess: true });
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: false });

      expect(createBox()).toBeNull();
      expect(screen.getByLabelText("Organization Name")).toBeInTheDocument();
      fillForm();
      await waitFor(() => expect(submitButton()).toBeDisabled());
      fireEvent.input(nameField()!, { target: { value: "Acme" } });
      await submit();

      await waitFor(() =>
        expect(h.mutateAsync).toHaveBeenCalledWith(
          expect.objectContaining({ createOrganizationDuringSignup: true, organizationName: "Acme" }),
        ),
      );
    });

    it("C7: an unavailable organization ticks the box, asks for a name and focuses the field", async () => {
      h.mutateAsync
        .mockResolvedValueOnce({
          isSuccess: false,
          errors: { signup_organization_unavailable: "server sentence" },
        })
        .mockResolvedValueOnce({ isSuccess: true });
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });
      fillForm();

      await submit();

      expect(await screen.findByRole("alert")).toHaveTextContent(COPY.nameRequired);
      expect(screen.queryByText(PROJECT_ORGANIZATION)).toBeNull();
      expect(screen.queryByText("server sentence")).toBeNull();
      expect(createBox()).toBeChecked();
      await waitFor(() => expect(nameField()).toHaveFocus());

      fireEvent.input(nameField()!, { target: { value: "AJ Org 2" } });
      await submit();

      await waitFor(() =>
        expect(h.mutateAsync).toHaveBeenLastCalledWith(
          expect.objectContaining({ createOrganizationDuringSignup: true, organizationName: "AJ Org 2" }),
        ),
      );
      await waitFor(() =>
        expect(h.navigate).toHaveBeenCalledWith(expect.stringContaining("/oidc/signup-email-sent")),
      );
    });

    it("C7: the same handling applies when the request throws with the error", async () => {
      h.mutateAsync.mockRejectedValue({ errors: { signup_organization_unavailable: "server sentence" } });
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });
      fillForm();

      await submit();

      expect(await screen.findByRole("alert")).toHaveTextContent(COPY.nameRequired);
      expect(createBox()).toBeChecked();
    });

    it("S5: with creation off the unavailable message names no organization and no organization UI appears", async () => {
      h.mutateAsync.mockResolvedValue({
        isSuccess: false,
        errors: { signup_organization_unavailable: "server sentence" },
      });
      renderForm({ collectOrganizationName: false, signupAutoJoinEnabled: true });
      fillForm();

      await submit();

      expect(await screen.findByRole("alert")).toHaveTextContent(COPY.unavailable);
      expect(screen.queryByText(PROJECT_ORGANIZATION)).toBeNull();
      expect(createBox()).toBeNull();
      expect(nameField()).toBeNull();
    });

    it("disables the create-organization box while the sign-up is submitting", () => {
      h.isPending = true;
      renderForm({ collectOrganizationName: true, signupAutoJoinEnabled: true });

      expect(createBox()).toBeDisabled();
    });

    it("keeps the server-error area announced for other errors too", async () => {
      h.mutateAsync.mockResolvedValue({ isSuccess: false, errors: { email: "Already exists" } });
      renderForm();
      fillForm();

      await submit();

      expect(await screen.findByRole("alert")).toHaveTextContent("Already exists");
    });
  });
});
