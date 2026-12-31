import { request as playwrightRequest, type APIRequestContext, type Page } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { ensureAuthenticated } from "../../support/login-helper";
import { e2eBaseUrl } from "../../support/env";
import { iamApi, resolveTenantId } from "../../support/iam-api";

/**
 * blocks-iam#822: email code (OTP) sign-up and sign-in API, bound to the requesting browser (spec §10).
 *
 * Runs on dev after the merge, against project `test` with the shared E2E account. The runner has no
 * mailbox, so no step uses a real code: the right-code paths are proven by the server tests (D14).
 * Each anonymous "browser" is its own request context with its own cookie jar.
 *
 * Budget: steps 4-10 make about 40 sends, inside the 50 per IP per hour limit. Do not run this file
 * twice within one hour from the same IP. If project `test` enforces captcha, the run fails with a
 * clear message and the captcha settings are left alone.
 *
 * Cleanup: both switches are restored in `finally`, and the user created in step 4 (only if this run
 * created it) is deactivated. OTP itself creates no user here.
 */

type SignUpSettings = {
  isEmailPasswordSignUpEnabled: boolean;
  isSSoSignUpEnabled: boolean;
  isEmailOtpSignUpEnabled?: boolean;
  defaultRolesForNewUser?: string[];
  defaultPermissionsForNewUser?: string[];
};
type LoginPolicy = {
  allowEmbedded: boolean;
  allowOidc: boolean;
  allowPassword: boolean;
  allowSocial: boolean;
  allowEmailOtp?: boolean;
};
type SaveResult = { isSuccess?: boolean; errors?: Record<string, string> | null };
type OtpAnswer = {
  status: number;
  json: Record<string, unknown>;
  raw: string;
  headers: { name: string; value: string }[];
};

const SIGNUP_SETTINGS = "/api/iam/signup-settings";
const LOGIN_POLICY = "/api/iam/login-policy";
const START = "/api/auth/otp/start";
const RESEND = "/api/auth/otp/resend";
const VERIFY = "/api/auth/otp/verify";
const BUDGET_MS = 1000;

/** Header names that differ per response by nature, left out of the C6 comparison. */
const VOLATILE_HEADERS = new Set([
  "date",
  "x-request-id",
  "request-id",
  "x-correlation-id",
  "traceparent",
  "content-length",
]);

const runId = `${Date.now()}`;
const yopmail = (label: string) => `e2e-otp-${runId}-${label}@yopmail.com`;

const readSignUpSettings = async (page: Page) => {
  const res = await iamApi<SignUpSettings>(page, "GET", `${SIGNUP_SETTINGS}/admin`);
  expect(res.status, res.raw).toBe(200);
  return res.json;
};

const readLoginPolicy = async (page: Page) => {
  const res = await iamApi<{ loginPolicy: LoginPolicy }>(page, "GET", LOGIN_POLICY);
  expect(res.status, res.raw).toBe(200);
  return res.json.loginPolicy;
};

/** Re-sends the stored sign-up settings; the email code switch only when given (else the C16 path). */
const saveSignUpSettings = (page: Page, stored: SignUpSettings, otp?: boolean) =>
  iamApi<SaveResult>(page, "POST", SIGNUP_SETTINGS, {
    isEmailPasswordSignUpEnabled: stored.isEmailPasswordSignUpEnabled,
    isSSoSignUpEnabled: stored.isSSoSignUpEnabled,
    defaultRolesForNewUserOnSignUp: stored.defaultRolesForNewUser ?? [],
    defaultPermissionsForNewUserOnSignUp: stored.defaultPermissionsForNewUser ?? [],
    ...(otp === undefined ? {} : { isEmailOtpSignUpEnabled: otp }),
  });

/** Re-sends the stored four switches; allowEmailOtp only when given (else the C16 path). */
const saveLoginPolicy = (page: Page, stored: LoginPolicy, otp?: boolean) =>
  iamApi<SaveResult>(page, "POST", LOGIN_POLICY, {
    allowEmbedded: stored.allowEmbedded,
    allowOidc: stored.allowOidc,
    allowPassword: stored.allowPassword,
    allowSocial: stored.allowSocial,
    ...(otp === undefined ? {} : { allowEmailOtp: otp }),
  });

