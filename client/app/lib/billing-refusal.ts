import { getRuntimeEnv } from "@/lib/runtime-env";
import { useProjectStore } from "@/store/useProjectStore";

/**
 * Billing refusals: IAM asks the Billing service before a billable operation (add a project member,
 * create a user, create an identity provider) and answers HTTP 403 when the project's plan does not
 * allow it. The body is `{ isSuccess: false, errors: { billing: "<message>" }, billing: { ... } }`.
 *
 * genesis-os's HttpClient keeps only `errors` on the thrown `HttpError`, so the console sees the
 * message under `errors.billing` and nothing else. That key tells a plan refusal apart from any
 * other failure, and the way out is the Blocks OS console's Subscription & usage page, where the
 * plan is changed. That page lives in another app, so the link is an absolute URL.
 */

/** The key under `errors` that carries billing's message (the servers' `BillingGuard.ErrorKey`). */
export const BILLING_ERROR_KEY = "billing";

/**
 * The OS console's Subscription & usage page without a project: OS opens the current project's page from there (or its console
 * when it cannot tell the project). Used only when this console has no project selected.
 */
export const SUBSCRIPTION_USAGE_PATH = "/app/project/subscription-usage";

/** The OS console path of the selected project's Subscription & usage page; the project-less one when none is selected. */
export const subscriptionUsagePath = (): string => {
  const { selectedTenantGroup, selectedProject } = useProjectStore.getState();
  const projectId = selectedTenantGroup || selectedProject?.tenantGroupId;
  return projectId ? `/app/project/${encodeURIComponent(projectId)}/subscription-usage` : SUBSCRIPTION_USAGE_PATH;
};

/** True when `errors` (an `HttpError.errors`) is a billing refusal: a non-blank message under `billing`. */
export const isBillingRefusal = (errors: unknown): boolean => {
  if (typeof errors !== "object" || errors === null || Array.isArray(errors)) return false;
  const message = (errors as Record<string, unknown>)[BILLING_ERROR_KEY];
  return typeof message === "string" && message.trim().length > 0;
};

/**
 * Absolute URL of the OS console's Subscription & usage page, or `null` when the OS console URL
 * (`BLOCKS_OS_BASE_URL`, the console the user browses) is not configured.
 */
export const getSubscriptionUsageUrl = (): string | null => {
  const base = getRuntimeEnv("BLOCKS_OS_BASE_URL").trim().replace(/\/+$/, "");
  return base ? `${base}${subscriptionUsagePath()}` : null;
};

/** Opens the OS console's Subscription & usage page in this tab. No-op when no OS URL is configured. */
export const openSubscriptionUsage = (): void => {
  const url = getSubscriptionUsageUrl();
  if (url) window.location.assign(url);
};
