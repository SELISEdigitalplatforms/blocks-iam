import { AlertCircle, SearchX } from "lucide-react";
import { useT } from "@seliseblocks/genesis-os/i18n";
import { DEFAULT_OIDC_UI_TEMPLATE } from "@blocks-idp/authentication/models/oidc-ui-template";
import { useLoginReturnTarget } from "@blocks-idp/authentication/hooks/use-return-target";
import { LoginReturnLink } from "@blocks-idp/authentication/components/login-return-link";
import { OidcAuthShell, OidcFooter } from "./oidc-auth-shell";
import { OIDC_ERROR_PANEL } from "./oidc-panel-config";
import { PanelFailure, TONE_CLASSES } from "./error-screen";

export type OidcLoginUnavailableReason = "not-found" | "failed";

type OidcLoginUnavailableProps = Readonly<{
  reason: OidcLoginUnavailableReason;
  /** Asks for the page's settings again. Only offered when the failure may pass ("failed"). */
  onRetry?: () => void;
}>;

/**
 * What the OIDC login page shows when it cannot load the settings it is drawn from.
 *
 * "not-found": the server answered 404, so the tenant or application in the link does not
 * exist. Asking again gives the same answer, so there is no "Try again", only the way back
 * to the application. "failed": any other error (5xx, network), which may pass, so the user
 * gets a "Try again" button.
 *
 * Drawn with the default template: the tenant's own could not be loaded.
 */
export const OidcLoginUnavailable = ({ reason, onRetry }: OidcLoginUnavailableProps) => {
  const { t } = useT("iam.oidc");
  const template = DEFAULT_OIDC_UI_TEMPLATE;
  const notFound = reason === "not-found";
  const title = notFound ? t("OIDC_SIGNIN.NOT_FOUND_TITLE") : t("OIDC_SIGNIN.LOAD_FAILED_TITLE");
  const message = notFound
    ? t("OIDC_SIGNIN.NOT_FOUND_MESSAGE")
    : t("OIDC_SIGNIN.LOAD_FAILED_MESSAGE");
  const Icon = notFound ? SearchX : AlertCircle;
  const tone = TONE_CLASSES[notFound ? "warn" : "danger"];
  // Only the application's own address, once the server confirms it: IAM's /oidc/login would be
  // this same failing page, so while the check is pending or has failed there is no link at all.
  const returnsToApplication = useLoginReturnTarget(true).external;

  return (
    <OidcAuthShell
      panelConfig={OIDC_ERROR_PANEL}
      // No side panel: the shared error panel narrates a provider callback, which is not what
      // happened here, and this tenant's own panel settings could not be loaded.
      showAnimationPanel={false}
      theme={template.theme}
      logoUrlLight={template.branding.logoUrlLight}
      logoUrlDark={template.branding.logoUrlDark}
      brandName={template.branding.brandName}
      heading={title}
      headingDimFirst={0}
      headingAlign="center"
      successTitle=""
      successSubtitle=""
      showCorners={false}
      footerNote={<OidcFooter footerText={template.pages.shared.footerText} />}
    >
      <PanelFailure message={title} />
      <div
        role="alert"
        data-testid="oidc-login-unavailable"
        className="flex flex-col items-center gap-6 text-center oidc-animate-fade-up"
      >
        <div
          className={`flex h-16 w-16 items-center justify-center rounded-full border ${tone.ring}`}
        >
          <Icon className={`h-8 w-8 ${tone.icon}`} aria-hidden />
        </div>

        <p className="max-w-sm text-sm leading-relaxed text-(--fg)">{message}</p>

        {!notFound && onRetry && (
          <button
            type="button"
            onClick={onRetry}
            className="oidc-sci-fi-btn flex w-full items-center justify-center"
          >
            {t("OIDC_SIGNIN.TRY_AGAIN")}
          </button>
        )}

        {returnsToApplication && (
          <LoginReturnLink
            className={
              notFound
                ? "oidc-sci-fi-btn flex w-full items-center justify-center"
                : "text-sm text-(--muted) underline underline-offset-4"
            }
          >
            {t("ERROR_SCREEN.BACK_TO_APPLICATION")}
          </LoginReturnLink>
        )}

        <p className="text-xs text-(--muted)">{t("ERROR_SCREEN.CONTACT_ADMIN")}</p>
      </div>
    </OidcAuthShell>
  );
};
