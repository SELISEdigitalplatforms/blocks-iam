import { z } from "zod";
import { SOCIAL_AUTH_PROVIDERS_CONFIG } from "@blocks-idp/authentication/constants/sso-providers.constant";
import type { ISsoProviderConfigurationWithMeta } from "@blocks-idp/authentication/models/sso.model";

/** The page gives up on an email lookup that has not answered after this long (story D20). */
export const EMAIL_LOOKUP_TIMEOUT_MS = 10_000;

/** Longest email IAM accepts as a provider `login_hint` (story rule 6). */
export const LOGIN_HINT_MAX_LENGTH = 254;

const emailSchema = z.email();

/** The login form's email rule (`z.email()`), applied to the trimmed value. */
export const isValidEmail = (value: string | null | undefined): boolean =>
  typeof value === "string" && emailSchema.safeParse(value.trim()).success;

/**
 * The `login_hint` a provider start may carry for this email: the trimmed email when it is valid
 * and at most 254 characters long, else none, so the page never makes IAM answer 400.
 */
export const toLoginHint = (email: string | null | undefined): string | undefined => {
  if (!isValidEmail(email)) return undefined;
  const trimmed = (email as string).trim();
  return trimmed.length <= LOGIN_HINT_MAX_LENGTH ? trimmed : undefined;
};

/** One provider entry of a lookup answer that the page can draw and start. */
export interface EmailFirstEntry {
  /** The entry's provider client id; also the React key, since several entries share a kind. */
  clientId: string;
  /** The button text: the entry's display name, or the kind's own label when it has none. */
  label: string;
  /** The kind's local configuration with this entry's client id and label (icons stay local). */
  providerConfig: ISsoProviderConfigurationWithMeta;
}

const findProviderConfig = (provider: unknown) =>
  Object.values(SOCIAL_AUTH_PROVIDERS_CONFIG).find(
    (config) => config.provider === provider && config.isAvailable,
  );

/**
 * The entries of a lookup answer the page can render, in answer order: a string `clientId` and a
 * kind this page offers (the `getAvailableSsoProviders` rule, per entry). The answer's `icon` is
 * never used: the image comes from the kind's local configuration.
 */
export const getRenderableEntries = (providers: unknown): EmailFirstEntry[] => {
  if (!Array.isArray(providers)) return [];
  return providers.flatMap((item: unknown) => {
    if (typeof item !== "object" || item === null) return [];
    const { provider, clientId, displayName } = item as Record<string, unknown>;
    const config = findProviderConfig(provider);
    if (!config || typeof clientId !== "string" || clientId === "") return [];
    const name = typeof displayName === "string" ? displayName.trim() : "";
    const label = name || config.label;
    return [{ clientId, label, providerConfig: { ...config, clientId, label } }];
  });
};

export type EmailLookupOutcome =
  | { kind: "one"; entry: EmailFirstEntry }
  | { kind: "several"; entries: EmailFirstEntry[] }
  | { kind: "none" }
  | { kind: "failure" };

/** What a 200 lookup answer means for the page; a body without a `providers` array is a failure. */
export const getLookupOutcome = (response: unknown): EmailLookupOutcome => {
  const providers =
    typeof response === "object" && response !== null
      ? (response as { providers?: unknown }).providers
      : undefined;
  if (!Array.isArray(providers)) return { kind: "failure" };
  const entries = getRenderableEntries(providers);
  if (entries.length === 1) return { kind: "one", entry: entries[0] };
  if (entries.length > 1) return { kind: "several", entries };
  return { kind: "none" };
};

/**
 * How a rejected lookup is handled: "validation" (400 `invalid_request` or an ASP.NET
 * model-validation body) sends the user back to the email with the invalid-email message; anything
 * else (`invalid_client`, other statuses, network failures) is a failed lookup.
 */
export const classifyLookupError = (error: unknown): "validation" | "failure" => {
  if (typeof error !== "object" || error === null) return "failure";
  const { status, errors } = error as { status?: unknown; errors?: unknown };
  if (status !== 400 || typeof errors !== "object" || errors === null) return "failure";
  const body = errors as { error?: unknown; errors?: unknown };
  if (body.error === "invalid_request") return "validation";
  if (typeof body.errors === "object" && body.errors !== null && !Array.isArray(body.errors)) {
    return "validation";
  }
  return "failure";
};

/**
 * The redirect line: every `{provider}` replaced by the entry's label, as plain text. A replacer
 * function, so `$` patterns in a display name are kept as typed.
 */
export const formatRedirectMessage = (template: string, label: string): string =>
  template.replaceAll("{provider}", () => label);
