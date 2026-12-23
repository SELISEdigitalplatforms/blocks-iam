import { type Browser, type Page, type Response, type Route } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { e2eBaseUrl, e2eCredentials } from "../../support/env";
import { resetE2eFailedLogins } from "../../support/e2e-account";
import { resolveTenantId } from "../../support/iam-api";

/**
 * blocks-iam#781 (SPEC36): password sign-in must not reveal which emails have accounts.
 *
 * Steps 1-2 compare the real answers for a made-up email and the shared E2E account on dev
 * (captcha off there): same status, same body, same response header names. The shared account gets
 * exactly two wrong passwords in this file, below the lock threshold of 5, and its failed-login
 * counter is reset afterwards (D14: the account is never locked).
 *
 * Steps 3-5 mock the hosted page's captcha config to prove the rendering only (H11, C16). Locking,
 * the ladder, captcha enforcement, the lock notice and timing are proven by the server tests.
 */

const WRONG_PASSWORD = "Wrong-Pass-1!";
const RECAPTCHA_TEST_KEY = "6LeIxAcTAAAAAJcZVRqyHh71UMIEGNQ_MXjiZKhI";
const HCAPTCHA_TEST_KEY = "10000000-ffff-ffff-ffff-000000000001";
const INVALID_CREDENTIALS = { error: "invalid_credentials" };
const INVALID_USERNAME_PASSWORD = {
  error: "invalid_username_password",
  error_description: "Invalid username or password",
  redirect_url: null,
};

/** Header names that differ per response by nature, left out of the comparison. */
const VOLATILE_HEADERS = new Set([
  "date",
  "x-request-id",
  "request-id",
  "x-correlation-id",
  "traceparent",
]);

const ghostEmail = () => `e2e-ghost-${Date.now()}@yopmail.com`;

const headerNames = (headers: Record<string, string>) =>
  Object.keys(headers)
    .map((name) => name.toLowerCase())
    .filter((name) => !VOLATILE_HEADERS.has(name))
    .sort();

type Answer = { status: number; body: unknown; headers: string[] };

const loginCta = (page: Page) => page.getByRole("button", { name: "Log in to your account" });
const emailField = (page: Page) =>
  page.locator("#oidc-email").or(page.getByRole("textbox", { name: "Work Email" }));
const passwordField = (page: Page) =>
  page.locator("#oidc-password").or(page.getByRole("textbox", { name: "Password" }));
const loginButton = (page: Page) => page.getByRole("button", { name: "Login", exact: true });
const captchaFrame = (page: Page) =>
  page.locator('iframe[title*="reCAPTCHA"], iframe[title*="hCaptcha"], iframe[src*="hcaptcha"]');

/** Opens the hosted sign-in form from /login, the way loginThroughOidc does. */
async function openHostedForm(page: Page) {
  await page.goto("/login", { waitUntil: "domcontentloaded" });
  const cta = loginCta(page);
  for (let attempt = 0; attempt < 3; attempt++) {
    if (await cta.isVisible().catch(() => false)) {
      await cta.click().catch(() => {});
    }
    const reached = await emailField(page)
      .waitFor({ state: "visible", timeout: 10_000 })
      .then(() => true)
      .catch(() => false);
    if (reached) return;
  }
  await expect(emailField(page)).toBeVisible({ timeout: 10_000 });
}

async function hostedAnswer(page: Page, email: string): Promise<Answer> {
  await openHostedForm(page);
  await emailField(page).fill(email);
  await passwordField(page).fill(WRONG_PASSWORD);
  const responsePromise = page.waitForResponse(
    (r: Response) => r.url().includes("/api/oidc/login") && r.request().method() === "POST",
    { timeout: 30_000 },
  );
  await loginButton(page).click();
  const response = await responsePromise;
  return {
    status: response.status(),
    body: await response.json(),
    headers: headerNames(await response.allHeaders()),
  };
}

/** A page with the saved E2E session, for the tenant id and the counter reset. */
async function withSignedInPage<T>(browser: Browser, run: (page: Page) => Promise<T>): Promise<T> {
  const context = await browser.newContext({
    storageState: "fixtures/auth.json",
    baseURL: e2eBaseUrl(),
  });
  try {
    const page = await context.newPage();
    await page.goto("/app/profile", { waitUntil: "domcontentloaded" });
    await expect(page.getByRole("heading", { name: "Account details" })).toBeVisible({
      timeout: 45_000,
    });
    return await run(page);
  } finally {
    await context.close();
  }
}

