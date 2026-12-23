import { useQuery } from "@tanstack/react-query";
import { serviceInstances } from "@/lib/http-client";
import { resolveTenantId } from "@blocks-idp/authentication/hooks/use-oidc-ui-config";
import { useRetryUnlessClientError } from "@blocks-idp/authentication/hooks/login-page-query-options";
import {
  extractOIDCParams,
  readSsoReturnPair,
  resolveLoginReturnTarget,
} from "@blocks-idp/authentication/utils/oidc-utils";

const RETURN_TARGET_ENDPOINT = "/api/idp/return-target";
const RETURN_TARGET_STALE_TIME_MS = 5 * 60 * 1000;

/** The server's answer: what the sign-in pages may lead back to. Both null until confirmed. */
export interface ReturnTarget {
  /** The registered address equal to the one asked about, any scheme. */
  redirectUri: string | null;
  /** The application's http(s) origin, built by the server from a registered address. */
  applicationOrigin: string | null;
}

const NOT_CONFIRMED: ReturnTarget = { redirectUri: null, applicationOrigin: null };

const asNullableString = (value: unknown): string | null =>
  typeof value === "string" && value ? value : null;

/**
 * Asks the server whether `redirectUri` is registered for `clientId` in the page's tenant
 * (`GET /api/idp/return-target`). Every way back to an application on the sign-in pages goes
 * through this answer: an address that only the URL names is never followed.
 *
 * Returns nulls while the answer is pending, after any failure (a non-200, a network error, or a
 * server that predates the endpoint), and whenever the query is not enabled. One call per
 * (tenant, client, address) per tab, kept for five minutes.
 */
export const useReturnTarget = ({
  clientId,
  redirectUri,
  tenantId,
  enabled = true,
}: {
  clientId?: string;
  redirectUri?: string;
  tenantId?: string;
  enabled?: boolean;
}): ReturnTarget => {
  const tenant = resolveTenantId(tenantId);
  const retry = useRetryUnlessClientError();
  const query = useQuery<ReturnTarget>({
    queryKey: ["return-target", tenant, clientId, redirectUri],
    queryFn: async () => {
      const params = new URLSearchParams({
        clientId: clientId ?? "",
        redirectUri: redirectUri ?? "",
      });
      const headers: Record<string, string> = tenant ? { "X-Blocks-Key": tenant } : {};
      const body = (await serviceInstances.idpService.get(
        `${RETURN_TARGET_ENDPOINT}?${params.toString()}`,
        headers,
        { absoluteUrl: true, skipBlocksKey: true },
      )) as Partial<Record<keyof ReturnTarget, unknown>> | null;
      return {
        redirectUri: asNullableString(body?.redirectUri),
        applicationOrigin: asNullableString(body?.applicationOrigin),
      };
    },
    enabled: enabled && !!clientId && !!redirectUri,
    staleTime: RETURN_TARGET_STALE_TIME_MS,
    retry,
  });

  return query.isSuccess && query.data ? query.data : NOT_CONFIRMED;
};

/**
 * What a return control asks the server about: the URL's client and `redirect_uri`, or, when the
 * URL has no `redirect_uri`, the pair kept before a social sign-in. `needsCheck` is false when there
 * is nothing to confirm, or when a live flow stays on /oidc/login whatever the answer.
 */
export const getReturnTargetInputs = (
  isOidc: boolean,
  preferOidcLogin?: boolean,
): { clientId?: string; redirectUri?: string; needsCheck: boolean } => {
  const { clientId: urlClientId, redirectUri: urlRedirectUri } = extractOIDCParams();
  const stored = urlRedirectUri ? undefined : readSsoReturnPair();
  const clientId = urlRedirectUri ? urlClientId : stored?.clientId;
  const redirectUri = urlRedirectUri || stored?.redirectUri;
  const staysOnOidcLogin = !!preferOidcLogin && isOidc && !!urlClientId;
  return { clientId, redirectUri, needsCheck: !staysOnOidcLogin && !!clientId && !!redirectUri };
};

/**
 * The confirmed destination of a "back to login" / "back to application" control, for
 * LoginReturnLink and the pages that pick its label (see getReturnTargetInputs for what is asked).
 * Until the server confirms an origin the control points at IAM's own sign-in (see
 * resolveLoginReturnTarget), so it is never empty and never disabled.
 */
export const useLoginReturnTarget = (
  isOidc: boolean,
  options?: { preferOidcLogin?: boolean; tenantId?: string },
): { href: string; external: boolean } => {
  const { clientId, redirectUri, needsCheck } = getReturnTargetInputs(
    isOidc,
    options?.preferOidcLogin,
  );

  const { applicationOrigin, redirectUri: confirmedRedirectUri } = useReturnTarget({
    clientId,
    redirectUri,
    tenantId: options?.tenantId,
    enabled: needsCheck,
  });

  return resolveLoginReturnTarget(isOidc, {
    preferOidcLogin: options?.preferOidcLogin,
    applicationOrigin,
    confirmedRedirectUri,
  });
};
