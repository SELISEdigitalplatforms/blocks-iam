import { describe, expect, it } from "vitest";
import {
  isNotFoundError,
  skipRetryOnClientError,
} from "@blocks-idp/authentication/hooks/login-page-query-options";

const withStatus = (status: number) => Object.assign(new Error(`HttpError ${status}`), { status });

describe("skipRetryOnClientError", () => {
  it.each([400, 401, 403, 404, 409])("never retries a %i, whatever the app's rule", (status) => {
    expect(skipRetryOnClientError(true)(0, withStatus(status))).toBe(false);
    expect(skipRetryOnClientError(5)(0, withStatus(status))).toBe(false);
    expect(skipRetryOnClientError(() => true)(0, withStatus(status))).toBe(false);
  });

  it("keeps the app's numeric rule for anything else (the IAM client retries once)", () => {
    const retry = skipRetryOnClientError(1);
    expect(retry(0, withStatus(500))).toBe(true);
    expect(retry(1, withStatus(500))).toBe(false);
    expect(retry(0, new Error("Failed to fetch"))).toBe(true);
  });

  it("keeps a boolean or function rule, and React Query's default of 3 when none is set", () => {
    expect(skipRetryOnClientError(false)(0, withStatus(503))).toBe(false);
    expect(skipRetryOnClientError((n) => n < 2)(1, withStatus(503))).toBe(true);
    expect(skipRetryOnClientError(undefined)(2, withStatus(503))).toBe(true);
    expect(skipRetryOnClientError(undefined)(3, withStatus(503))).toBe(false);
  });
});

describe("isNotFoundError", () => {
  it("is true only for a 404 answer", () => {
    expect(isNotFoundError(withStatus(404))).toBe(true);
    expect(isNotFoundError(withStatus(500))).toBe(false);
    expect(isNotFoundError(new Error("boom"))).toBe(false);
    expect(isNotFoundError(null)).toBe(false);
  });
});
