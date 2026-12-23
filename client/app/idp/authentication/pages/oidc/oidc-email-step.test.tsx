import { StrictMode } from "react";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// The IAM login page's email step: blocks-iam#754 (S2 of story blocks-os#409), spec §6.3, §8–§9, §12.
// The page is OidcLoginForm with the lookup service and the provider start mocked; the choice view
// renders the real SSOSigninCard, so a click goes through the (mocked) start helper.

const h = vi.hoisted(() => ({
  lookup: vi.fn(),
  startSso: vi.fn(),
  showErrorToast: vi.fn(),
  selectOidcAccount: vi.fn(),
  loginOption: undefined as unknown,
  oidcUiConfig: undefined as unknown,
  signUpSetting: { isSignUpEnable: false } as unknown,
  ssoSigninProps: [] as Record<string, unknown>[],
}));

vi.mock("@/components/captcha", () => ({ Captcha: () => <div data-testid="captcha" /> }));
vi.mock("@/hooks/use-theme", () => ({ useTheme: () => ({ resolvedTheme: "light" }) }));
vi.mock("@/hooks/use-toast", () => ({ showErrorToast: (a: unknown) => h.showErrorToast(a) }));
vi.mock("./oidc-auth-shell", () => ({ useOidcAuthAnimation: vi.fn(() => null) }));
vi.mock("@blocks-idp/authentication/pages/login/sso-signin", () => ({
  SsoSignin: (props: { loginHint?: string; disabled?: boolean }) => {
    h.ssoSigninProps.push(props);
    return (
      <div data-testid="sso-signin" data-login-hint={props.loginHint ?? "none"}>
        <button type="button">provider-button</button>
      </div>
    );
  },
}));
vi.mock("@blocks-idp/authentication/services/auth.service", () => ({
  authService: {
    selectOidcAccount: (...args: unknown[]) => h.selectOidcAccount(...args),
    getLoginOptionsByEmail: (...args: unknown[]) => h.lookup(...args),
  },
}));
vi.mock("@blocks-idp/authentication/hooks/use-auth", () => ({
  useGetLoginOptions: vi.fn(() => ({ data: h.loginOption, isLoading: false })),
}));
vi.mock("@blocks-idp/authentication/hooks/use-oidc-ui-config", () => ({
  resolveTenantId: (override?: string) => override ?? "",
  useOidcUiConfig: vi.fn(() => ({ data: h.oidcUiConfig, captchaEnabled: false })),
}));
vi.mock("@blocks-idp/iam/hooks/use-user", () => ({
  useGetSignUpSetting: vi.fn(() => ({ data: h.signUpSetting, isLoading: false })),
}));
vi.mock("@blocks-idp/authentication/utils/start-oidc-social-sign-in", () => ({
  startOidcSocialSignIn: (...args: unknown[]) => h.startSso(...args),
}));
vi.mock("@blocks-idp/captcha/hooks/use-captcha", () => ({
  useCaptcha: vi.fn(() => ({ captcha: {}, code: "", reset: vi.fn() })),
}));

import { OidcLoginForm } from "./oidc-login-form";
import { createWrapper } from "@/test-utils/test-providers/query-client";
import { emailFirstHeading } from "./oidc-email-step";
import {
  DEFAULT_OIDC_UI_TEMPLATE_FIXTURE,
  OIDC_UI_TEMPLATE_FIXTURE,
} from "@blocks-idp/authentication/test-utils/oidc-ui-template-fixture";

const EMAIL = "rafi@selisegroup.com";
const GUARD_KEY = "oidc-auto-start-attempt";
const GUARD = "app-1|s1|n1";
const INVALID_EMAIL = "Invalid email address";
const NO_MATCH = "We couldn't find a company sign-in for this email. Choose how to sign in.";

const MS_A = { provider: "microsoft", displayName: "Selise", icon: "microsoft", clientId: "ms-a" };
const ONE_MATCH = { method: "provider", providers: [MS_A] };
const NO_MATCH_ANSWER = { method: "password", providers: [] };

type Options = { password?: boolean; emailFirst?: boolean; ssoInfo?: unknown[] };
const options = (given: Options = {}) => {
  const { password = true, ssoInfo } = given;
  const emailFirst = "emailFirst" in given ? given.emailFirst : true;
  return {
    allowedGrantTypes: password ? ["authorization_code", "password"] : ["authorization_code"],
    ssoInfo: ssoInfo ?? [
      { provider: "microsoft", clientId: "ms-a" },
      { provider: "microsoft", clientId: "ms-b" },
      { provider: "google", clientId: "g-1" },
    ],
    signIn: emailFirst === undefined ? undefined : { oidc: { password, social: true, emailFirst } },
  };
};

