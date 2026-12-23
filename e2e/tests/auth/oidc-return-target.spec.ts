import { type APIResponse, type Browser, type Page } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { e2eBaseUrl } from "../../support/env";

/**
 * blocks-iam#782 (SPEC37): sign-in pages and account emails send users only to application
 * addresses the server has confirmed.
 *
 * Steps 1-7 and 13 ask dev's real server; steps 8-12 check that the hosted pages act only on its
 * answers. The client, address and tenant are those of IAM's own sign-in, read from the authorize
 * request its login button starts (never signing in). Email links are unit-tested only (D13).
 */

/** The `.invalid` top-level domain never resolves (RFC 2606). */
const BAD = "https://return-check.invalid/cb";
const UNKNOWN_CLIENT = "e2e-unknown-client";
const NULLS = { redirectUri: null, applicationOrigin: null };

type RealClient = { authorizeUrl: string; cid: string; ruri: string; tid: string; rorigin: string };

let real: RealClient;

/** Reads IAM's own client, address and tenant from the authorize request its login button starts. */
async function captureRealClient(browser: Browser): Promise<RealClient> {
  const context = await browser.newContext({
    baseURL: e2eBaseUrl(),
    storageState: { cookies: [], origins: [] },
  });
  try {
    const page = await context.newPage();
    await page.goto("/login", { waitUntil: "domcontentloaded" });
    const authorize = page.waitForRequest(/\/oidc\/authorize\?/, { timeout: 45_000 });
    const cta = page.getByRole("button", { name: "Log in to your account" });
    await cta.click({ timeout: 30_000 });
    const url = new URL((await authorize).url());
    const cid = url.searchParams.get("client_id") ?? "";
    const ruri = url.searchParams.get("redirect_uri") ?? "";
    const tid = url.searchParams.get("tenant_id") ?? "";
    expect(cid, "the authorize request names a client").not.toBe("");
    expect(ruri, "the authorize request names an address").toMatch(/^https?:\/\//);
    expect(tid, "the authorize request names a tenant").not.toBe("");
    return { authorizeUrl: url.toString(), cid, ruri, tid, rorigin: new URL(ruri).origin };
  } finally {
    await context.close();
  }
}

const withParam = (url: string, name: string, value: string) => {
  const next = new URL(url);
  next.searchParams.set(name, value);
  return next.toString();
};

/** The `Location` of a redirect answer, resolved against the IAM host. */
const locationOf = (response: APIResponse) => {
  expect([301, 302, 303, 307, 308]).toContain(response.status());
  return new URL(response.headers()["location"] ?? "", e2eBaseUrl());
};

const returnTarget = (page: Page, clientId: string, redirectUri: string) =>
  page.request.get(
    `/api/idp/return-target?clientId=${encodeURIComponent(clientId)}&redirectUri=${encodeURIComponent(redirectUri)}`,
    { headers: { "X-Blocks-Key": real.tid } },
  );

const oidcLogin = (page: Page, body: Record<string, string>) =>
  page.request.post("/api/oidc/login", {
    data: body,
    headers: { "X-Blocks-Key": real.tid },
    maxRedirects: 0,
  });

const isReturnTarget = (url: string) => url.includes("/api/idp/return-target");

const p95 = (values: number[]) => {
  const sorted = [...values].sort((a, b) => a - b);
  return sorted[Math.min(sorted.length - 1, Math.ceil(sorted.length * 0.95) - 1)];
};

test.describe("Only server-confirmed application addresses (blocks-iam#782)", () => {
  // Anonymous: the pages must not find a signed-in session.
  test.use({ storageState: { cookies: [], origins: [] } });

  test.beforeAll(async ({ browser }) => {
    real = await captureRealClient(browser);
  });

  test("step 1: authorize with an unregistered address goes to the error page (C1, C2)", async ({
    page,
  }) => {
    const response = await page.request.get(withParam(real.authorizeUrl, "redirect_uri", BAD), {
      maxRedirects: 0,
    });
    const location = locationOf(response);

    expect(location.pathname).toBe("/oidc/error");
    expect(location.searchParams.get("error")).toBe("invalid_request");
    expect(location.searchParams.get("error_description")).toBe("Invalid redirect_uri");
    const raw = response.headers()["location"] ?? "";
    expect(raw).not.toContain("return-check.invalid");
    expect(raw).not.toContain("client_id=");
    expect(raw).not.toContain("redirect_uri=");
  });

  test("step 2: authorize with an unknown client goes to the error page (C1)", async ({ page }) => {
    const response = await page.request.get(
      withParam(real.authorizeUrl, "client_id", UNKNOWN_CLIENT),
      {
        maxRedirects: 0,
      },
    );
    const location = locationOf(response);

    expect(location.pathname).toBe("/oidc/error");
    expect(location.searchParams.get("error")).toBe("invalid_client");
    expect(response.headers()["location"] ?? "").not.toContain("redirect_uri=");
  });

  test("step 3: authorize with the registered pair still reaches the login page (H1)", async ({
    page,
  }) => {
    const response = await page.request.get(real.authorizeUrl, { maxRedirects: 0 });
    const location = locationOf(response);

    expect(location.pathname).toBe("/oidc/login");
    expect(location.searchParams.get("redirect_uri")).toBe(real.ruri);
  });

  test("steps 4-6: POST /api/oidc/login checks the address first (C5, H3)", async ({ page }) => {
    const base = {
      client_id: real.cid,
      username: `e2e-nobody-${Date.now()}@yopmail.com`,
      password: "Wrong-Pass-1!",
      tenant_id: real.tid,
      scope: "openid",
      state: "e2e",
    };
    const invalidRedirect = { error: "invalid_request", error_description: "Invalid redirect_uri" };

    // Step 4: password leg, unregistered address.
    const unregistered = await oidcLogin(page, { ...base, redirect_uri: BAD });
    expect(unregistered.status()).toBe(400);
    expect(await unregistered.json()).toEqual(invalidRedirect);

    // Step 5: the same with the registered address gets past the client check.
    const registered = await oidcLogin(page, { ...base, redirect_uri: real.ruri });
    const registeredBody = await registered.json();
    expect(registeredBody).not.toEqual(invalidRedirect);
    if (registered.status() === 401) {
      expect(registeredBody).toEqual({ error: "invalid_credentials" });
    } else {
      // A captcha tenant asks for the captcha first (A1).
      expect(registered.status()).toBe(400);
      expect(String(registeredBody.error)).toMatch(/captcha/i);
    }

    // Step 6: social start, unregistered address.
    const social = await oidcLogin(page, {
      client_id: real.cid,
      redirect_uri: BAD,
      tenant_id: real.tid,
      scope: "openid",
      state: "e2e",
      provider_client_id: "e2e-none",
      provider_redirect_uri: `${e2eBaseUrl()}/oidc/google/callback/${real.tid}`,
    });
    expect(social.status()).toBe(400);
    expect(await social.json()).toEqual(invalidRedirect);
  });

  test("step 7: return-target answers only for registered addresses (H6, C9, C10, C11)", async ({
    page,
  }) => {
    const confirmed = await returnTarget(page, real.cid, real.ruri);
    expect(confirmed.status()).toBe(200);
    expect(await confirmed.json()).toEqual({
      redirectUri: real.ruri,
      applicationOrigin: real.rorigin,
    });
    expect(confirmed.headers()["cache-control"] ?? "").toContain("no-store");

    const host = new URL(real.rorigin).host;
    const hostname = new URL(real.rorigin).hostname;
    const refused: [string, string][] = [
      [real.cid, BAD],
      [real.cid, `https://x@${host}/cb`],
      [real.cid, `${new URL(real.rorigin).protocol}//${hostname}:8443/cb`],
      [real.cid, `https://${hostname}.return-check.invalid/cb`],
      [UNKNOWN_CLIENT, real.ruri],
    ];
    for (const [clientId, address] of refused) {
      const answer = await returnTarget(page, clientId, address);
      expect(answer.status(), address).toBe(200);
      expect(await answer.json(), address).toEqual(NULLS);
    }
  });

  test("step 8: the activation page never links to an unregistered address (C13, C14)", async ({
    page,
  }) => {
    const answered = page.waitForResponse((r) => isReturnTarget(r.url()), { timeout: 30_000 });
    await page.goto(
      `/oidc/activate/${encodeURIComponent(real.tid)}?code=e2e-invalid&clientId=${encodeURIComponent(real.cid)}&redirect_uri=${encodeURIComponent(BAD)}`,
    );
    const link = page.locator("a.oidc-sci-fi-btn");
    await expect(link).toBeVisible({ timeout: 30_000 });
    const before = (await link.getAttribute("href")) ?? "";
    expect(before.startsWith("/")).toBe(true);
    expect(before).not.toContain("return-check.invalid");

    await answered;
    const after = (await link.getAttribute("href")) ?? "";
    expect(after.startsWith("/")).toBe(true);
    expect(after).not.toContain("return-check.invalid");
  });

  test("step 9: the activation page leads to the confirmed application (H10)", async ({ page }) => {
    const answered = page.waitForResponse((r) => isReturnTarget(r.url()), { timeout: 30_000 });
    await page.goto(
      `/oidc/activate/${encodeURIComponent(real.tid)}?code=e2e-invalid&clientId=${encodeURIComponent(real.cid)}&redirect_uri=${encodeURIComponent(real.ruri)}`,
    );
    await answered;
    const link = page.locator("a.oidc-sci-fi-btn");
    // RORIGIN, or RORIGIN with a trailing slash.
    await expect
      .poll(async () => ((await link.getAttribute("href")) ?? "").replace(/\/$/, ""), {
        timeout: 30_000,
      })
      .toBe(real.rorigin);
  });

  const loginWithError = (redirectUri: string) =>
    `/oidc/login?client_id=${encodeURIComponent(real.cid)}&redirect_uri=${encodeURIComponent(redirectUri)}` +
    `&response_type=code&scope=openid&state=e2e&tenant_id=${encodeURIComponent(real.tid)}` +
    "&error=access_denied&error_description=Denied";

  test("step 10: the login error dialog only closes for an unregistered address (C13, C14)", async ({
    page,
  }) => {
    await page.goto(loginWithError(BAD));
    const dialog = page.getByRole("alertdialog");
    await expect(dialog).toContainText("Sign-in Unavailable", { timeout: 30_000 });

    await dialog.getByRole("button").click();

    await expect(dialog).toBeHidden();
    expect(new URL(page.url()).origin).toBe(new URL(e2eBaseUrl()).origin);
  });

  test("step 11: the login error dialog leads to the registered address (H11)", async ({
    page,
  }) => {
    await page.route(real.ruri, (route) =>
      route.fulfill({ status: 200, contentType: "text/html", body: "<p>e2e stub</p>" }),
    );
    const answered = page.waitForResponse((r) => isReturnTarget(r.url()), { timeout: 30_000 });
    await page.goto(loginWithError(real.ruri));
    const dialog = page.getByRole("alertdialog");
    await expect(dialog).toContainText("Sign-in Unavailable", { timeout: 30_000 });
    await answered;

    const leaving = page.waitForRequest((r) => r.url() === real.ruri, { timeout: 30_000 });
    await dialog.getByRole("button").click();
    await leaving;
  });

  test("step 12: the error page uses the kept social pair only once confirmed (C13, C15, H13)", async ({
    page,
  }) => {
    const openWithPair = async (redirectUri: string) => {
      await page.addInitScript(
        ([clientId, address]) =>
          sessionStorage.setItem(
            "oidc-sso-return-uri",
            JSON.stringify({ clientId, redirectUri: address }),
          ),
        [real.cid, redirectUri],
      );
      const answered = page.waitForResponse((r) => isReturnTarget(r.url()), { timeout: 30_000 });
      await page.goto(`/oidc/error?error=invalid_state&tenant_id=${encodeURIComponent(real.tid)}`);
      await answered;
    };

    await openWithPair(BAD);
    const signIn = page.getByRole("link", { name: "Back to Sign In" });
    await expect(signIn).toBeVisible({ timeout: 30_000 });
    expect(((await signIn.getAttribute("href")) ?? "").startsWith("/")).toBe(true);

    await openWithPair(real.ruri);
    const back = page.getByRole("link", { name: "Back to application" });
    await expect(back).toBeVisible({ timeout: 30_000 });
    expect((await back.getAttribute("href"))?.replace(/\/$/, "")).toBe(real.rorigin);
  });

  test("step 13: return-target stays within 100 ms of oidc-ui-config at p95 (D12)", async ({
    page,
  }) => {
    const timed = async (call: () => Promise<APIResponse>) => {
      const started = performance.now();
      const response = await call();
      expect(response.status()).toBe(200);
      return performance.now() - started;
    };
    const target: number[] = [];
    const config: number[] = [];
    for (let i = 0; i < 20; i++) {
      target.push(await timed(() => returnTarget(page, real.cid, real.ruri)));
    }
    for (let i = 0; i < 20; i++) {
      config.push(
        await timed(() =>
          page.request.get(`/api/idp/oidc-ui-config?tenantId=${encodeURIComponent(real.tid)}`, {
            headers: { "X-Blocks-Key": real.tid },
          }),
        ),
      );
    }
    const targetP95 = p95(target);
    const configP95 = p95(config);
    test.info().annotations.push({
      type: "latency",
      description: `return-target p95 ${targetP95.toFixed(1)} ms; oidc-ui-config p95 ${configP95.toFixed(1)} ms`,
    });
    console.log(
      `D12 return-target p95=${targetP95.toFixed(1)}ms oidc-ui-config p95=${configP95.toFixed(1)}ms`,
    );
    expect(targetP95).toBeLessThanOrEqual(configP95 + 100);
  });
});
