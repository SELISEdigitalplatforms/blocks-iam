import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useProjectStore } from "@/store/useProjectStore";
import {
  getSubscriptionUsageUrl,
  isBillingRefusal,
  openSubscriptionUsage,
} from "./billing-refusal";

const setOsUrl = (value: string | undefined) => {
  (window as unknown as { __BLOCKS_ENV__?: Record<string, string> }).__BLOCKS_ENV__ =
    value === undefined ? {} : { BLOCKS_OS_BASE_URL: value };
};

describe("isBillingRefusal", () => {
  it("is true for billing's message under errors.billing", () => {
    expect(isBillingRefusal({ billing: "Your plan allows 1 member. Upgrade to Starter for more." })).toBe(true);
  });

  it("is false for other errors, a blank message, or no object at all", () => {
    expect(isBillingRefusal({ name: "taken" })).toBe(false);
    expect(isBillingRefusal({ billing: "  " })).toBe(false);
    expect(isBillingRefusal({ billing: { code: "billing_denied" } })).toBe(false);
    expect(isBillingRefusal(["Your plan does not allow this operation."])).toBe(false);
    expect(isBillingRefusal("billing")).toBe(false);
    expect(isBillingRefusal(null)).toBe(false);
    expect(isBillingRefusal(undefined)).toBe(false);
  });
});

describe("getSubscriptionUsageUrl / openSubscriptionUsage", () => {
  beforeEach(() => useProjectStore.setState({ selectedTenantGroup: null, selectedProject: null }));
  afterEach(() => setOsUrl(undefined));

  it("is the selected project's page when a project is selected", () => {
    setOsUrl("https://os.example.test");
    useProjectStore.setState({ selectedTenantGroup: "group-1" });
    expect(getSubscriptionUsageUrl()).toBe("https://os.example.test/app/project/group-1/subscription-usage");
  });

  it("builds an absolute URL on the OS console, trimming trailing slashes", () => {
    setOsUrl("https://os.example.test/");
    expect(getSubscriptionUsageUrl()).toBe("https://os.example.test/app/project/subscription-usage");
  });

  it("is null when no OS URL is configured", () => {
    setOsUrl(undefined);
    expect(getSubscriptionUsageUrl()).toBeNull();
  });

  it("assigns the location in the same tab, or does nothing without a URL", () => {
    const assign = vi.fn();
    const original = window.location;
    Object.defineProperty(window, "location", { configurable: true, value: { ...original, assign } });
    try {
      setOsUrl("https://os.example.test");
      openSubscriptionUsage();
      expect(assign).toHaveBeenCalledWith("https://os.example.test/app/project/subscription-usage");

      assign.mockClear();
      setOsUrl(undefined);
      openSubscriptionUsage();
      expect(assign).not.toHaveBeenCalled();
    } finally {
      Object.defineProperty(window, "location", { configurable: true, value: original });
    }
  });
});