const deferred = <T,>() => {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
};

let headings: (string | undefined)[] = [];

const renderForm = (
  props: Partial<React.ComponentProps<typeof OidcLoginForm>> = {},
  { strict = false } = {},
) => {
  const tree = (
    <MemoryRouter>
      <OidcLoginForm
        clientId="app-1"
        redirectUri="https://app.example/cb"
        tenantId="proj-1"
        scope="openid"
        state="s1"
        nonce="n1"
        onHeadingChange={(heading) => headings.push(heading)}
        {...props}
      />
    </MemoryRouter>
  );
  // The login page's dialogs ask the server for the way back (react-query).
  return render(strict ? <StrictMode>{tree}</StrictMode> : tree, { wrapper: createWrapper() });
};

const emailField = () => screen.getByLabelText("Email") as HTMLInputElement;
const continueButton = () => screen.getByRole("button", { name: /Continue/ });

const typeAndContinue = async (email = EMAIL) => {
  fireEvent.change(emailField(), { target: { value: email } });
  await act(async () => {
    fireEvent.click(continueButton());
  });
};

const lastHeading = () => headings[headings.length - 1];

/** Everything the page wrote where it could outlive the page (C14). */
const storedValues = () =>
  [localStorage, sessionStorage].flatMap((storage) =>
    Object.keys(storage).map((key) => `${key}=${storage.getItem(key)}`),
  );

beforeEach(() => {
  vi.clearAllMocks();
  headings = [];
  h.ssoSigninProps = [];
  h.loginOption = options();
  h.oidcUiConfig = { captcha: null, template: DEFAULT_OIDC_UI_TEMPLATE_FIXTURE };
  h.signUpSetting = { isSignUpEnable: false };
  h.startSso.mockResolvedValue(true);
  h.lookup.mockResolvedValue(NO_MATCH_ANSWER);
  sessionStorage.clear();
  localStorage.clear();
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("emailFirstHeading", () => {
  const copy = DEFAULT_OIDC_UI_TEMPLATE_FIXTURE.pages.emailFirst;
  it.each([
    [undefined, undefined],
    ["step1", "Sign in"],
    ["busy", "Sign in"],
    ["redirect", "Sign in"],
    ["choice", "Choose how to sign in"],
    ["step2", undefined],
  ] as const)("view %s -> %s", (view, heading) => {
    expect(emailFirstHeading(view, copy)).toBe(heading);
  });
  it("no copy -> the login page's own heading", () => {
    expect(emailFirstHeading("step1", undefined)).toBeUndefined();
  });
});

describe("OidcLoginForm with the email step off (C1, P1)", () => {
  it.each([false, undefined])(
    "emailFirst %s: today's page, no lookup, the hint ignored and no hint on starts",
    (emailFirst) => {
      h.loginOption = options({ emailFirst });
      renderForm({ loginHint: EMAIL });
      expect(document.getElementById("oidc-email")).toBeInTheDocument();
      expect(document.getElementById("oidc-password")).toBeInTheDocument();
      expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe("");
      expect(document.getElementById("oidc-email-first")).not.toBeInTheDocument();
      expect(screen.getByTestId("sso-signin")).toHaveAttribute("data-login-hint", "none");
      expect(h.lookup).not.toHaveBeenCalled();
      expect(headings).toEqual([]);
    },
  );

  it("C2: password off with one provider still auto-starts as today", async () => {
    h.loginOption = options({
      password: false,
      emailFirst: false,
      ssoInfo: [{ provider: "microsoft", clientId: "ms-a" }],
    });
    renderForm({ autoStartSingleProvider: true });
    await waitFor(() => expect(h.startSso).toHaveBeenCalledTimes(1));
    expect(h.startSso).toHaveBeenCalledWith(expect.objectContaining({ replace: true }));
    expect(h.startSso.mock.calls[0][0]).not.toHaveProperty("loginHint");
  });
});

describe("Step 1 (H1, C3, §4.3)", () => {
  it("H1: only the email, Continue and the sign-up line; heading from the template", () => {
    h.signUpSetting = { isSignUpEnable: true };
    renderForm();
    expect(lastHeading()).toBe("Sign in");
    expect(emailField()).toHaveAttribute("id", "oidc-email-first");
    expect(emailField()).toHaveAttribute("type", "email");
    expect(emailField()).toHaveAttribute("autocomplete", "email");
    expect(continueButton()).toHaveAttribute("type", "submit");
    expect(screen.getByRole("link", { name: "Create an account" })).toBeInTheDocument();
    expect(document.getElementById("oidc-password")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /forgot/i })).not.toBeInTheDocument();
    expect(screen.queryByTestId("sso-signin")).not.toBeInTheDocument();
    expect(screen.queryByTestId("captcha")).not.toBeInTheDocument();
    expect(emailField()).toHaveFocus();
  });

  it("H1: no sign-up line while sign-up is off", () => {
    renderForm();
    expect(screen.queryByRole("link", { name: "Create an account" })).not.toBeInTheDocument();
  });

  it("C3: an invalid email shows the inline error, keeps focus and sends nothing", async () => {
    renderForm();
    await typeAndContinue("rafi@");
    expect(await screen.findByText(INVALID_EMAIL)).toBeInTheDocument();
    expect(emailField()).toHaveAttribute("aria-invalid", "true");
    expect(emailField()).toHaveFocus();
    expect(h.lookup).not.toHaveBeenCalled();
  });

  it("H2, C11, P2: one lookup per Continue, double click and Enter repeat included; busy state", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm();
    fireEvent.change(emailField(), { target: { value: `  ${EMAIL} ` } });
    await act(async () => {
      fireEvent.click(continueButton());
      fireEvent.click(continueButton());
      fireEvent.submit(emailField().closest("form")!);
    });
    expect(h.lookup).toHaveBeenCalledTimes(1);
    expect(h.lookup).toHaveBeenCalledWith({
      email: EMAIL,
      clientId: "app-1",
      tenantId: "proj-1",
      signal: expect.any(AbortSignal),
    });
    expect(continueButton()).toBeDisabled();
    expect(emailField()).toHaveAttribute("readonly");
    await act(async () => {
      fireEvent.submit(emailField().closest("form")!);
    });
    expect(h.lookup).toHaveBeenCalledTimes(1);
    await act(async () => answer.resolve(NO_MATCH_ANSWER));
  });
});

