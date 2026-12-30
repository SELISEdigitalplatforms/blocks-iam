import { useQueryClient } from "@tanstack/react-query";

/** The HTTP status of a failed call, when the HTTP client reported one (its `HttpError` carries it). */
export const httpStatusOf = (error: unknown): number | undefined => {
  if (typeof error !== "object" || error === null || !("status" in error)) return undefined;
  const { status } = error as { status: unknown };
  return typeof status === "number" ? status : undefined;
};

/** True when the server answered the call with 404: the tenant or application it names does not exist. */
export const isNotFoundError = (error: unknown): boolean => httpStatusOf(error) === 404;

type RetryOption = boolean | number | ((failureCount: number, error: unknown) => boolean) | undefined;

/**
 * The QueryClient's own retry rule (or React Query's default of 3), except that a 4xx is never
 * retried: the same request gets the same answer, so a 404 for an unknown tenant is final and
 * a second call only delays the message.
 */
export const skipRetryOnClientError =
  (configured: RetryOption) =>
  (failureCount: number, error: unknown): boolean => {
    const status = httpStatusOf(error);
    if (status !== undefined && status >= 400 && status < 500) return false;
    if (typeof configured === "function") return configured(failureCount, error);
    if (typeof configured === "number") return failureCount < configured;
    if (typeof configured === "boolean") return configured;
    return failureCount < 3;
  };

/** `retry` for a query: the app's configured rule, minus retries of a 4xx. */
export const useRetryUnlessClientError = () =>
  skipRetryOnClientError(useQueryClient().getDefaultOptions().queries?.retry as RetryOption);

/**
 * For the three settings the OIDC login page is drawn from (UI config, login options, sign-up
 * setting), wherever that page or its form reads them. A failed call is not repeated just because
 * another component starts reading it: the form mounting on a failed query used to call again,
 * which put the page back behind its skeleton, unmounted the form, and so looped about once a
 * second for as long as the page stayed open. A repeat is the user's choice ("Try again").
 */
export const LOGIN_PAGE_QUERY_OPTIONS = { retryOnMount: false } as const;

export type LoginPageQueryOptions = { retryOnMount?: boolean };
