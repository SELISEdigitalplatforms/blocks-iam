import { request as playwrightRequest } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { e2eBaseUrl } from "../../support/env";
import { resolveTenantId } from "../../support/iam-api";

// Email-domain SSO routing, server side (blocks-iam#753, spec section 10).
// Anonymous and write-free (D18): every call goes through a fresh request context without cookies,
// carrying only X-Blocks-Key. Each call is a read (login-options, the lookup) or a
// POST auth/social/initiate that fails validation or provider_not_found before anything is cached,
// so nothing needs cleaning up. The positive chain on real data (AC16) is the console's E2E (S3).

const LOOKUP_PATH = "/api/auth/login-options/by-email";
const INITIATE_PATH = "/api/auth/social/initiate";
const LOGIN_OPTIONS_PATH = "/api/auth/login-options";

const INVALID_REQUEST_BODY =
  '{"error":"invalid_request","error_description":"Send exactly one of email or domain with a valid domain, and at most one of client_id or oidcClientId."}';
const NO_MATCH_BODY = '{"method":"password","providers":[]}';

type AnonymousResult<T> = { status: number; json: T; raw: string; headers: Record<string, string> };

// A fresh request context per call: no session cookie, only the project key (same pattern as signup.spec.ts).
const anonymousApi = async <T = Record<string, unknown>>(
  method: "GET" | "POST",
  path: string,
  tenant: string,
  body?: unknown,
): Promise<AnonymousResult<T>> => {
  const context = await playwrightRequest.newContext({
    baseURL: e2eBaseUrl(),
    ignoreHTTPSErrors: true,
  });
  try {
    const headers: Record<string, string> = {
      "X-Blocks-Key": tenant,
      Accept: "application/json",
    };
    if (method === "POST") headers["Content-Type"] = "application/json";
    const res = await context.fetch(path, {
      method,
      headers,
      ...(body === undefined
        ? {}
        : { data: typeof body === "string" ? body : JSON.stringify(body) }),
    });
    const raw = await res.text();
    let json = {} as T;
    try {
      json = (raw ? JSON.parse(raw) : {}) as T;
    } catch {
      // Non-JSON body: assertions on `raw` still apply.
    }
    return { status: res.status(), json, raw, headers: res.headers() };
  } finally {
    await context.dispose();
  }
};

type LoginOptions = {
  allowedGrantTypes?: string[];
  ssoInfo?: unknown;
  signIn?: {
    embedded?: { password?: boolean; social?: boolean; emailOtp?: boolean };
    oidc?: { password?: boolean; social?: boolean; emailFirst?: boolean };
  };
};

type ProblemBody = { error?: string; error_description?: string; errors?: Record<string, unknown> };

