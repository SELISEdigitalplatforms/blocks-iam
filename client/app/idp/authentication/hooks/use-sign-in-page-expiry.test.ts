import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  SIGN_IN_PAGE_LIMIT_MS,
  SIGN_IN_PAGE_OPENED_STORAGE_KEY,
  useSignInPageExpiry,
} from "./use-sign-in-page-expiry";

const NOW = new Date("2026-12-13T10:00:00Z").getTime();
const MINUTE = 60_000;

const saveEntry = (state: string, at: number) =>
  sessionStorage.setItem(SIGN_IN_PAGE_OPENED_STORAGE_KEY, JSON.stringify({ state, at }));

const readEntry = () =>
  JSON.parse(sessionStorage.getItem(SIGN_IN_PAGE_OPENED_STORAGE_KEY) ?? "null") as {
    state: string;
    at: number;
  } | null;

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(NOW);
  sessionStorage.clear();
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("useSignInPageExpiry", () => {
  it("allows eight minutes from the first time the page shows a sign-in", () => {
    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));
    expect(result.current).toBe(false);
    expect(readEntry()).toEqual({ state: "st-1", at: NOW });

    act(() => vi.advanceTimersByTime(SIGN_IN_PAGE_LIMIT_MS - 15_000));
    expect(result.current).toBe(false);

    act(() => vi.advanceTimersByTime(15_000));
    expect(result.current).toBe(true);
  });

  it("keeps counting from the first visit when the same sign-in is reloaded", () => {
    saveEntry("st-1", NOW - 5 * MINUTE);

    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));
    expect(result.current).toBe(false);
    expect(readEntry()).toEqual({ state: "st-1", at: NOW - 5 * MINUTE });

    act(() => vi.advanceTimersByTime(3 * MINUTE));
    expect(result.current).toBe(true);
  });

  it("is expired from the first render when the sign-in was first seen over eight minutes ago", () => {
    saveEntry("st-1", NOW - 9 * MINUTE);

    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));

    expect(result.current).toBe(true);
  });

  it("starts a new count for a new sign-in and replaces the old entry", () => {
    saveEntry("st-old", NOW - 9 * MINUTE);

    const { result } = renderHook(() => useSignInPageExpiry("st-new", true));

    expect(result.current).toBe(false);
    expect(readEntry()).toEqual({ state: "st-new", at: NOW });
  });

  it("does not trust a first-seen time in the future", () => {
    saveEntry("st-1", NOW + 30 * MINUTE);

    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));

    expect(result.current).toBe(false);
    expect(readEntry()).toEqual({ state: "st-1", at: NOW });
  });

  it("looks at the clock again as soon as a hidden tab is shown", () => {
    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));

    // The clock moves on while the tab's timers are held back.
    vi.setSystemTime(NOW + 9 * MINUTE);
    expect(result.current).toBe(false);

    act(() => {
      document.dispatchEvent(new Event("visibilitychange"));
    });
    expect(result.current).toBe(true);
  });

  it("does nothing for a page that has no application sign-in", () => {
    saveEntry("st-1", NOW - 9 * MINUTE);

    const { result } = renderHook(() => useSignInPageExpiry("st-1", false));
    act(() => vi.advanceTimersByTime(20 * MINUTE));

    expect(result.current).toBe(false);
    expect(readEntry()).toEqual({ state: "st-1", at: NOW - 9 * MINUTE });
  });

  it("does nothing without a state", () => {
    const { result } = renderHook(() => useSignInPageExpiry(undefined, true));
    act(() => vi.advanceTimersByTime(20 * MINUTE));

    expect(result.current).toBe(false);
    expect(readEntry()).toBeNull();
  });

  it("counts from this load when storage is blocked", () => {
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("blocked");
    });

    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));
    expect(result.current).toBe(false);

    act(() => vi.advanceTimersByTime(SIGN_IN_PAGE_LIMIT_MS));
    expect(result.current).toBe(true);
  });

  it("ignores an unreadable entry", () => {
    sessionStorage.setItem(SIGN_IN_PAGE_OPENED_STORAGE_KEY, "{not json");

    const { result } = renderHook(() => useSignInPageExpiry("st-1", true));

    expect(result.current).toBe(false);
    expect(readEntry()).toEqual({ state: "st-1", at: NOW });
  });
});