test.describe("Password sign-in reveals no accounts (blocks-iam#781)", () => {
  // Anonymous: / and /login must reach the hosted sign-in form, not a signed-in session.
  test.use({ storageState: { cookies: [], origins: [] } });

  test.afterAll(async ({ browser }) => {
    // Also runs when a step failed, so the shared account never keeps the two wrong passwords.
    await withSignedInPage(browser, (page) => resetE2eFailedLogins(page));
  });

  test("hosted and embedded sign-in answer a made-up email and a real account alike", async ({
    page,
    browser,
  }) => {
    const { email } = e2eCredentials();

    await test.step("1. Hosted: identical answers (H1, H5, C2)", async () => {
      const ghost = await hostedAnswer(page, ghostEmail());
      const real = await hostedAnswer(page, email);

      expect(ghost.status).toBe(401);
      expect(real.status).toBe(401);
      expect(ghost.body).toEqual(INVALID_CREDENTIALS);
      expect(real.body).toEqual(INVALID_CREDENTIALS);
      expect(real.headers).toEqual(ghost.headers);
      await expect(captchaFrame(page)).toHaveCount(0);
    });

    await test.step("2. Embedded: identical answers (H2, C2)", async () => {
      const tenantId = await withSignedInPage(browser, (signedIn) => resolveTenantId(signedIn));
      const post = async (username: string): Promise<Answer> => {
        const response = await page.request.post(`${e2eBaseUrl()}/api/auth/login`, {
          headers: { "X-Blocks-Key": tenantId, "Content-Type": "application/json" },
          data: { username, password: WRONG_PASSWORD },
        });
        return {
          status: response.status(),
          body: await response.json(),
          headers: headerNames(response.headers()),
        };
      };

      const ghost = await post(ghostEmail());
      const real = await post(email);

      expect(ghost.status).toBe(401);
      expect(real.status).toBe(401);
      expect(ghost.body).toEqual(INVALID_USERNAME_PASSWORD);
      expect(real.body).toEqual(INVALID_USERNAME_PASSWORD);
      expect(real.headers).toEqual(ghost.headers);

      await withSignedInPage(browser, (signedIn) => resetE2eFailedLogins(signedIn));
    });
  });

  test.describe("hosted form captcha rendering (mocked config)", () => {
    let captchaConfig: Record<string, string> | null = null;
    let loginBodies: Record<string, unknown>[] = [];

    test.beforeEach(async ({ page }) => {
      captchaConfig = null;
      loginBodies = [];
      // One persistent handler per URL (as oidc-login.spec.ts): the real config with the captcha swapped.
      await page.route("**/api/idp/oidc-ui-config**", async (route: Route) => {
        const response = await route.fetch();
        const json = (await response.json()) as Record<string, unknown>;
        await route.fulfill({ response, json: { ...json, captcha: captchaConfig } });
      });
      await page.route("**/api/oidc/login", async (route: Route) => {
        loginBodies.push(route.request().postDataJSON() as Record<string, unknown>);
        await route.fulfill({
          status: 401,
          contentType: "application/json",
          body: JSON.stringify(INVALID_CREDENTIALS),
        });
      });
    });

    test.afterEach(async ({ page }) => {
      await page.unrouteAll({ behavior: "ignoreErrors" });
    });

    const fillAny = async (page: Page) => {
      await emailField(page).fill("captcha-render@example.test");
      await passwordField(page).fill("any-Pass-1!");
    };

    test("3. reCAPTCHA is shown before the first submit (H11)", async ({ page }) => {
      captchaConfig = { key: RECAPTCHA_TEST_KEY, provider: "recaptcha", generator: "" };
      await openHostedForm(page);
      await fillAny(page);

      await expect(page.locator('iframe[title="reCAPTCHA"]')).toBeVisible({ timeout: 30_000 });
      await expect(loginButton(page)).toBeDisabled();
      expect(loginBodies).toHaveLength(0);
    });

    test("4. hCaptcha is shown before the first submit (H11)", async ({ page }) => {
      captchaConfig = { key: HCAPTCHA_TEST_KEY, provider: "hcaptcha", generator: "" };
      await openHostedForm(page);
      await fillAny(page);

      await expect(page.locator('iframe[src*="hcaptcha"]').first()).toBeVisible({
        timeout: 30_000,
      });
      await expect(loginButton(page)).toBeDisabled();
      expect(loginBodies).toHaveLength(0);
    });

    test("5. An unusable config shows no widget and sends no code (C16)", async ({ page }) => {
      captchaConfig = { key: "", provider: "bcaptcha", generator: "" };
      await openHostedForm(page);
      await fillAny(page);

      await expect(loginButton(page)).toBeEnabled();
      await loginButton(page).click();
      await expect.poll(() => loginBodies.length, { timeout: 15_000 }).toBe(1);
      expect(loginBodies[0]).not.toHaveProperty("captcha_code");
      await expect(captchaFrame(page)).toHaveCount(0);
    });
  });
});
