import { describe, expect, it } from "vitest";
import {
  EMAIL_LOOKUP_TIMEOUT_MS,
  LOGIN_HINT_MAX_LENGTH,
  classifyLookupError,
  formatRedirectMessage,
  getLookupOutcome,
  getRenderableEntries,
  isValidEmail,
  toLoginHint,
} from "./email-first.util";

// blocks-iam#754 (S2 of story blocks-os#409), spec §6.2, §6.4 and §6.6.

const emailOfLength = (length: number) =>
  `${"a".repeat(length - "@example.com".length)}@example.com`;

describe("isValidEmail (§6.2: the login form's z.email() rule after trimming)", () => {
  it.each(["rafi@selisegroup.com", "  rafi@selisegroup.com  ", "a.b+c@sub.example.org"])(
    "accepts %j",
    (value) => expect(isValidEmail(value)).toBe(true),
  );

  it.each(["", "   ", "rafi@", "not-an-email", "@example.com", "a@b", null, undefined])(
    "rejects %j",
    (value) => expect(isValidEmail(value)).toBe(false),
  );
});

describe("toLoginHint (§6.2, C16)", () => {
  it("returns the trimmed email when it is valid", () => {
    expect(toLoginHint("  rafi@selisegroup.com ")).toBe("rafi@selisegroup.com");
  });

  it("keeps an email of exactly 254 characters and drops one of 255", () => {
    expect(LOGIN_HINT_MAX_LENGTH).toBe(254);
    const at254 = emailOfLength(254);
    expect(isValidEmail(at254)).toBe(true);
    expect(toLoginHint(at254)).toBe(at254);
    const at255 = emailOfLength(255);
    expect(toLoginHint(at255)).toBeUndefined();
  });

  it.each(["", "rafi@", undefined, null])("gives no hint for %j", (value) => {
    expect(toLoginHint(value)).toBeUndefined();
  });
});

describe("getRenderableEntries (§6.2, C13, C15, H4)", () => {
  it("keeps entries in answer order with the display name, or the kind's label when empty", () => {
    const entries = getRenderableEntries([
      { provider: "microsoft", displayName: "  Selise HQ ", icon: "microsoft", clientId: "ms-a" },
      { provider: "microsoft", displayName: "", icon: "microsoft", clientId: "ms-b" },
      { provider: "google", displayName: null, icon: "google", clientId: "g-1" },
    ]);
    expect(entries.map((e) => [e.clientId, e.label])).toEqual([
      ["ms-a", "Selise HQ"],
      ["ms-b", "Microsoft"],
      ["g-1", "Google"],
    ]);
    expect(entries[0].providerConfig).toMatchObject({
      provider: "microsoft",
      clientId: "ms-a",
      label: "Selise HQ",
      imageSrc: "/assets/images/social-media-ms.png",
    });
  });

  it("skips a kind the page cannot render (facebook, unknown) and entries without a string clientId", () => {
    const entries = getRenderableEntries([
      { provider: "facebook", displayName: "FB", clientId: "fb-1" },
      { provider: "myspace", displayName: "Old", clientId: "x-1" },
      { provider: "google", displayName: "No id" },
      { provider: "google", displayName: "Numeric id", clientId: 42 },
      { provider: "google", displayName: "Empty id", clientId: "" },
      null,
      "microsoft",
      { provider: "github", displayName: "Code", clientId: "gh-1" },
    ]);
    expect(entries.map((e) => e.clientId)).toEqual(["gh-1"]);
  });

  it("C15: never takes the image from the answer's icon field", () => {
    const [entry] = getRenderableEntries([
      { provider: "google", displayName: "G", icon: "https://evil.example/x.png", clientId: "g-1" },
    ]);
    expect(entry.providerConfig.imageSrc).toBe("/assets/images/social-media-google.png");
    expect(JSON.stringify(entry)).not.toContain("evil.example");
  });

  it("returns nothing for a value that is not an array", () => {
    expect(getRenderableEntries(undefined)).toEqual([]);
    expect(getRenderableEntries({ provider: "google" })).toEqual([]);
  });
});

describe("getLookupOutcome (§6.2, C4)", () => {
  const ms = { provider: "microsoft", displayName: "Selise", icon: "microsoft", clientId: "ms-a" };

  it("one renderable entry -> one", () => {
    const outcome = getLookupOutcome({ method: "provider", providers: [ms] });
    expect(outcome.kind).toBe("one");
    expect(outcome.kind === "one" && outcome.entry.clientId).toBe("ms-a");
  });

  it("two or more renderable entries -> several", () => {
    const outcome = getLookupOutcome({
      method: "provider",
      providers: [ms, { ...ms, clientId: "ms-b" }],
    });
    expect(outcome.kind === "several" && outcome.entries.map((e) => e.clientId)).toEqual([
      "ms-a",
      "ms-b",
    ]);
  });

  it("no match, or only entries the page cannot render -> none", () => {
    expect(getLookupOutcome({ method: "password", providers: [] })).toEqual({ kind: "none" });
    expect(
      getLookupOutcome({
        method: "provider",
        providers: [{ provider: "facebook", displayName: "", clientId: "fb" }],
      }),
    ).toEqual({ kind: "none" });
  });

  it.each([undefined, null, "text", {}, { method: "provider" }, { providers: "x" }])(
    "a 200 body without a providers array (%j) -> failure",
    (body) => expect(getLookupOutcome(body)).toEqual({ kind: "failure" }),
  );
});

describe("classifyLookupError (§6.6, T1)", () => {
  it("400 invalid_request is a validation error", () => {
    expect(
      classifyLookupError({
        status: 400,
        errors: { error: "invalid_request", error_description: "x" },
      }),
    ).toBe("validation");
  });

  it("an ASP.NET model-validation body is a validation error", () => {
    expect(
      classifyLookupError({
        status: 400,
        errors: { title: "One or more validation errors occurred.", errors: { email: ["bad"] } },
      }),
    ).toBe("validation");
  });

  it.each([
    ["400 invalid_client", { status: 400, errors: { error: "invalid_client" } }],
    ["400 without a body", { status: 400 }],
    ["400 with errors as an array", { status: 400, errors: { errors: ["x"] } }],
    ["401", { status: 401, errors: { error: "invalid_request" } }],
    ["403", { status: 403, errors: {} }],
    ["404", { status: 404, errors: {} }],
    ["500", { status: 500, errors: { message: "boom" } }],
    [
      "network",
      { status: 500, errors: { general: "Failed to fetch", message: "Failed to fetch" } },
    ],
    ["abort", new DOMException("The operation was aborted.", "AbortError")],
    ["a string", "oops"],
    ["null", null],
  ])("%s is a failed lookup", (_label, error) => {
    expect(classifyLookupError(error)).toBe("failure");
  });
});

describe("formatRedirectMessage (§6.4, H3, C15)", () => {
  it("replaces every {provider} occurrence", () => {
    expect(formatRedirectMessage("On to {provider} ({provider})", "Selise")).toBe(
      "On to Selise (Selise)",
    );
  });

  it("shows a text without the placeholder as saved", () => {
    expect(formatRedirectMessage("Please wait", "Selise")).toBe("Please wait");
  });

  it("keeps $ patterns and markup in a display name as typed", () => {
    expect(formatRedirectMessage("Taking you to {provider}…", "A$&B <b>x</b>")).toBe(
      "Taking you to A$&B <b>x</b>…",
    );
  });
});

describe("constants", () => {
  it("gives up on a lookup after 10 000 ms (D20)", () => {
    expect(EMAIL_LOOKUP_TIMEOUT_MS).toBe(10_000);
  });
});
