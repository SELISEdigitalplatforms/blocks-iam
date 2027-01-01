import { request as playwrightRequest, type APIRequestContext } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { ensureAuthenticated } from "../../support/login-helper";
import { e2eBaseUrl } from "../../support/env";
import { resolveTenantId } from "../../support/iam-api";

/**
 * blocks-iam#822: email code (OTP) sign-up and sign-in API, bound to the requesting browser (spec §10).
 *
 * This suite signs in to dev-iam as a root-tenant user. The project settings refuse root-tenant tokens
 * and email codes are never offered for the root tenant (D10, C11), so only the root-tenant refusal is
 * checked here (decision in blocks-iam#822, issue comment 8275315269).
 *
 * The live §10 steps on project `test` (C16, C11 with both switches off, H2/H15, C6/H3, C1, C3, C9, C5,
 * C20, C8) moved to the blocks-os suite:
 * `e2e/os/tests/04-identity-and-access/14-email-otp-api-822.spec.ts` (SELISEdigitalplatforms/blocks-os),
 * run right after the blocks-os#643 settings spec.
 *
 * This file changes no setting and sends no mail: the refusal comes before any limit or mail.
 */

const START = "/api/auth/otp/start";

/** One anonymous browser: a request context that keeps its own cookies. */
const newBrowser = () =>
  playwrightRequest.newContext({ baseURL: e2eBaseUrl(), ignoreHTTPSErrors: true });

const call = async (
  browser: APIRequestContext,
  tenant: string,
  method: "GET" | "POST",
  path: string,
  body?: unknown,
) => {
  const res = await browser.fetch(path, {
    method,
    headers: { "X-Blocks-Key": tenant, Accept: "application/json" },
    ...(body === undefined ? {} : { data: body }),
  });
  const raw = await res.text();
  let json: Record<string, unknown> = {};
  try {
    json = raw ? (JSON.parse(raw) as Record<string, unknown>) : {};
  } catch {
    // Non-JSON body: assertions on raw still apply.
  }
  return { status: res.status(), json, raw, headers: res.headersArray() };
};

test.describe("Email code sign-up and sign-in API (blocks-iam#822)", () => {
  test.beforeEach(async ({ page }) => {
    await ensureAuthenticated(page);
  });

  test("the root tenant never offers or accepts email codes", async ({ page }) => {
    const tenant = await resolveTenantId(page);
    const anonymous = await newBrowser();
    try {
      await test.step("[Negative] C11: login-options offers no email code for the root tenant", async () => {
        const options = await call(anonymous, tenant, "GET", "/api/auth/login-options");
        expect(options.status, options.raw).toBe(200);
        const signIn = options.json.signIn as { embedded?: { emailOtp?: boolean } } | undefined;
        expect(signIn?.embedded?.emailOtp ?? false).toBe(false);
      });

      await test.step("[Negative] C11: start is refused for the root tenant", async () => {
        const refused = await call(anonymous, tenant, "POST", START, {
          email: `e2e-otp-${Date.now()}-root@yopmail.com`,
        });
        expect(refused.status, refused.raw).toBe(403);
        expect(refused.json.error).toBe("login_method_not_allowed");
        expect(
          refused.headers.find((h) => h.name.toLowerCase() === "cache-control")?.value,
        ).toContain("no-store");
        expect(
          refused.headers.some(
            (h) => h.name.toLowerCase() === "set-cookie" && h.value.startsWith("blocks-email-otp-"),
          ),
          "no browser cookie on a refusal",
        ).toBe(false);
      });
    } finally {
      await anonymous.dispose();
    }
  });
});