describe("Lookup outcomes (H3–H8, C4–C6, C13, C15, C16)", () => {
  it("H3: one match -> the redirect line, then one start with its client id and the email as hint", async () => {
    h.lookup.mockResolvedValue(ONE_MATCH);
    renderForm();
    await typeAndContinue();
    const status = await screen.findByRole("status");
    expect(status).toHaveTextContent("Taking you to Selise…");
    expect(h.startSso).toHaveBeenCalledTimes(1);
    expect(h.startSso).toHaveBeenCalledWith({
      provider: "microsoft",
      providerClientId: "ms-a",
      oidcContext: expect.objectContaining({ clientId: "app-1", state: "s1", tenantId: "proj-1" }),
      loginHint: EMAIL,
    });
    // T2: no replace, so Back returns to this page; a typed email records no guard.
    expect(h.startSso.mock.calls[0][0]).not.toHaveProperty("replace");
    expect(sessionStorage.getItem(GUARD_KEY)).toBeNull();
    expect(lastHeading()).toBe("Sign in");
  });

  it("T7: an empty display name falls back to the kind's label in the redirect line", async () => {
    h.lookup.mockResolvedValue({ method: "provider", providers: [{ ...MS_A, displayName: " " }] });
    renderForm();
    await typeAndContinue();
    expect(await screen.findByRole("status")).toHaveTextContent("Taking you to Microsoft…");
  });

  it("C6: a single match whose start fails -> step 2 with the email (the toast is the helper's)", async () => {
    h.lookup.mockResolvedValue(ONE_MATCH);
    h.startSso.mockResolvedValue(false);
    renderForm();
    await typeAndContinue();
    await waitFor(() =>
      expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL),
    );
    expect(screen.queryByText(NO_MATCH)).not.toBeInTheDocument();
  });

  it("H4, H5: several matches -> one button each in lookup order, then the two links", async () => {
    h.lookup.mockResolvedValue({
      method: "provider",
      providers: [
        { ...MS_A, displayName: "Selise HQ" },
        { ...MS_A, displayName: "", clientId: "ms-b" },
        { provider: "google", displayName: "", icon: "google", clientId: "g-1" },
      ],
    });
    h.startSso.mockResolvedValue(false);
    renderForm();
    await typeAndContinue();
    await waitFor(() => expect(lastHeading()).toBe("Choose how to sign in"));
    const buttons = screen
      .getAllByRole("button")
      .filter((b) => b.querySelector("img"))
      .map((b) => b.textContent);
    expect(buttons).toEqual(["Selise HQ", "Microsoft", "Google"]);
    const first = screen.getByRole("button", { name: /Selise HQ/ });
    expect(first).toHaveFocus();
    // Icons are the kind's local images, never the answer's icon field (C15).
    expect(within(first).getByRole("img")).toHaveAttribute(
      "src",
      "/assets/images/social-media-ms.png",
    );
    await act(async () => {
      fireEvent.click(screen.getAllByRole("button").find((b) => b.textContent === "Microsoft")!);
    });
    expect(h.startSso).toHaveBeenCalledWith(
      expect.objectContaining({
        provider: "microsoft",
        providerClientId: "ms-b",
        loginHint: EMAIL,
      }),
    );
    // A failed start keeps the choice view.
    expect(screen.getByRole("button", { name: "Sign in another way" })).toBeInTheDocument();
    expect(sessionStorage.getItem(GUARD_KEY)).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Use a different email" }));
    expect(emailField().value).toBe(EMAIL);
    expect(lastHeading()).toBe("Sign in");
  });

  it("H5: 'Sign in another way' -> step 2 with today's one button per kind", async () => {
    h.lookup.mockResolvedValue({
      method: "provider",
      providers: [MS_A, { ...MS_A, clientId: "ms-b" }],
    });
    renderForm();
    await typeAndContinue();
    fireEvent.click(await screen.findByRole("button", { name: "Sign in another way" }));
    expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL);
    expect(screen.getByTestId("sso-signin")).toHaveAttribute("data-login-hint", EMAIL);
    expect(screen.queryByText(NO_MATCH)).not.toBeInTheDocument();
    expect(lastHeading()).toBeUndefined();
  });

  it("H6: no match with password -> step 2 prefilled, the link, no no-match line, focus on the password", async () => {
    renderForm();
    await typeAndContinue();
    const email = await waitFor(() => {
      const field = document.getElementById("oidc-email") as HTMLInputElement;
      expect(field).toBeInTheDocument();
      return field;
    });
    expect(email.value).toBe(EMAIL);
    expect(email).not.toHaveAttribute("readonly");
    expect(screen.getByRole("button", { name: "Use a different email" })).toBeInTheDocument();
    expect(screen.queryByText(NO_MATCH)).not.toBeInTheDocument();
    expect(document.getElementById("oidc-password")).toHaveFocus();
    expect(lastHeading()).toBeUndefined();
  });

  it("H7, H8: no match with password off -> the no-match line above the buttons, which send the hint", async () => {
    h.loginOption = options({ password: false });
    renderForm();
    await typeAndContinue();
    const message = await screen.findByText(NO_MATCH);
    expect(screen.getByRole("status")).toBe(message);
    const providers = screen.getByTestId("sso-signin");
    expect(providers).toHaveAttribute("data-login-hint", EMAIL);
    expect(
      message.compareDocumentPosition(providers) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(within(providers).getByRole("button")).toHaveFocus();
  });

  it("T4: step 2's buttons send the email field's value when valid, else step 1's email", async () => {
    renderForm();
    await typeAndContinue();
    const field = await waitFor(() => document.getElementById("oidc-email") as HTMLInputElement);
    fireEvent.change(field, { target: { value: "other@selisegroup.com" } });
    expect(screen.getByTestId("sso-signin")).toHaveAttribute(
      "data-login-hint",
      "other@selisegroup.com",
    );
    fireEvent.change(field, { target: { value: "other@" } });
    expect(screen.getByTestId("sso-signin")).toHaveAttribute("data-login-hint", EMAIL);
  });

  it("H5: 'Use a different email' on step 2 -> step 1 with the email as edited, password cleared", async () => {
    renderForm();
    await typeAndContinue();
    const field = await waitFor(() => document.getElementById("oidc-email") as HTMLInputElement);
    fireEvent.change(field, { target: { value: "edited@selisegroup.com" } });
    fireEvent.change(document.getElementById("oidc-password")!, { target: { value: "secret" } });
    fireEvent.click(screen.getByRole("button", { name: "Use a different email" }));
    expect(emailField().value).toBe("edited@selisegroup.com");
    expect(emailField()).toHaveFocus();
    expect(lastHeading()).toBe("Sign in");
    // Back on step 2 later, the password is empty.
    await typeAndContinue();
    await waitFor(() =>
      expect((document.getElementById("oidc-password") as HTMLInputElement).value).toBe(""),
    );
  });

  it("H9: a password sign-in from step 2 posts the edited email exactly as today", async () => {
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      headers: { get: () => "application/json" },
      json: async () => ({ redirect_uri: "https://app.example/cb?code=x" }),
    });
    vi.stubGlobal("fetch", fetchMock);
    renderForm();
    await typeAndContinue();
    const field = await waitFor(() => document.getElementById("oidc-email") as HTMLInputElement);
    fireEvent.change(field, { target: { value: "edited@selisegroup.com" } });
    fireEvent.change(document.getElementById("oidc-password")!, { target: { value: "secret" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /login/i }));
    });
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    const body = JSON.parse(fetchMock.mock.calls[0][1].body as string);
    expect(body).toMatchObject({ username: "edited@selisegroup.com", password: "secret" });
    expect(body).not.toHaveProperty("login_hint");
    vi.unstubAllGlobals();
  });

  it.each([
    ["500", { status: 500, errors: { message: "boom" } }],
    ["400 invalid_client", { status: 400, errors: { error: "invalid_client" } }],
    ["404", { status: 404, errors: {} }],
    [
      "network",
      { status: 500, errors: { general: "Failed to fetch", message: "Failed to fetch" } },
    ],
  ])("C4: lookup failure (%s) -> step 2 prefilled, no no-match line", async (_label, error) => {
    h.lookup.mockRejectedValue(error);
    renderForm();
    await typeAndContinue();
    await waitFor(() =>
      expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL),
    );
    expect(screen.queryByText(NO_MATCH)).not.toBeInTheDocument();
    expect(h.showErrorToast).not.toHaveBeenCalled();
  });

  it("C4: a 200 without a providers array is a failure even with password off", async () => {
    h.loginOption = options({ password: false });
    h.lookup.mockResolvedValue({ method: "provider" });
    renderForm();
    await typeAndContinue();
    await waitFor(() => expect(screen.getByTestId("sso-signin")).toBeInTheDocument());
    expect(screen.queryByText(NO_MATCH)).not.toBeInTheDocument();
  });

  it.each([
    [
      "invalid_request",
      { status: 400, errors: { error: "invalid_request", error_description: "x" } },
    ],
    ["model validation", { status: 400, errors: { errors: { email: ["bad"] } } }],
  ])("C5: %s -> step 1 with the email kept and the invalid-email message", async (_l, error) => {
    h.lookup.mockRejectedValue(error);
    renderForm();
    await typeAndContinue();
    expect(await screen.findByText(INVALID_EMAIL)).toBeInTheDocument();
    expect(emailField().value).toBe(EMAIL);
    expect(emailField()).toHaveAttribute("aria-invalid", "true");
    expect(continueButton()).not.toBeDisabled();
    // Continue works again.
    h.lookup.mockResolvedValue(NO_MATCH_ANSWER);
    await act(async () => {
      fireEvent.click(continueButton());
    });
    expect(h.lookup).toHaveBeenCalledTimes(2);
  });

  it("C13: entries the page cannot render are skipped before deciding one / several / none", async () => {
    h.lookup.mockResolvedValue({
      method: "provider",
      providers: [
        { provider: "facebook", displayName: "FB", clientId: "fb-1" },
        { provider: "google", displayName: "No id" },
        MS_A,
      ],
    });
    renderForm();
    await typeAndContinue();
    expect(await screen.findByRole("status")).toHaveTextContent("Taking you to Selise…");
    expect(h.startSso).toHaveBeenCalledWith(expect.objectContaining({ providerClientId: "ms-a" }));
  });

  it("C15: markup in a display name and in saved texts is shown as text", async () => {
    h.oidcUiConfig = {
      captcha: null,
      template: {
        ...OIDC_UI_TEMPLATE_FIXTURE,
        pages: {
          ...OIDC_UI_TEMPLATE_FIXTURE.pages,
          emailFirst: {
            ...OIDC_UI_TEMPLATE_FIXTURE.pages.emailFirst,
            redirectingMessage: "<i>To</i> {provider}",
          },
        },
      },
    };
    h.lookup.mockResolvedValue({
      method: "provider",
      providers: [{ ...MS_A, displayName: "<b>Selise</b>" }],
    });
    renderForm();
    fireEvent.change(screen.getByLabelText("Work address"), { target: { value: EMAIL } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Next step/ }));
    });
    const status = await screen.findByRole("status");
    expect(status).toHaveTextContent("<i>To</i> <b>Selise</b>");
    expect(status.querySelector("b, i")).toBeNull();
  });

  it("C16: an email longer than 254 characters is looked up but started without a hint", async () => {
    const longEmail = `${"a".repeat(243)}@example.com`;
    expect(longEmail).toHaveLength(255);
    h.lookup.mockResolvedValue(ONE_MATCH);
    renderForm();
    await typeAndContinue(longEmail);
    await waitFor(() => expect(h.startSso).toHaveBeenCalledTimes(1));
    expect(h.lookup).toHaveBeenCalledWith(expect.objectContaining({ email: longEmail }));
    expect(h.startSso.mock.calls[0][0].loginHint).toBeUndefined();
  });

  it("H11: saved texts show on step 1, the choice view, the redirect view and the no-match line", async () => {
    h.oidcUiConfig = { captcha: null, template: OIDC_UI_TEMPLATE_FIXTURE };
    h.lookup.mockResolvedValueOnce({
      method: "provider",
      providers: [MS_A, { ...MS_A, clientId: "ms-b" }],
    });
    renderForm();
    expect(lastHeading()).toBe("Test email first");
    fireEvent.change(screen.getByLabelText("Work address"), { target: { value: EMAIL } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Next step/ }));
    });
    expect(await screen.findByRole("button", { name: "Other ways" })).toBeInTheDocument();
    expect(lastHeading()).toBe("Pick your sign-in");
    fireEvent.click(screen.getByRole("button", { name: "Change address" }));

    h.lookup.mockResolvedValueOnce(ONE_MATCH);
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Next step/ }));
    });
    expect(await screen.findByRole("status")).toHaveTextContent("Off to Selise now");
  });

  it("H11: the saved no-match line shows with password off", async () => {
    h.oidcUiConfig = { captcha: null, template: OIDC_UI_TEMPLATE_FIXTURE };
    h.loginOption = options({ password: false });
    renderForm();
    fireEvent.change(screen.getByLabelText("Work address"), { target: { value: EMAIL } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Next step/ }));
    });
    expect(await screen.findByText("No company sign-in matched.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Change address" })).toBeInTheDocument();
  });

  it("H13, C12: password off with two entries of one kind shows step 1 and starts nothing by itself", async () => {
    h.loginOption = options({
      password: false,
      ssoInfo: [
        { provider: "microsoft", clientId: "ms-a" },
        { provider: "microsoft", clientId: "ms-b" },
      ],
    });
    renderForm({ autoStartSingleProvider: true });
    expect(emailField()).toBeInTheDocument();
    await act(async () => {
      await Promise.resolve();
    });
    expect(h.startSso).not.toHaveBeenCalled();
    expect(screen.queryByTestId("oidc-auto-start")).not.toBeInTheDocument();
  });

  it("C12: no auto-start on step 2 either", async () => {
    h.loginOption = options({
      password: false,
      ssoInfo: [{ provider: "microsoft", clientId: "ms-a" }],
    });
    renderForm({ autoStartSingleProvider: true });
    await typeAndContinue();
    await waitFor(() => expect(screen.getByTestId("sso-signin")).toBeInTheDocument());
    expect(h.startSso).not.toHaveBeenCalled();
    expect(screen.getByTestId("sso-signin")).toHaveAttribute("data-login-hint", EMAIL);
  });
});

