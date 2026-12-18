import { type Page, type Route, type TestInfo } from "@playwright/test";
import { test, expect } from "../../support/test-base";

/**
 * The IAM login page's email step: blocks-iam#754 (S2 of story blocks-os#409), spec section 10.
 *
 * Anonymous and write-free (D18). The page carries no session, and every answer that decides the
 * outcome is intercepted with page.route. That covers the template, the sign-up setting, the
 * login options, the email lookup and the provider start, plus the provider pages and the
 * application callback. This proves the page's requests, rendering and navigation on the
 * deployed build, not the server's logic: #753's tests and the console's AC16 run (S3) cover that.
 *
 * Nothing reaches dev that could write. A catch-all route, registered first so that every
 * specific route below wins over it, records and aborts any other non-GET request to an /api/
 * path. Each test ends by asserting that list is empty for IAM's own origin.
 */

const TENANT = "e2e-tenant";
const CLIENT = "e2e-client";
const EMAIL = "rafi@selisegroup.com";
const LOOKUP_PATH = "/api/auth/login-options/by-email";
const OIDC_LOGIN_PATH = "/api/oidc/login";
const NO_MATCH_TEXT = "We couldn't find a company sign-in for this email. Choose how to sign in.";
const LONG_NAME = "Selise Digital Platforms Group Headquarters Single Sign-On X"; // 60 characters

type Json = Record<string, unknown>;
type LookupAnswer = { status?: number; body: Json } | "hold";

const MS = (displayName: string, clientId: string) => ({
  provider: "microsoft",
  displayName,
  icon: "microsoft",
  clientId,
});
const GOOGLE = (displayName: string, clientId: string) => ({
  provider: "google",
  displayName,
  icon: "google",
  clientId,
});

const ONE_MATCH = { method: "provider", providers: [MS("Selise", "e2e-ms-a")] };
const NO_MATCH = { method: "password", providers: [] };

const loginOptions = ({
  password = true,
  emailFirst = true,
  ssoInfo = [
    { provider: "microsoft", clientId: "e2e-ms-a" },
    { provider: "microsoft", clientId: "e2e-ms-b" },
    { provider: "google", clientId: "e2e-g" },
  ],
}: { password?: boolean; emailFirst?: boolean; ssoInfo?: Json[] } = {}) => ({
  allowedGrantTypes: password ? ["authorization_code", "password"] : ["authorization_code"],
  ssoInfo,
  signIn: {
    embedded: { password, social: true },
    oidc: { password, social: true, emailFirst },
  },
});

// Module-level dispatcher state (config: workers: 1), reset in beforeEach.
let template: Json = {};
let optionsBody: Json = loginOptions();
let lookupAnswer: LookupAnswer = { body: NO_MATCH };
let lookupRequests: { url: string; headers: Record<string, string>; body: Json }[] = [];
let heldLookups: Route[] = [];
let oidcLoginBodies: Json[] = [];
let holdProviderStart = false;
let heldStarts: Route[] = [];
let blockedWrites: { origin: string; method: string; url: string }[] = [];

const fulfillJson = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });

/** The provider's authorization URL, carrying the start's login_hint as IAM appends it. */
const answerProviderStart = (route: Route, body: Json) => {
  const hint = typeof body.login_hint === "string" ? body.login_hint : "";
  const authorizationUrl =
    "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?client_id=e2e-ms&state=e2e" +
    (hint ? `&login_hint=${encodeURIComponent(hint)}` : "");
  return fulfillJson(route, { authorizationUrl });
};

const loginUrl = (state: string, extra = "") =>
  `/oidc/login?client_id=${CLIENT}&tenant_id=${TENANT}` +
  `&redirect_uri=${encodeURIComponent("https://example.com/cb")}` +
  `&response_type=code&scope=openid&state=${state}&nonce=n1${extra}`;

/** A state per test, so the once-per-request guard of one test never touches another. */
const uniqueState = (testInfo: TestInfo) =>
  `e2e-${testInfo.testId}-${testInfo.retry}-${Date.now()}`.replace(/[^\w-]/g, "");

const emailStepField = (page: Page) => page.locator("#oidc-email-first");
const continueButton = (page: Page) => page.getByRole("button", { name: "Continue" });
const heading = (page: Page) => page.locator("h1");

const submitEmail = async (page: Page, email = EMAIL) => {
  await emailStepField(page).fill(email);
  await continueButton(page).click();
};

const providerButtons = (page: Page) => page.locator("button:has(img)");

