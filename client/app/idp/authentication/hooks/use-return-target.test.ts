import { renderHook, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createWrapper } from "@/test-utils/test-providers/query-client";

const h = vi.hoisted(() => ({ get: vi.fn() }));
vi.mock("@/lib/http-client", () => ({ serviceInstances: { idpService: { get: h.get } } }));
vi.mock("@/lib/runtime-env", () => ({ getRuntimeEnv: () => "root-key" }));

import { getReturnTargetInputs, useLoginReturnTarget, useReturnTarget } from "./use-return-target";

const REGISTERED = "https://app.example.com/callback";

beforeEach(() => {
  h.get.mockReset();
  sessionStorage.clear();
  window.history.replaceState({}, "", "/");
});

afterEach(() => {
  sessionStorage.clear();
  window.history.replaceState({}, "", "/");
});

describe("useReturnTarget", () => {
  it("answers nulls while pending, then the server's two fields", async () => {
    let answer: (value: unknown) => void = () => {};
    h.get.mockReturnValue(new Promise((resolve) => (answer = resolve)));
    const { result } = renderHook(
      () => useReturnTarget({ clientId: "c1", redirectUri: REGISTERED, tenantId: "t1" }),
      { wrapper: createWrapper() },
    );

    expect(result.current).toEqual({ redirectUri: null, applicationOrigin: null });
    answer({ redirectUri: REGISTERED, applicationOrigin: "https://app.example.com" });
    await waitFor(() =>
      expect(result.current).toEqual({
        redirectUri: REGISTERED,
        applicationOrigin: "https://app.example.com",
      }),
    );
    expect(h.get).toHaveBeenCalledWith(
      "/api/idp/return-target?clientId=c1&redirectUri=https%3A%2F%2Fapp.example.com%2Fcallback",
      { "X-Blocks-Key": "t1" },
      { absoluteUrl: true, skipBlocksKey: true },
    );
  });

  it("answers nulls after a failure (non-200, network, older server)", async () => {
    h.get.mockRejectedValue(Object.assign(new Error("Not Found"), { status: 404 }));
    const { result } = renderHook(
      () => useReturnTarget({ clientId: "c1", redirectUri: REGISTERED, tenantId: "t1" }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(h.get).toHaveBeenCalledTimes(1));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(result.current).toEqual({ redirectUri: null, applicationOrigin: null });
  });

  it("keeps only non-empty strings from the body", async () => {
    h.get.mockResolvedValue({ redirectUri: 42, applicationOrigin: "" });
    const { result } = renderHook(
      () => useReturnTarget({ clientId: "c1", redirectUri: REGISTERED, tenantId: "t1" }),
      { wrapper: createWrapper() },
    );
    await waitFor(() => expect(h.get).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(result.current).toEqual({ redirectUri: null, applicationOrigin: null });
  });

  it.each([
    ["no client id", { redirectUri: REGISTERED }],
    ["no address", { clientId: "c1" }],
    ["not enabled", { clientId: "c1", redirectUri: REGISTERED, enabled: false }],
  ])("makes no call with %s", (_name, input) => {
    const { result } = renderHook(() => useReturnTarget(input), { wrapper: createWrapper() });
    expect(result.current).toEqual({ redirectUri: null, applicationOrigin: null });
    expect(h.get).not.toHaveBeenCalled();
  });

  it("falls back to the configured tenant key when the page names none", async () => {
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: null });
    renderHook(() => useReturnTarget({ clientId: "c1", redirectUri: REGISTERED }), {
      wrapper: createWrapper(),
    });
    await waitFor(() => expect(h.get).toHaveBeenCalled());
    expect(h.get.mock.calls[0][1]).toEqual({ "X-Blocks-Key": "root-key" });
  });

  it("asks once for the same tenant, client and address on one page", async () => {
    h.get.mockResolvedValue({ redirectUri: null, applicationOrigin: null });
    const wrapper = createWrapper();
    renderHook(
      () => {
        useReturnTarget({ clientId: "c1", redirectUri: REGISTERED, tenantId: "t1" });
        useReturnTarget({ clientId: "c1", redirectUri: REGISTERED, tenantId: "t1" });
      },
      { wrapper },
    );
    await waitFor(() => expect(h.get).toHaveBeenCalled());
    expect(h.get).toHaveBeenCalledTimes(1);
  });
});

describe("getReturnTargetInputs", () => {
  it("uses the URL's pair when the URL names an address", () => {
    sessionStorage.setItem(
      "oidc-sso-return-uri",
      JSON.stringify({ clientId: "stored", redirectUri: "https://stored.example.com/cb" }),
    );
    window.history.replaceState(
      {},
      "",
      `/oidc/activate/t1?client_id=c1&redirect_uri=${REGISTERED}`,
    );
    expect(getReturnTargetInputs(true)).toEqual({
      clientId: "c1",
      redirectUri: REGISTERED,
      needsCheck: true,
    });
  });

  it("uses the kept social pair when the URL has no address", () => {
    sessionStorage.setItem(
      "oidc-sso-return-uri",
      JSON.stringify({ clientId: "stored", redirectUri: "https://stored.example.com/cb" }),
    );
    window.history.replaceState({}, "", "/oidc/error?clientId=other");
    expect(getReturnTargetInputs(true)).toEqual({
      clientId: "stored",
      redirectUri: "https://stored.example.com/cb",
      needsCheck: true,
    });
  });

  it.each([
    ["a plain string", "https://stored.example.com/cb"],
    ["an empty client id", JSON.stringify({ clientId: "", redirectUri: "https://x.example/cb" })],
    ["a missing address", JSON.stringify({ clientId: "c" })],
    ["a non-object", "42"],
    ["broken JSON", "{"],
  ])("ignores a kept value that is %s", (_name, value) => {
    sessionStorage.setItem("oidc-sso-return-uri", value);
    window.history.replaceState({}, "", "/oidc/error");
    expect(getReturnTargetInputs(true).needsCheck).toBe(false);
  });

  it("asks nothing for a live flow that stays on /oidc/login", () => {
    window.history.replaceState({}, "", `/oidc/signup/t1?clientId=c1&redirect_uri=${REGISTERED}`);
    expect(getReturnTargetInputs(true, true).needsCheck).toBe(false);
    expect(getReturnTargetInputs(false, true).needsCheck).toBe(true);
  });
});

describe("useLoginReturnTarget", () => {
  it("leads to the confirmed origin, and to IAM's sign-in before that", async () => {
    h.get.mockResolvedValue({
      redirectUri: REGISTERED,
      applicationOrigin: "https://app.example.com",
    });
    window.history.replaceState({}, "", `/oidc/activate/t1?clientId=c1&redirect_uri=${REGISTERED}`);
    const { result } = renderHook(() => useLoginReturnTarget(true), { wrapper: createWrapper() });

    expect(result.current.external).toBe(false);
    expect(result.current.href).toMatch(/^\/oidc\/login\?/);
    await waitFor(() =>
      expect(result.current).toEqual({ href: "https://app.example.com", external: true }),
    );
    expect(h.get.mock.calls[0][1]).toEqual({ "X-Blocks-Key": "t1" });
  });
});
