import type { Page, Request } from "@playwright/test";
import { test, expect } from "../../support/test-base";
import { ensureAuthenticated, loginThroughOidc } from "../../support/login-helper";
import { iamApi } from "../../support/iam-api";

// blocks-iam#802 §10: "Sign out everywhere" on the own Sessions tab, and the admin endpoint
// refusing a session that has no environment open. Runs on dev after the merge.

const LOGOUT_ALL = "**/api/auth/logout-all";
const BUTTON = "Sign out everywhere";

type SessionRow = { sessionId: string; userId?: string; isCurrent: boolean };

/** The signed-in person's sessions, read with this page's own cookies. */
async function readSessions(page: Page): Promise<SessionRow[]> {
  const result = await iamApi<SessionRow[]>(page, "GET", "/api/security/sessions");
  expect(result.status, "GET /api/security/sessions").toBe(200);
  return result.json;
}

/** The session this page signs in with. */
async function currentSession(page: Page): Promise<SessionRow> {
  const current = (await readSessions(page)).find((s) => s.isCurrent);
  expect(current, "the list marks this page's session as current").toBeTruthy();
  return current as SessionRow;
}

function isLogoutAll(request: Request): boolean {
  return (
    request.method() === "POST" && new URL(request.url()).pathname.endsWith("/api/auth/logout-all")
  );
}

async function openSessionsTab(page: Page) {
  await page.getByRole("tab", { name: "Sessions" }).click();
  await expect(page.getByRole("button", { name: BUTTON, exact: true })).toBeVisible({
    timeout: 20_000,
  });
}

// Step 6 ends the session saved in fixtures/auth.json, so it is renewed whenever step 6 started.
let signedOutEverywhere = false;

test.describe("sign out everywhere", () => {
  test.afterEach(async ({ page }) => {
    if (!signedOutEverywhere) return;
    await loginThroughOidc(page);
    await page.context().storageState({ path: "fixtures/auth.json" });
    signedOutEverywhere = false;
  });

  test("Sessions tab — Sign out everywhere ends every session, this device included", async ({
    page,
    browser,
  }) => {
    const logoutAllRequests: Request[] = [];
    page.on("request", (request) => {
      if (isLogoutAll(request)) logoutAllRequests.push(request);
    });

    await test.step("[Positive] H7: the button is above the session list", async () => {
      await ensureAuthenticated(page);
      await openSessionsTab(page);

      const list = page
        .locator("ul.divide-y")
        .or(page.getByText("No sessions", { exact: true }))
        .first();
      await expect(list).toBeVisible({ timeout: 30_000 });
      const buttonBox = await page.getByRole("button", { name: BUTTON, exact: true }).boundingBox();
      const listBox = await list.boundingBox();
      expect(buttonBox && listBox && buttonBox.y + buttonBox.height <= listBox.y).toBeTruthy();
    });

    await test.step("[Positive] H8: the dialog says this device is included; Cancel sends nothing", async () => {
      await page.getByRole("button", { name: BUTTON, exact: true }).click();
      const dialog = page.getByRole("dialog");
      await expect(dialog.getByRole("heading", { name: "Sign out everywhere?" })).toBeVisible();
      await expect(dialog).toContainText("including this one");

      await dialog.getByRole("button", { name: "Cancel" }).click();
      await expect(dialog).toHaveCount(0);
      expect(logoutAllRequests).toHaveLength(0);
    });

    await test.step("[Negative] C11/C12: a slow failure keeps the dialog open, ignores Escape and shows the error toast", async () => {
      await page.route(LOGOUT_ALL, async (route) => {
        await new Promise((resolve) => setTimeout(resolve, 3_000));
        await route.fulfill({
          status: 400,
          json: { isSuccess: false, message: "Service logout-all failed" },
        });
      });

      await page.getByRole("button", { name: BUTTON, exact: true }).click();
      const dialog = page.getByRole("dialog");
      await dialog.getByRole("button", { name: BUTTON, exact: true }).click();
      await expect(dialog.getByRole("button", { name: "Signing out..." })).toBeDisabled();
      await page.keyboard.press("Escape");
      await expect(dialog).toBeVisible();

      await expect(page.getByText("Failed", { exact: true }).first()).toBeVisible({
        timeout: 15_000,
      });
      await expect(dialog).toBeVisible();
      await expect(dialog.getByRole("button", { name: BUTTON, exact: true })).toBeEnabled();
      expect(logoutAllRequests).toHaveLength(1);

      await dialog.getByRole("button", { name: "Cancel" }).click();
      await expect(dialog).toHaveCount(0);
      await page.unroute(LOGOUT_ALL);
    });

    const own = await currentSession(page);
    expect(own.userId, "the session list names its user").toBeTruthy();

    await test.step("[Security] C3: the admin endpoint refuses a session without an open environment", async () => {
      const result = await iamApi(
        page,
        "POST",
        `/api/security/users/${own.userId}/sessions/revoke`,
        {
          reason: "E2E check without an environment",
        },
      );
      expect(result.status).toBe(403);
    });

    const second = await browser.newContext({
      ignoreHTTPSErrors: true,
      storageState: { cookies: [], origins: [] },
    });
    try {
      const secondPage = await second.newPage();
      const noted: string[] = [];

      await test.step("[Positive] a second, empty context signs in; both current sessions differ", async () => {
        // Open /login directly: "/" passes through /app/profile on its way to /login, which the helper reads as signed in.
        await loginThroughOidc(secondPage);
        const other = await currentSession(secondPage);
        noted.push(own.sessionId, other.sessionId);
        expect(other.sessionId).not.toBe(own.sessionId);
      });

      await test.step("[Positive] H9: confirming sends logout-all and opens the sign-in page", async () => {
        await page.getByRole("button", { name: BUTTON, exact: true }).click();
        const dialog = page.getByRole("dialog");
        const response = page.waitForResponse((r) => isLogoutAll(r.request()));
        signedOutEverywhere = true;
        await dialog.getByRole("button", { name: BUTTON, exact: true }).click();

        expect((await response).status()).toBe(200);
        await expect(page).toHaveURL(/\/login/, { timeout: 30_000 });
      });

      await test.step("[Security] after signing in again, neither noted session is in the list", async () => {
        await loginThroughOidc(page);
        const ids = (await readSessions(page)).map((s) => s.sessionId);
        for (const id of noted) {
          expect(ids).not.toContain(id);
        }
      });
    } finally {
      await second.close();
    }
  });
});