test.describe("Email-domain SSO routing API, anonymous and write-free (blocks-iam#753)", () => {
  test("A1–A10 lookup, POST social/initiate validation and signIn.oidc.emailFirst", async ({
    page,
  }) => {
    test.setTimeout(180_000);

    // The setup project's session cookie names the platform tenant; it is used only as X-Blocks-Key.
    await page.goto("/app/profile", { waitUntil: "domcontentloaded" });
    const tenant = await resolveTenantId(page);

    const runId = Date.now().toString(36).toLowerCase();
    const unmapped = `unmapped-${runId}.e2e-routing.test`;
    const missingClient = `e2e-missing-${runId}`;

    const lookup = <T = Record<string, unknown>>(body?: unknown) =>
      anonymousApi<T>("POST", LOOKUP_PATH, tenant, body);

    let a1Ms = 0;
    await test.step("A1 (H8): an unmapped domain answers the no-match body exactly", async () => {
      const started = Date.now();
      const res = await lookup({ domain: unmapped });
      a1Ms = Date.now() - started;
      expect(res.status).toBe(200);
      expect(res.raw).toBe(NO_MATCH_BODY);
    });

    await test.step("A2 (C10): two emails of one domain get byte-identical answers", async () => {
      const alice = await lookup({ email: `alice@${unmapped}` });
      const bob = await lookup({ email: `bob@${unmapped}` });
      expect(alice.status).toBe(200);
      expect(bob.status).toBe(200);
      expect(alice.raw).toBe(bob.raw);
      expect(alice.raw).toBe(NO_MATCH_BODY);
    });

    await test.step("A3 (C8): every input failure is the one generic invalid_request body", async () => {
      const invalidBodies: Array<{ name: string; body?: unknown }> = [
        { name: "empty body" },
        { name: "{}", body: {} },
        { name: "email without @", body: { email: "jdoe" } },
        { name: "both email and domain", body: { email: `a@${unmapped}`, domain: unmapped } },
        { name: "wildcard domain", body: { domain: `*.${unmapped}` } },
        { name: "empty domain after the last @", body: { email: "a@b@" } },
        {
          name: "both client ids",
          body: { domain: unmapped, client_id: "x", oidcClientId: "y" },
        },
      ];
      for (const { name, body } of invalidBodies) {
        const res = await lookup(body);
        expect(res.status, name).toBe(400);
        expect(res.raw, name).toBe(INVALID_REQUEST_BODY);
      }
    });

    await test.step("A4 (C9): an unknown client id is invalid_client, never another project's answer", async () => {
      for (const clientField of ["oidcClientId", "client_id"]) {
        const res = await lookup<ProblemBody>({ domain: unmapped, [clientField]: missingClient });
        expect(res.status, clientField).toBe(400);
        expect(res.json.error, clientField).toBe("invalid_client");
      }
    });

    await test.step("A5 (C21): the lookup never reads the email from the query string", async () => {
      const res = await anonymousApi(
        "POST",
        `${LOOKUP_PATH}?email=${encodeURIComponent(`alice@${unmapped}`)}`,
        tenant,
      );
      expect(res.status).toBe(400);
      expect(res.raw).toBe(INVALID_REQUEST_BODY);
    });

    await test.step("A6 (C11): 40 quick lookups are all answered, never 429 or Retry-After", async () => {
      for (let i = 0; i < 40; i++) {
        const res = await lookup({ domain: unmapped });
        expect(res.status, `call ${i + 1}`).toBe(200);
        expect(res.headers["retry-after"], `call ${i + 1}`).toBeUndefined();
      }
    });

    await test.step("A7 (C13, C14): POST social/initiate validates its body before anything else", async () => {
      const noRedirect = await anonymousApi<ProblemBody>("POST", INITIATE_PATH, tenant, {
        clientId: missingClient,
      });
      expect(noRedirect.status).toBe(400);
      expect(Object.keys(noRedirect.json.errors ?? {})).toContain("RedirectUri");

      const noClient = await anonymousApi<ProblemBody>("POST", INITIATE_PATH, tenant, {
        redirectUri: "https://example.com/cb",
      });
      expect(noClient.status).toBe(400);
      expect(Object.keys(noClient.json.errors ?? {})).toContain("ClientId");

      const badHint = await anonymousApi<ProblemBody>("POST", INITIATE_PATH, tenant, {
        clientId: missingClient,
        redirectUri: "https://example.com/cb",
        loginHint: "not-an-email",
      });
      expect(badHint.status).toBe(400);
      expect(badHint.json).toEqual({
        error: "invalid_request",
        error_description: "loginHint must be a valid email address of at most 254 characters.",
      });

      const badPrompt = await anonymousApi<ProblemBody>("POST", INITIATE_PATH, tenant, {
        clientId: missingClient,
        redirectUri: "https://example.com/cb",
        prompt: "consent",
      });
      expect(badPrompt.status).toBe(400);
      expect(badPrompt.json).toEqual({
        error: "invalid_request",
        error_description: "prompt supports only select_account.",
      });
    });

    await test.step("A8 (H10, C19): valid hint and prompt pass to today's provider_not_found", async () => {
      const res = await anonymousApi<ProblemBody>("POST", INITIATE_PATH, tenant, {
        clientId: missingClient,
        redirectUri: "https://example.com/cb",
        loginHint: `e2e@${unmapped}`,
        prompt: "select_account",
      });
      expect(res.status).toBe(404);
      expect(res.json.error).toBe("provider_not_found");
    });

    let a9Ms = 0;
    await test.step("A9 (C18, C19): login-options keeps its fields and adds emailFirst false", async () => {
      const started = Date.now();
      const res = await anonymousApi<LoginOptions>("GET", LOGIN_OPTIONS_PATH, tenant);
      a9Ms = Date.now() - started;
      expect(res.status).toBe(200);
      expect(Object.keys(res.json)).toEqual(["allowedGrantTypes", "ssoInfo", "signIn"]);
      expect(Array.isArray(res.json.allowedGrantTypes)).toBe(true);
      // blocks-iam#822 §6 / H15: login-options adds signIn.embedded.emailOtp, never true on the root tenant (C11).
      expect(Object.keys(res.json.signIn?.embedded ?? {})).toEqual([
        "password",
        "social",
        "emailOtp",
      ]);
      expect(res.json.signIn?.embedded?.emailOtp).toBe(false);
      expect(Object.keys(res.json.signIn?.oidc ?? {})).toEqual([
        "password",
        "social",
        "emailFirst",
      ]);
      expect(typeof res.json.signIn?.oidc?.password).toBe("boolean");
      expect(typeof res.json.signIn?.oidc?.social).toBe("boolean");
      // The switch is never saved on the platform tenant.
      expect(res.json.signIn?.oidc?.emailFirst).toBe(false);
    });

    await test.step("A10: durations (informational, not gated)", async () => {
      test.info().annotations.push({
        type: "duration",
        description: `A1 lookup ${a1Ms} ms; A9 login-options ${a9Ms} ms`,
      });
    });
  });
});