describe("login_hint from /authorize (H10, C7–C11, C14)", () => {
  it("H10: a valid hint skips step 1, is looked up once and its single match starts with the guard recorded", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm({ loginHint: ` ${EMAIL}` });
    expect(screen.getByTestId("oidc-login-form-skeleton")).toBeInTheDocument();
    expect(document.getElementById("oidc-email-first")).not.toBeInTheDocument();
    expect(h.lookup).toHaveBeenCalledTimes(1);
    expect(h.lookup).toHaveBeenCalledWith(expect.objectContaining({ email: EMAIL }));
    await act(async () => answer.resolve(ONE_MATCH));
    expect(sessionStorage.getItem(GUARD_KEY)).toBe(GUARD);
    expect(h.startSso).toHaveBeenCalledTimes(1);
    expect(h.startSso).toHaveBeenCalledWith(expect.objectContaining({ loginHint: EMAIL }));
    expect(screen.getByRole("status")).toHaveTextContent("Taking you to Selise…");
  });

  it("H10: a hint with no match and password allowed -> step 2 prefilled", async () => {
    renderForm({ loginHint: EMAIL });
    await waitFor(() =>
      expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL),
    );
    expect(sessionStorage.getItem(GUARD_KEY)).toBeNull();
  });

  it("C8: the same request again (guard set) -> step 1 with the hint, no lookup, no start; Continue works", async () => {
    sessionStorage.setItem(GUARD_KEY, GUARD);
    h.lookup.mockResolvedValue(ONE_MATCH);
    renderForm({ loginHint: EMAIL });
    expect(emailField().value).toBe(EMAIL);
    expect(h.lookup).not.toHaveBeenCalled();
    expect(h.startSso).not.toHaveBeenCalled();
    await act(async () => {
      fireEvent.click(continueButton());
    });
    expect(h.lookup).toHaveBeenCalledTimes(1);
    await waitFor(() => expect(h.startSso).toHaveBeenCalledTimes(1));
  });

  it.each(["not-an-email", "", "rafi@"])(
    "C7: an invalid hint (%j) is ignored: step 1, empty field, no lookup",
    (hint) => {
      renderForm({ loginHint: hint });
      expect(emailField().value).toBe("");
      expect(h.lookup).not.toHaveBeenCalled();
    },
  );

  it("C10: an arrival error shows today's dialog over step 1 with the hint, no lookup or start", () => {
    renderForm({ loginHint: EMAIL, initialError: "E2E error" });
    expect(screen.getByRole("alertdialog")).toHaveTextContent("E2E error");
    expect(emailField().value).toBe(EMAIL);
    expect(h.lookup).not.toHaveBeenCalled();
    expect(h.startSso).not.toHaveBeenCalled();
  });

  it("C9: with sessionStorage blocked the hint still starts once and nothing throws", async () => {
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    h.lookup.mockResolvedValue(ONE_MATCH);
    const { rerender } = renderForm({ loginHint: EMAIL });
    await waitFor(() => expect(h.startSso).toHaveBeenCalledTimes(1));
    rerender(
      <MemoryRouter>
        <OidcLoginForm
          clientId="app-1"
          redirectUri="https://app.example/cb"
          tenantId="proj-1"
          state="s1"
          nonce="n1"
          loginHint={EMAIL}
        />
      </MemoryRouter>,
    );
    await act(async () => {
      await Promise.resolve();
    });
    expect(h.lookup).toHaveBeenCalledTimes(1);
    expect(h.startSso).toHaveBeenCalledTimes(1);
  });

  it("C11, P2, P3: under StrictMode the hint is looked up once and started once", async () => {
    h.lookup.mockResolvedValue(ONE_MATCH);
    renderForm({ loginHint: EMAIL }, { strict: true });
    await waitFor(() => expect(h.startSso).toHaveBeenCalledTimes(1));
    await act(async () => {
      await Promise.resolve();
    });
    expect(h.lookup).toHaveBeenCalledTimes(1);
    expect(h.startSso).toHaveBeenCalledTimes(1);
    const signal = h.lookup.mock.calls[0][0].signal as AbortSignal;
    expect(signal.aborted).toBe(false);
  });

  it("C14: the email stays out of storage, the URL, links and console output", async () => {
    const consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    const consoleLog = vi.spyOn(console, "log").mockImplementation(() => {});
    h.signUpSetting = { isSignUpEnable: true };
    h.lookup.mockRejectedValueOnce({ status: 503, errors: {} });
    const { container } = renderForm({ loginHint: EMAIL });
    await waitFor(() =>
      expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL),
    );
    fireEvent.click(screen.getByRole("button", { name: "Use a different email" }));
    await typeAndContinue("someone@selisegroup.com");
    await waitFor(() => expect(document.getElementById("oidc-email")).toBeInTheDocument());

    for (const value of storedValues()) {
      expect(value).not.toContain("selisegroup.com");
    }
    expect(window.location.href).not.toContain("selisegroup.com");
    for (const link of Array.from(container.querySelectorAll("a"))) {
      expect(link.getAttribute("href") ?? "").not.toContain("selisegroup");
      expect(link.getAttribute("href") ?? "").not.toContain("login_hint");
    }
    const logged = JSON.stringify([...consoleError.mock.calls, ...consoleLog.mock.calls]);
    expect(logged).not.toContain("selisegroup.com");
  });
});

