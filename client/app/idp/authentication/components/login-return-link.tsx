import {
  getReturnTargetInputs,
  useLoginReturnTarget,
} from "@blocks-idp/authentication/hooks/use-return-target";
import { resolveLoginReturnTarget } from "@blocks-idp/authentication/utils/oidc-utils";
import { ComponentPropsWithRef } from "react";
import { Link, useLocation } from "react-router";

// `href`/`to` are resolved here, never supplied. Everything else is passed straight
// through: these links are used inside `<Button asChild>`, whose Radix Slot merges the
// button's className (and its ref) onto whatever element this renders — swallowing
// those props would silently strip the button styling.
type LoginReturnLinkProps = Omit<ComponentPropsWithRef<"a">, "href"> & {
  /**
   * Stay on `/oidc/login` instead of handing the user back to the application.
   * Only for pages inside a live flow — see resolveLoginReturnTarget.
   */
  preferOidcLogin?: boolean;
  /** The page's tenant when it is not in the URL (see resolveTenantId). */
  tenantId?: string;
};

/**
 * "Back to login" for any page reached from an emailed activation or recovery link.
 *
 * Resolves to the originating application once the server has confirmed it, and to IAM's own
 * login until then. See useLoginReturnTarget and resolveLoginReturnTarget — the two
 * cases need different link elements, which is the whole reason this component exists
 * rather than a bare `<Link to={...}>` at each call site.
 */
export const LoginReturnLink = ({ preferOidcLogin, tenantId, ...rest }: LoginReturnLinkProps) => {
  const location = useLocation();
  const isOidc = location.pathname.startsWith("/oidc");

  // Nothing to confirm: IAM's own sign-in, with no call to the server.
  if (!getReturnTargetInputs(isOidc, preferOidcLogin).needsCheck) {
    return (
      <ReturnLink destination={resolveLoginReturnTarget(isOidc, { preferOidcLogin })} {...rest} />
    );
  }

  return (
    <ConfirmedReturnLink
      isOidc={isOidc}
      preferOidcLogin={preferOidcLogin}
      tenantId={tenantId}
      {...rest}
    />
  );
};

/** IAM's sign-in until the server confirms the application, then the application's origin. */
const ConfirmedReturnLink = ({
  isOidc,
  preferOidcLogin,
  tenantId,
  ...rest
}: LoginReturnLinkProps & { isOidc: boolean }) => (
  <ReturnLink destination={useLoginReturnTarget(isOidc, { preferOidcLogin, tenantId })} {...rest} />
);

const ReturnLink = ({
  destination,
  children,
  ...rest
}: Omit<ComponentPropsWithRef<"a">, "href"> & {
  destination: { href: string; external: boolean };
}) => {
  if (destination.external) {
    return (
      <a href={destination.href} {...rest}>
        {children}
      </a>
    );
  }

  return (
    <Link to={destination.href} {...rest}>
      {children}
    </Link>
  );
};