const setSwitches = async (
  page: Page,
  signUp: SignUpSettings,
  policy: LoginPolicy,
  on: { signUp: boolean; signIn: boolean },
) => {
  const savedSignUp = await saveSignUpSettings(page, signUp, on.signUp);
  expect(savedSignUp.status, savedSignUp.raw).toBe(200);
  const savedPolicy = await saveLoginPolicy(page, policy, on.signIn);
  expect(savedPolicy.status, savedPolicy.raw).toBe(200);
};

/** One anonymous browser: a request context that keeps its own cookies. */
const newBrowser = () =>
  playwrightRequest.newContext({ baseURL: e2eBaseUrl(), ignoreHTTPSErrors: true });

const call = async (
  browser: APIRequestContext,
  tenant: string,
  method: "GET" | "POST",
  path: string,
  body?: unknown,
): Promise<OtpAnswer> => {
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

const timed = async <T>(run: () => Promise<T>): Promise<[T, number]> => {
  const started = performance.now();
  const result = await run();
  return [result, performance.now() - started];
};

const p95 = (values: number[]) => {
  const sorted = [...values].sort((a, b) => a - b);
  return sorted[Math.ceil(0.95 * sorted.length) - 1];
};

const headerNames = (answer: OtpAnswer) =>
  [...new Set(answer.headers.map((h) => h.name.toLowerCase()))]
    .filter((name) => !VOLATILE_HEADERS.has(name))
    .sort();

const otpCookie = (answer: OtpAnswer, tenant: string) =>
  answer.headers.find(
    (h) =>
      h.name.toLowerCase() === "set-cookie" && h.value.startsWith(`blocks-email-otp-${tenant}=`),
  )?.value;

/** A 6-digit code; the chance of hitting the real one is one in a million per try (rerun if so). */
const anyCode = (n: number) => String(100000 + ((n * 7919) % 900000));

const failOnCaptcha = (answer: OtpAnswer) => {
  if (answer.json.error === "captcha_enabled" || answer.json.error === "captcha_invalid") {
    throw new Error(
      "Project test enforces captcha: this spec cannot call auth/otp/start. Captcha settings were not changed.",
    );
  }
};

const findUserId = async (page: Page, email: string, tenant: string) => {
  const list = await iamApi<{ data?: Record<string, unknown>[] }>(
    page,
    "POST",
    "/api/iam/users",
    { page: 0, pageSize: 10, filter: { email, name: "" } },
    tenant,
  );
  expect(list.status, list.raw).toBe(200);
  const hit = (list.json.data ?? []).find(
    (u) => String(u.email ?? u.Email).toLowerCase() === email.toLowerCase(),
  );
  return hit ? String(hit.itemId ?? hit.ItemId) : undefined;
};

test.describe("Email code sign-up and sign-in API (blocks-iam#822)", () => {
  test.describe.configure({ mode: "serial" });

  test.beforeEach(async ({ page }) => {
    await ensureAuthenticated(page);
  });

  test("settings, browser binding, wrong codes, resend, limits and timing", async ({ page }) => {
    test.setTimeout(300_000);
    const tenant = await resolveTenantId(page);
    const originalSignUp = await readSignUpSettings(page);
    const originalPolicy = await readLoginPolicy(page);
    const browsers: APIRequestContext[] = [];
    const browser = async () => {
      const created = await newBrowser();
      browsers.push(created);
      return created;
    };
    let createdUserId: string | undefined;

    try {
      await test.step("[Positive] C16: a save without the new fields keeps both switches", async () => {
        expect(typeof originalSignUp.isEmailOtpSignUpEnabled).toBe("boolean");
        expect(typeof originalPolicy.allowEmailOtp).toBe("boolean");
        expect((await saveSignUpSettings(page, originalSignUp)).status).toBe(200);
        expect((await saveLoginPolicy(page, originalPolicy)).status).toBe(200);
        expect((await readSignUpSettings(page)).isEmailOtpSignUpEnabled).toBe(
          originalSignUp.isEmailOtpSignUpEnabled,
        );
        expect((await readLoginPolicy(page)).allowEmailOtp).toBe(originalPolicy.allowEmailOtp);
      });

      await test.step("[Negative] C11: both switches off, start is refused", async () => {
        await setSwitches(page, originalSignUp, originalPolicy, { signUp: false, signIn: false });
        const refused = await call(await browser(), tenant, "POST", START, {
          email: yopmail("off"),
        });
        expect(refused.status, refused.raw).toBe(403);
        expect(refused.json.error).toBe("login_method_not_allowed");
      });

      await test.step("[Positive] H2, H15: both switches on, read back from every endpoint", async () => {
        expect(originalPolicy.allowEmbedded, "project test must allow embedded login").toBe(true);
        await setSwitches(page, originalSignUp, originalPolicy, { signUp: true, signIn: true });
        expect((await readSignUpSettings(page)).isEmailOtpSignUpEnabled).toBe(true);
        const policy = await readLoginPolicy(page);
        expect(policy.allowEmailOtp).toBe(true);
        expect(policy.allowEmbedded).toBe(originalPolicy.allowEmbedded);
        expect(policy.allowPassword).toBe(originalPolicy.allowPassword);
        const anonymous = await browser();
        const signUp = await call(anonymous, tenant, "GET", SIGNUP_SETTINGS);
        expect(signUp.json.isEmailOtpSignUpEnabled).toBe(true);
        const options = await call(anonymous, tenant, "GET", "/api/auth/login-options");
        expect(options.status, options.raw).toBe(200);
        const signIn = options.json.signIn as { embedded?: { emailOtp?: boolean } };
        expect(signIn.embedded?.emailOtp).toBe(true);
        expect(options.raw).not.toContain("email_otp");
      });

      const unknownEmail = yopmail("unknown");
      const existingEmail = yopmail("existing");
      const first = await browser();
      const second = await browser();
      let unknownChallenge = "";
      let existingChallenge = "";

      await test.step("[Security] C6, H3: unknown and existing emails get the same answer", async () => {
        const created = await iamApi<SaveResult>(
          page,
          "POST",
          "/api/iam/users/create",
          {
            email: existingEmail,
            firstName: "E2E",
            lastName: "Otp",
            organizationId: "default",
            roles: [],
            permissions: [],
            sendMail: false,
            notifyUser: false,
          },
          tenant,
        );
        expect(created.status, created.raw).toBe(200);
        createdUserId = await findUserId(page, existingEmail, tenant);
        expect(createdUserId, "step 4 user").toBeTruthy();

        const unknown = await call(first, tenant, "POST", START, { email: unknownEmail });
        failOnCaptcha(unknown);
        const existing = await call(second, tenant, "POST", START, { email: existingEmail });
        expect(unknown.status, unknown.raw).toBe(200);
        expect(existing.status, existing.raw).toBe(200);
        expect(Object.keys(existing.json).sort()).toEqual(Object.keys(unknown.json).sort());
        expect(existing.json.expiresInSeconds).toBe(unknown.json.expiresInSeconds);
        expect(existing.json.resendAfterSeconds).toBe(unknown.json.resendAfterSeconds);
        expect(headerNames(existing)).toEqual(headerNames(unknown));
        expect(unknown.json.expiresInSeconds).toBe(300);
        expect(unknown.json.resendAfterSeconds).toBe(60);

        const cookie = otpCookie(unknown, tenant);
        expect(cookie, "browser cookie").toBeTruthy();
        const flags = cookie!.toLowerCase();
        expect(flags).toContain("httponly");
        expect(flags).toContain("secure");
        expect(flags).toContain("samesite=lax");
        expect(flags).toContain("path=/");
        const secret = cookie!.split(";")[0].split("=")[1];
        expect(unknown.raw).not.toContain(secret);
        expect(Object.keys(unknown.json).sort()).toEqual([
          "challengeId",
          "expiresInSeconds",
          "isSuccess",
          "resendAfterSeconds",
        ]);
        expect(
          unknown.headers.find((h) => h.name.toLowerCase() === "cache-control")?.value,
        ).toContain("no-store");

        unknownChallenge = String(unknown.json.challengeId);
        existingChallenge = String(existing.json.challengeId);
      });

      await test.step("[Security] C1: the challenge id from another browser is refused", async () => {
        const other = await call(second, tenant, "POST", VERIFY, {
          challengeId: unknownChallenge,
          code: anyCode(1),
        });
        expect(other.status, other.raw).toBe(403);
        expect(other.json.error).toBe("otp_browser_mismatch");
        const noCookie = await call(await browser(), tenant, "POST", VERIFY, {
          challengeId: unknownChallenge,
          code: anyCode(2),
        });
        expect(noCookie.status, noCookie.raw).toBe(403);
        expect(noCookie.json.error).toBe("otp_browser_mismatch");
      });

      await test.step("[Negative] C3: four wrong codes, then the fifth spends the challenge", async () => {
        for (let i = 0; i < 4; i++) {
          const wrong = await call(first, tenant, "POST", VERIFY, {
            challengeId: unknownChallenge,
            code: anyCode(10 + i),
          });
          expect(wrong.status, wrong.raw).toBe(400);
          expect(wrong.json.error).toBe("otp_invalid_code");
        }
        const fifth = await call(first, tenant, "POST", VERIFY, {
          challengeId: unknownChallenge,
          code: anyCode(20),
        });
        expect(fifth.status, fifth.raw).toBe(400);
        expect(fifth.json.error).toBe("otp_challenge_invalid");
        const after = await call(first, tenant, "POST", VERIFY, {
          challengeId: unknownChallenge,
          code: anyCode(21),
        });
        expect(after.status, after.raw).toBe(400);
        expect(after.json.error).toBe("otp_challenge_invalid");
      });

      await test.step("[Negative] C9: a resend at once is too soon", async () => {
        const resend = await call(second, tenant, "POST", RESEND, {
          challengeId: existingChallenge,
        });
        expect(resend.status, resend.raw).toBe(429);
        expect(resend.json.error).toBe("otp_resend_too_soon");
        const retryAfter = Number(
          resend.headers.find((h) => h.name.toLowerCase() === "retry-after")?.value,
        );
        expect(retryAfter).toBeGreaterThan(0);
        expect(retryAfter).toBeLessThanOrEqual(60);
      });

      await test.step("[Security] C5: no user exists for the unknown email", async () => {
        expect(await findUserId(page, unknownEmail, tenant)).toBeUndefined();
      });

      await test.step("[Performance] C20: 30 starts and 30 wrong-code verifies within 1 s p95", async () => {
        const starts: number[] = [];
        const verifies: number[] = [];
        for (let i = 0; i < 30; i++) {
          const timedBrowser = await browser();
          const [started, startMs] = await timed(() =>
            call(timedBrowser, tenant, "POST", START, { email: yopmail(`timing-${i}`) }),
          );
          expect(started.status, started.raw).toBe(200);
          starts.push(startMs);
          const [verified, verifyMs] = await timed(() =>
            call(timedBrowser, tenant, "POST", VERIFY, {
              challengeId: started.json.challengeId,
              code: anyCode(100 + i),
            }),
          );
          expect(verified.status, verified.raw).toBe(400);
          verifies.push(verifyMs);
        }
        test.info().annotations.push({
          type: "timing",
          description: `start p95 ${p95(starts).toFixed(0)} ms, verify p95 ${p95(verifies).toFixed(0)} ms`,
        });
        expect(p95(starts)).toBeLessThanOrEqual(BUDGET_MS);
        expect(p95(verifies)).toBeLessThanOrEqual(BUDGET_MS);
      });

      await test.step("[Negative] C8: the sixth start for one email is limited", async () => {
        const limitedEmail = yopmail("limit");
        for (let i = 0; i < 5; i++) {
          const allowed = await call(await browser(), tenant, "POST", START, {
            email: limitedEmail,
          });
          expect(allowed.status, allowed.raw).toBe(200);
        }
        const sixth = await call(await browser(), tenant, "POST", START, { email: limitedEmail });
        expect(sixth.status, sixth.raw).toBe(429);
        expect(sixth.json.error).toBe("otp_rate_limited");
        expect(
          Number(sixth.headers.find((h) => h.name.toLowerCase() === "retry-after")?.value),
        ).toBeGreaterThan(0);
      });
    } finally {
      const restoredSignUp = await saveSignUpSettings(
        page,
        originalSignUp,
        originalSignUp.isEmailOtpSignUpEnabled ?? false,
      );
      const restoredPolicy = await saveLoginPolicy(
        page,
        originalPolicy,
        originalPolicy.allowEmailOtp ?? false,
      );
      if (createdUserId) {
        await iamApi(page, "POST", "/api/iam/users/deactivate", { userId: createdUserId }, tenant);
      }
      await Promise.all(browsers.map((b) => b.dispose()));
      expect(restoredSignUp.status, "restore: sign-up settings").toBe(200);
      expect(restoredPolicy.status, "restore: login policy").toBe(200);
    }
  });
});
