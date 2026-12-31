import { request as pwRequest, type Page, type Request } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { loginThroughOidc } from "../../support/login-helper";
import { oidcRefresh, readAccessTokenClaim, resolveTenantId } from "../../support/iam-api";
import { e2eBaseUrl } from "../../support/env";

// blocks-iam#819 §10: the background mark, the two MFA endpoints of the shared check and the
// unchanged Swagger document. Runs on dev after the merge. Changes no data. Token values are never
// logged: claims are read with readAccessTokenClaim and compared as values.
//
// Step 5 of §10 (a named API without a rule answers as before) is the existing profile spec, which
// saves the user's name through POST /api/iam/me; it runs next to this file.

const BACKGROUND_CLAIM = "blocks_background";
const STATUS_PATH = "/api/mfa/api-verification/status";
const VERIFY_PATH = "/api/mfa/api-verification/verify";

/** The paths of the 23 named APIs of §6.6 (22 distinct: two share permissions/{id}), as Swagger lists them. */
const NAMED_ROUTES = [
  "/api/iam/users",
  "/api/iam/users/create",
  "/api/iam/users/{id}",
  "/api/iam/users/activate",
  "/api/iam/users/deactivate",
  "/api/iam/batch/users",
  "/api/iam/users/reset-password",
  "/api/iam/users/access",
  "/api/iam/users/revoke-access",
  "/api/iam/users/roles/bulk",
  "/api/iam/me",
  "/api/auth/change-password",
  "/api/security/sessions/{sessionId}/revoke",
  "/api/iam/roles/update",
  "/api/iam/roles/{id}",
  "/api/iam/permissions/create",
  "/api/iam/permissions/{id}",
  "/api/iam/organizations/create",
  "/api/iam/organizations/{id}",
  "/api/iam/signup-links",
  "/api/iam/signup-links/{linkId}/revoke",
  "/api/iam/signup-links/revoke-by-configuration",
];

/** The client the hosted login ran for, which the refresh must name. */
async function runtimeClientId(page: Page): Promise<string | undefined> {
  return page.evaluate(() => {
    const env = (window as unknown as { __BLOCKS_ENV__?: Record<string, string | undefined> })
      .__BLOCKS_ENV__;
    const usable = (v?: string) => (v && !v.startsWith("__BLOCKS_") ? v : undefined);
    return usable(env?.BLOCKS_IAM_CLIENT_ID) ?? usable(env?.BLOCKS_OIDC_CLIENT_ID);
  });
}

test.describe("Shared captcha and MFA check (blocks-iam#819)", () => {
  // A new lineage whose client is known; no saved session.
  test.use({ storageState: { cookies: [], origins: [] } });

  test("sign-in and refresh tokens carry no background mark", async ({ page }) => {
    const loginClientIds: string[] = [];
    const recordClientId = (request: Request) => {
      const url = new URL(request.url());
      if (!/\/(oidc|idp)\//.test(url.pathname)) return;
      const clientId = url.searchParams.get("client_id");
      if (clientId) loginClientIds.push(clientId);
    };

    await test.step("1. Fresh sign-in: the token has no mark (C1)", async () => {
      // Start at /login, not "/": "/" passes through /app/profile before the auth guard runs.
      page.on("request", recordClientId);
      try {
        await loginThroughOidc(page);
      } finally {
        page.off("request", recordClientId);
      }
      expect(await readAccessTokenClaim(page, "user_id"), "signed in").toBeTruthy();
      expect(await readAccessTokenClaim(page, BACKGROUND_CLAIM)).toBeUndefined();
    });

    await test.step("2. Refresh: 200 and still no mark (C1)", async () => {
      const clientId = loginClientIds[0] ?? (await runtimeClientId(page));
      expect(clientId, "the OIDC client id of the hosted login").toBeTruthy();
      const outcome = await oidcRefresh(page, clientId!);
      expect(outcome.status, `refresh failed: ${outcome.error ?? ""}`).toBe(200);
      expect(await readAccessTokenClaim(page, "user_id"), "still signed in").toBeTruthy();
      expect(await readAccessTokenClaim(page, BACKGROUND_CLAIM)).toBeUndefined();
    });
  });

  test("the two MFA endpoints refuse a call without a token", async ({ page }) => {
    await loginThroughOidc(page);
    const tenant = await resolveTenantId(page);

    // A new request context: no cookies, only the environment key.
    const api = await pwRequest.newContext({
      baseURL: e2eBaseUrl(),
      extraHTTPHeaders: { "X-Blocks-Key": tenant, Accept: "application/json" },
    });
    try {
      await test.step("3. GET status without a token: 401 (C12)", async () => {
        expect((await api.get(STATUS_PATH)).status()).toBe(401);
      });

      await test.step("4. POST verify without a token: 401 (C12)", async () => {
        const response = await api.post(VERIFY_PATH, {
          data: { mfaId: "00000000-0000-0000-0000-000000000000", code: "000000" },
        });
        expect(response.status()).toBe(401);
      });
    } finally {
      await api.dispose();
    }
  });

  test("6. the Swagger document has no operationId and lists the named and new routes (H9)", async () => {
    const api = await pwRequest.newContext({ baseURL: e2eBaseUrl() });
    try {
      const response = await api.get("/swagger/v1/swagger.json");
      test.skip(
        response.status() !== 200,
        `The deployed host does not serve the Swagger document (status ${response.status()}); SwaggerNamesTests covers H9.`,
      );

      const document = (await response.json()) as { paths: Record<string, Record<string, object>> };
      const operations = Object.values(document.paths).flatMap((methods) => Object.values(methods));
      expect(operations.length).toBeGreaterThan(0);
      expect(operations.filter((operation) => "operationId" in operation)).toEqual([]);

      const paths = Object.keys(document.paths);
      for (const route of [...NAMED_ROUTES, STATUS_PATH, VERIFY_PATH]) {
        expect(paths, route).toContain(route);
      }
    } finally {
      await api.dispose();
    }
  });
});
