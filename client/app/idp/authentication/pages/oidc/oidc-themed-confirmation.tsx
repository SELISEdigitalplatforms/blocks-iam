import type { ReactNode } from "react";
import { CheckCircle2, HelpCircle } from "lucide-react";
import { AppearanceControls } from "@/components/appearance-controls/appearance-controls";
import type { IOidcUiTemplate } from "@blocks-idp/authentication/models/oidc-ui-template";
import { buildOidcThemeStyle, OidcBrand, OidcFooter, useOidcResolvedTheme } from "./oidc-auth-shell";

type Props = Readonly<{
  template: IOidcUiTemplate;
  title: string;
  subtitle: ReactNode;
  actionTitle?: string;
  actionSubtitle?: string;
  action?: ReactNode;
}>;

export function OidcThemedConfirmation({ template, title, subtitle, actionTitle, actionSubtitle, action }: Props) {
  const mode = useOidcResolvedTheme();
  const shared = template.pages.shared;
  // An email address opens the mail app; a new tab would only stay behind empty.
  const supportTarget = shared.supportLinkUrl.startsWith("mailto:") ? undefined : "_blank";

  return (
    <div className="oidc-scifi-root min-h-dvh bg-(--bg) text-(--fg)" style={buildOidcThemeStyle(template.theme[mode])}>
      <main className="mx-auto flex min-h-dvh w-full max-w-2xl items-center px-4 py-8">
        <section className="w-full border border-(--border) bg-(--surface) p-6 sm:p-10">
          <div className="flex items-center justify-between gap-4">
            <OidcBrand
              logoUrl={mode === "dark" ? template.branding.logoUrlDark : template.branding.logoUrlLight}
              brandName={template.branding.brandName}
            />
            <AppearanceControls />
          </div>
          <div className="flex flex-col items-center py-10 text-center">
            <CheckCircle2 className="h-14 w-14 text-(--success)" aria-hidden />
            <h1 className="mt-5 text-2xl font-semibold">{title}</h1>
            <div className="mt-3 text-base leading-relaxed text-(--muted)">{subtitle}</div>
          </div>
          {action && (
            <div className="flex flex-col gap-4 border-y border-(--border) py-6 sm:flex-row sm:items-center sm:justify-between">
              <div>
                {actionTitle && <p className="font-semibold">{actionTitle}</p>}
                {actionSubtitle && <p className="mt-1 text-sm text-(--muted)">{actionSubtitle}</p>}
              </div>
              {action}
            </div>
          )}
          <div className="mt-6 flex flex-col items-center justify-between gap-3 text-sm text-(--muted) sm:flex-row">
            <OidcFooter footerText={shared.footerText} />
            <span className="inline-flex items-center gap-1.5">
              <HelpCircle className="h-4 w-4 text-(--accent)" aria-hidden />
              {shared.helpPrompt}
              <a className="font-medium text-(--accent)" href={shared.supportLinkUrl} target={supportTarget} rel="noreferrer">{shared.supportLinkText}</a>
            </span>
          </div>
        </section>
      </main>
    </div>
  );
}