const screenshot = async (page: Page, testInfo: TestInfo, name: string) => {
  await page.mouse.move(0, 0);
  // outputPath() lands in the run's --output directory, never in the repository.
  const path = testInfo.outputPath(`${name}.png`);
  await page.screenshot({ path, fullPage: true, animations: "disabled" });
  await testInfo.attach(name, { path, contentType: "image/png" });
};

/** The stubbed provider page (exact host, not a pattern that could match elsewhere in a URL). */
const isProviderUrl = (url: URL) => url.host === "login.microsoftonline.com";
/** The stubbed application callback with the code the stubbed login returned. */
const isAppCallbackUrl = (url: URL) =>
  url.origin === "https://example.com" &&
  url.pathname === "/cb" &&
  url.searchParams.get("code") === "x";

test.describe("IAM login page email step (blocks-iam#754)", () => {
  // Anonymous: the page must show the login form, not a signed-in session.
  test.use({ storageState: { cookies: [], origins: [] } });

  test.beforeEach(async ({ page }) => {
    template = {};
    optionsBody = loginOptions();
    lookupAnswer = { body: NO_MATCH };
    lookupRequests = [];
    heldLookups = [];
    oidcLoginBodies = [];
    holdProviderStart = false;
    heldStarts = [];
    blockedWrites = [];

    // Registered first, so every specific route below wins over it (D18): reads pass through,
    // any other write is recorded and aborted before it leaves the browser.
    await page.route("**/api/**", async (route) => {
      const request = route.request();
      if (request.method() === "GET" || request.method() === "OPTIONS") return route.fallback();
      const url = new URL(request.url());
      blockedWrites.push({ origin: url.origin, method: request.method(), url: url.pathname });
      await route.abort();
    });

    await page.route("**/api/idp/oidc-ui-config*", (route) =>
      fulfillJson(route, { captcha: null, template }),
    );
    await page.route("**/api/iam/signup-settings*", (route) =>
      fulfillJson(route, {
        isSignUpEnable: true,
        isEmailPasswordSignUpEnabled: true,
        isSSoSignUpEnabled: false,
      }),
    );
    await page.route("**/api/auth/login-options*", (route) => fulfillJson(route, optionsBody));
    // After login-options*, so it wins for the lookup path.
    await page.route(`**${LOOKUP_PATH}`, async (route) => {
      const request = route.request();
      lookupRequests.push({
        url: request.url(),
        headers: request.headers(),
        body: (request.postDataJSON() ?? {}) as Json,
      });
      if (lookupAnswer === "hold") {
        heldLookups.push(route);
        return;
      }
      await fulfillJson(route, lookupAnswer.body, lookupAnswer.status ?? 200);
    });
    // Provider starts (body carries provider) and password sign-in (body carries username).
    await page.route(`**${OIDC_LOGIN_PATH}`, async (route) => {
      const body = (route.request().postDataJSON() ?? {}) as Json;
      oidcLoginBodies.push(body);
      if (typeof body.username === "string") {
        return fulfillJson(route, { redirect_uri: "https://example.com/cb?code=x" });
      }
      if (holdProviderStart) {
        heldStarts.push(route);
        return;
      }
      await answerProviderStart(route, body);
    });
    const htmlStub = (title: string) => (route: Route) =>
      route.fulfill({
        status: 200,
        contentType: "text/html",
        body: `<!doctype html><title>${title}</title>`,
      });
    await page.route("https://login.microsoftonline.com/**", htmlStub("provider"));
    await page.route("https://accounts.google.com/**", htmlStub("provider"));
    await page.route("https://example.com/**", htmlStub("app"));
  });

  test.afterEach(async ({ page, baseURL }) => {
    const pageOrigin = new URL(baseURL ?? "http://localhost").origin;
    await page.unrouteAll({ behavior: "ignoreErrors" });
    // Nothing was written on dev (D18).
    expect(blockedWrites.filter((w) => w.origin === pageOrigin)).toEqual([]);
  });

  const providerStarts = () => oidcLoginBodies.filter((b) => typeof b.provider === "string");

  test("Steps 1–3: switch off, step 1, invalid email (C1, H1, C3)", async ({ page }, testInfo) => {
    await test.step("1. Off: today's page, no lookup (C1)", async () => {
      optionsBody = loginOptions({ emailFirst: false });
      await page.goto(loginUrl(uniqueState(testInfo), `&login_hint=${encodeURIComponent(EMAIL)}`));
      await expect(page.locator("#oidc-email")).toBeVisible();
      await expect(page.locator("#oidc-password")).toBeVisible();
      await expect(page.locator("#oidc-email")).toHaveValue("");
      await expect(emailStepField(page)).toHaveCount(0);
      expect(lookupRequests).toHaveLength(0);
    });

    await test.step("2. Step 1: heading, field, Continue, sign-up link; nothing else (H1)", async () => {
      optionsBody = loginOptions();
      await page.goto(loginUrl(uniqueState(testInfo)));
      await expect(heading(page)).toHaveText(/^Sign\s*in$/);
      await expect(page.getByLabel("Email")).toBeVisible();
      await expect(continueButton(page)).toBeVisible();
      await expect(page.getByRole("link", { name: /create an account/i })).toBeVisible();
      await expect(page.locator("#oidc-password")).toHaveCount(0);
      await expect(providerButtons(page)).toHaveCount(0);
      await expect(page.getByText(/sign in with/i)).toHaveCount(0);
      await expect(emailStepField(page)).toBeFocused();
    });

    await test.step("3. Invalid: inline error, no lookup (C3)", async () => {
      await submitEmail(page, "rafi@");
      await expect(page.getByText("Invalid email address")).toBeVisible();
      expect(lookupRequests).toHaveLength(0);
    });
  });

  test("Step 4: one match goes to the provider with login_hint (H2, H3, AC12)", async ({
    page,
  }, testInfo) => {
    lookupAnswer = { body: ONE_MATCH };
    holdProviderStart = true;
    await page.goto(loginUrl(uniqueState(testInfo)));
    await submitEmail(page);

    await test.step("Redirect line, one lookup with the project key, email only in the body", async () => {
      await expect(page.getByRole("status")).toHaveText("Taking you to Selise…");
      expect(lookupRequests).toHaveLength(1);
      expect(lookupRequests[0].headers["x-blocks-key"]).toBe(TENANT);
      expect(lookupRequests[0].body).toEqual({ email: EMAIL, client_id: CLIENT });
      expect(lookupRequests[0].url).not.toContain("rafi");
      expect(new URL(lookupRequests[0].url).search).toBe("");
    });

    await test.step("Start with provider_client_id and login_hint; the browser reaches the provider", async () => {
      await expect.poll(() => heldStarts.length).toBe(1);
      const providerPage = page.waitForURL(isProviderUrl);
      holdProviderStart = false;
      await answerProviderStart(heldStarts[0], providerStarts()[0]);
      await providerPage;
      expect(providerStarts()).toHaveLength(1);
      expect(providerStarts()[0]).toMatchObject({
        provider: "microsoft",
        provider_client_id: "e2e-ms-a",
        login_hint: EMAIL,
        client_id: CLIENT,
      });
      expect(page.url()).toContain("login_hint=rafi%40selisegroup.com");
    });
  });

  test("Step 5: several matches, by name and in order (H4, H5)", async ({ page }, testInfo) => {
    lookupAnswer = {
      body: {
        method: "provider",
        providers: [MS("Selise HQ", "e2e-ms-a"), MS("", "e2e-ms-b"), GOOGLE("", "e2e-g")],
      },
    };
    const url = loginUrl(uniqueState(testInfo));
    await page.goto(url);
    await submitEmail(page);

    await test.step("Buttons Selise HQ, Microsoft, Google; the second starts its own entry (H4)", async () => {
      await expect(heading(page)).toHaveText(/Choose\s*how\s*to\s*sign\s*in/);
      await expect(providerButtons(page)).toHaveText(["Selise HQ", "Microsoft", "Google"]);
      const providerPage = page.waitForURL(isProviderUrl);
      await providerButtons(page).nth(1).click();
      await providerPage;
      expect(providerStarts()[0]).toMatchObject({
        provider_client_id: "e2e-ms-b",
        login_hint: EMAIL,
      });
    });

    await test.step("Sign in another way: one button per kind; Use a different email (H5)", async () => {
      await page.goto(url);
      await submitEmail(page);
      await page.getByRole("button", { name: "Sign in another way" }).click();
      await expect(page.locator("#oidc-email")).toHaveValue(EMAIL);
      await expect(providerButtons(page)).toHaveCount(2);
      await page.getByRole("button", { name: "Use a different email" }).click();
      await expect(emailStepField(page)).toHaveValue(EMAIL);
    });
  });

  test("Step 6: no match with password; password sign-in as today (H6, H9)", async ({
    page,
  }, testInfo) => {
    await page.goto(loginUrl(uniqueState(testInfo)));
    await submitEmail(page);
    await expect(page.locator("#oidc-email")).toHaveValue(EMAIL);
    await expect(page.getByRole("button", { name: "Use a different email" })).toBeVisible();
    await expect(page.getByText(NO_MATCH_TEXT)).toHaveCount(0);

    await page.locator("#oidc-password").fill("not-a-real-password");
    const callback = page.waitForURL(isAppCallbackUrl);
    await page.getByRole("button", { name: /log\s*in/i }).click();
    await callback;
    const passwordPost = oidcLoginBodies.find((b) => typeof b.username === "string");
    expect(passwordPost?.username).toBe(EMAIL);
    expect(passwordPost).not.toHaveProperty("login_hint");
  });

  test("Step 7: no match with password off; the buttons send the hint (H7, H8)", async ({
    page,
  }, testInfo) => {
    optionsBody = loginOptions({ password: false });
    await page.goto(loginUrl(uniqueState(testInfo)));
    await submitEmail(page);
    await expect(page.getByText(NO_MATCH_TEXT)).toBeVisible();
    await expect(providerButtons(page)).toHaveCount(2);
    const providerPage = page.waitForURL(isProviderUrl);
    await providerButtons(page).filter({ hasText: "Google" }).click();
    await providerPage;
    expect(providerStarts()[0]).toMatchObject({ provider: "google", login_hint: EMAIL });
  });

  test("Step 8: a failed lookup goes to step 2 with the email (C4)", async ({ page }, testInfo) => {
    lookupAnswer = { status: 500, body: { error: "server_error" } };
    await page.goto(loginUrl(uniqueState(testInfo)));
    await submitEmail(page);
    await expect(page.locator("#oidc-email")).toHaveValue(EMAIL);
    await expect(page.getByText(NO_MATCH_TEXT)).toHaveCount(0);
  });

  test("Step 9: login_hint skips step 1 once per sign-in request (H10, C8, C7)", async ({
    page,
  }, testInfo) => {
    lookupAnswer = { body: ONE_MATCH };
    const url = loginUrl(uniqueState(testInfo), `&login_hint=${encodeURIComponent(EMAIL)}`);

    await test.step("Hint looked up without step 1; the provider is reached (H10)", async () => {
      const providerPage = page.waitForURL(isProviderUrl);
      await page.goto(url);
      await providerPage;
      expect(lookupRequests).toHaveLength(1);
      expect(lookupRequests[0].body).toEqual({ email: EMAIL, client_id: CLIENT });
      expect(providerStarts()[0]).toMatchObject({ login_hint: EMAIL });
    });

    await test.step("Back: step 1 with the hint, no second lookup or start (C8)", async () => {
      await page.goBack();
      await expect(emailStepField(page)).toHaveValue(EMAIL);
      expect(lookupRequests).toHaveLength(1);
      expect(providerStarts()).toHaveLength(1);
    });

    await test.step("An invalid hint is ignored (C7)", async () => {
      await page.goto(loginUrl(uniqueState(testInfo), "&login_hint=not-an-email"));
      await expect(emailStepField(page)).toHaveValue("");
      expect(lookupRequests).toHaveLength(1);
    });
  });

  test("Step 10: an arrival error shows its dialog over step 1, no lookup (C10)", async ({
    page,
  }, testInfo) => {
    await page.goto(
      loginUrl(
        uniqueState(testInfo),
        `&login_hint=${encodeURIComponent(EMAIL)}&error_description=E2E%20error`,
      ),
    );
    await expect(page.getByRole("alertdialog")).toContainText("E2E error");
    await expect(emailStepField(page)).toHaveValue(EMAIL);
    expect(lookupRequests).toHaveLength(0);
    expect(providerStarts()).toHaveLength(0);
  });

  test("Step 11: password off with two entries of one kind shows step 1, no auto-start (H13, C12)", async ({
    page,
  }, testInfo) => {
    optionsBody = loginOptions({
      password: false,
      ssoInfo: [
        { provider: "microsoft", clientId: "e2e-ms-a" },
        { provider: "microsoft", clientId: "e2e-ms-b" },
      ],
    });
    await page.goto(loginUrl(uniqueState(testInfo)));
    await expect(emailStepField(page)).toBeVisible();
    await page.waitForLoadState("networkidle");
    expect(oidcLoginBodies).toHaveLength(0);
  });

  test("Step 12: saved texts show in every view (H11)", async ({ page }, testInfo) => {
    template = {
      pages: {
        emailFirst: {
          heading: "E2E heading",
          emailLabel: "E2E email",
          continueButton: "E2E continue",
          providerChoiceHeading: "E2E choose",
          redirectingMessage: "E2E to {provider}",
          signInAnotherWayLink: "E2E another way",
          useDifferentEmailLink: "E2E different email",
          noMatchMessage: "E2E no match",
        },
      },
    };
    optionsBody = loginOptions({ password: false });
    lookupAnswer = {
      body: { method: "provider", providers: [MS("A", "e2e-ms-a"), MS("B", "e2e-ms-b")] },
    };
    await page.goto(loginUrl(uniqueState(testInfo)));
    await expect(heading(page)).toHaveText(/E2E\s*heading/);
    await page.getByLabel("E2E email").fill(EMAIL);
    await page.getByRole("button", { name: "E2E continue" }).click();
    await expect(heading(page)).toHaveText(/E2E\s*choose/);
    await page.getByRole("button", { name: "E2E different email" }).click();

    lookupAnswer = { body: NO_MATCH };
    await page.getByRole("button", { name: "E2E continue" }).click();
    await expect(page.getByText("E2E no match")).toBeVisible();
    await page.getByRole("button", { name: "E2E different email" }).click();

    lookupAnswer = { body: ONE_MATCH };
    holdProviderStart = true;
    await page.getByRole("button", { name: "E2E continue" }).click();
    await expect(page.getByRole("status")).toHaveText("E2E to Selise");
  });

  test("Step 13: screenshots of the four views (section 4.4)", async ({ page }, testInfo) => {
    const views = [
      { width: 1440, height: 900, scheme: "light" as const },
      { width: 390, height: 844, scheme: "dark" as const },
    ];
    for (const { width, height, scheme } of views) {
      const size = `${width}x${height}-${scheme}`;
      await page.setViewportSize({ width, height });
      await page.emulateMedia({ colorScheme: scheme });

      optionsBody = loginOptions({ password: false });
      await page.goto(loginUrl(uniqueState(testInfo)));
      await expect(emailStepField(page)).toBeVisible();
      await screenshot(page, testInfo, `step1-${size}`);

      lookupAnswer = {
        body: {
          method: "provider",
          providers: [MS(LONG_NAME, "e2e-ms-a"), MS("", "e2e-ms-b"), GOOGLE("", "e2e-g")],
        },
      };
      await submitEmail(page);
      const longButton = providerButtons(page).filter({ hasText: LONG_NAME });
      await expect(longButton).toBeVisible();
      // The long name wraps inside the card instead of being cut off.
      const fits = await longButton.evaluate((b) => b.scrollWidth <= b.clientWidth + 1);
      expect(fits).toBe(true);
      await screenshot(page, testInfo, `choice-${size}`);

      await page.getByRole("button", { name: "Use a different email" }).click();
      lookupAnswer = { body: NO_MATCH };
      await continueButton(page).click();
      await expect(page.getByText(NO_MATCH_TEXT)).toBeVisible();
      await screenshot(page, testInfo, `step2-no-match-${size}`);

      await page.getByRole("button", { name: "Use a different email" }).click();
      lookupAnswer = { body: ONE_MATCH };
      holdProviderStart = true;
      await continueButton(page).click();
      await expect(page.getByRole("status")).toHaveText("Taking you to Selise…");
      await screenshot(page, testInfo, `redirect-${size}`);
      holdProviderStart = false;
      for (const route of heldStarts.splice(0)) await route.abort().catch(() => undefined);
    }
  });

  test("Step 14: a lookup that does not answer is given up after 10 s (C20, P5)", async ({
    page,
  }, testInfo) => {
    test.setTimeout(60_000);
    lookupAnswer = "hold";
    await page.goto(loginUrl(uniqueState(testInfo)));
    const urlBefore = page.url();
    await submitEmail(page);
    const sentAt = Date.now();

    await test.step("Still busy after 9 s", async () => {
      await page.waitForTimeout(Math.max(0, 9_000 - (Date.now() - sentAt)));
      await expect(continueButton(page)).toBeDisabled();
      await expect(page.locator("#oidc-email")).toHaveCount(0);
    });

    await test.step("Step 2 with the email within 13 s, no no-match line", async () => {
      await expect(page.locator("#oidc-email")).toHaveValue(EMAIL, {
        timeout: Math.max(1, 13_000 - (Date.now() - sentAt)),
      });
      await expect(page.getByText(NO_MATCH_TEXT)).toHaveCount(0);
    });

    await test.step("A late one-match answer changes nothing", async () => {
      expect(heldLookups).toHaveLength(1);
      try {
        await fulfillJson(heldLookups[0], ONE_MATCH);
      } catch {
        // The page aborted the request; Playwright may refuse to answer it.
      }
      await page.waitForTimeout(2_000);
      await expect(page.locator("#oidc-email")).toHaveValue(EMAIL);
      expect(providerStarts()).toHaveLength(0);
      expect(page.url()).toBe(urlBefore);
      expect(lookupRequests).toHaveLength(1);
    });
  });
});