describe("Lookup time limit (D20: P5, H14, C20–C22)", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval"] });
  });

  const advance = (ms: number) =>
    act(async () => {
      await vi.advanceTimersByTimeAsync(ms);
    });

  it("C20, P5: no answer -> busy until 9 999 ms, step 2 with the email at 10 000 ms, request aborted", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm();
    await typeAndContinue();
    const signal = h.lookup.mock.calls[0][0].signal as AbortSignal;
    await advance(9_999);
    expect(continueButton()).toBeDisabled();
    expect(document.getElementById("oidc-email")).not.toBeInTheDocument();
    expect(signal.aborted).toBe(false);
    await advance(1);
    expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL);
    expect(screen.queryByText(NO_MATCH)).not.toBeInTheDocument();
    expect(signal.aborted).toBe(true);
  });

  it("C20: a one-match answer after the limit changes nothing", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm();
    await typeAndContinue();
    await advance(10_001);
    await act(async () => answer.resolve(ONE_MATCH));
    expect(h.startSso).not.toHaveBeenCalled();
    expect(document.getElementById("oidc-email")).toBeInTheDocument();
    expect(screen.queryByText("Taking you to Selise…")).not.toBeInTheDocument();
  });

  it.each([
    ["a 500", { status: 500, errors: {} }],
    ["an AbortError", new DOMException("The operation was aborted.", "AbortError")],
    ["invalid_request", { status: 400, errors: { error: "invalid_request" } }],
  ])("C20: %s after the limit changes nothing and shows no toast", async (_l, error) => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm();
    await typeAndContinue();
    await advance(10_000);
    await act(async () => answer.reject(error));
    expect(h.showErrorToast).not.toHaveBeenCalled();
    expect(document.getElementById("oidc-email")).toBeInTheDocument();
    expect(screen.queryByText(INVALID_EMAIL)).not.toBeInTheDocument();
  });

  it("H14: an answer at 9 999 ms is applied, its timer cleared, and the request never aborted", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm();
    await typeAndContinue();
    const signal = h.lookup.mock.calls[0][0].signal as AbortSignal;
    await advance(9_999);
    await act(async () => answer.resolve(ONE_MATCH));
    expect(h.startSso).toHaveBeenCalledTimes(1);
    await advance(10_001);
    expect(h.startSso).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("status")).toHaveTextContent("Taking you to Selise…");
    expect(document.getElementById("oidc-email")).not.toBeInTheDocument();
    expect(signal.aborted).toBe(false);
  });

  it("C21: a hint lookup with no answer -> skeleton, then step 2 with the hint; no guard; late match ignored", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    renderForm({ loginHint: EMAIL });
    expect(screen.getByTestId("oidc-login-form-skeleton")).toBeInTheDocument();
    await advance(9_999);
    expect(screen.getByTestId("oidc-login-form-skeleton")).toBeInTheDocument();
    await advance(1);
    expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(EMAIL);
    expect(sessionStorage.getItem(GUARD_KEY)).toBeNull();
    await act(async () => answer.resolve(ONE_MATCH));
    expect(h.startSso).not.toHaveBeenCalled();
    expect(sessionStorage.getItem(GUARD_KEY)).toBeNull();
  });

  it("C22: after a timed-out lookup only the new lookup's answer counts, under its own limit", async () => {
    const first = deferred<unknown>();
    const second = deferred<unknown>();
    h.lookup.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    renderForm();
    await typeAndContinue();
    await advance(10_000);
    fireEvent.click(screen.getByRole("button", { name: "Use a different email" }));
    await typeAndContinue("second@selisegroup.com");
    expect(h.lookup).toHaveBeenCalledTimes(2);
    // The first lookup's late one-match answer arrives while the second is pending.
    await act(async () => first.resolve(ONE_MATCH));
    expect(h.startSso).not.toHaveBeenCalled();
    expect(continueButton()).toBeDisabled();
    await advance(9_999);
    expect(continueButton()).toBeDisabled();
    await act(async () => second.resolve(NO_MATCH_ANSWER));
    expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(
      "second@selisegroup.com",
    );
    await advance(10_000);
    expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(
      "second@selisegroup.com",
    );
    expect(h.startSso).not.toHaveBeenCalled();
  });

  it("C22: the new lookup's own timer still gives up after 10 s", async () => {
    const first = deferred<unknown>();
    const second = deferred<unknown>();
    h.lookup.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    renderForm();
    await typeAndContinue();
    await advance(10_000);
    fireEvent.click(screen.getByRole("button", { name: "Use a different email" }));
    await typeAndContinue("second@selisegroup.com");
    const secondSignal = h.lookup.mock.calls[1][0].signal as AbortSignal;
    await advance(10_000);
    expect(secondSignal.aborted).toBe(true);
    expect((document.getElementById("oidc-email") as HTMLInputElement).value).toBe(
      "second@selisegroup.com",
    );
  });

  it("unmount while pending: timer cleared, request aborted, nothing applied", async () => {
    const answer = deferred<unknown>();
    h.lookup.mockReturnValue(answer.promise);
    const view = renderForm();
    const beforeLookup = vi.getTimerCount();
    await typeAndContinue();
    const signal = h.lookup.mock.calls[0][0].signal as AbortSignal;
    expect(vi.getTimerCount()).toBe(beforeLookup + 1);
    view.unmount();
    const afterUnmount = vi.getTimerCount();
    await act(async () => {
      await Promise.resolve();
    });
    // The lookup's own 10 s timer is gone (other components clear theirs on unmount).
    expect(vi.getTimerCount()).toBe(afterUnmount - 1);
    expect(signal.aborted).toBe(true);
    await advance(20_000);
    await act(async () => answer.resolve(ONE_MATCH));
    expect(h.startSso).not.toHaveBeenCalled();
  });
});
