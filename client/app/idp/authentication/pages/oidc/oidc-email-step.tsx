import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { useForm } from "react-hook-form";
import { zodResolver } from "@hookform/resolvers/zod";
import { z } from "zod";
import { ArrowRight, Loader } from "lucide-react";
import {
  Form,
  FormControl,
  FormField,
  FormItem,
  FormMessage,
} from "@/components/ui-kits/form/form";
import { useT } from "@seliseblocks/genesis-os/i18n";
import { authService } from "@blocks-idp/authentication/services/auth.service";
import { SSOSigninCard } from "@blocks-idp/authentication/components/sso-signin-card";
import type { IOidcUiTemplate } from "@blocks-idp/authentication/models/oidc-ui-template";
import type { LoginOption } from "@blocks-idp/authentication/models/auth.model";
import {
  startOidcSocialSignIn,
  type OidcSocialSignInContext,
} from "@blocks-idp/authentication/utils/start-oidc-social-sign-in";
import {
  EMAIL_LOOKUP_TIMEOUT_MS,
  classifyLookupError,
  formatRedirectMessage,
  getLookupOutcome,
  isValidEmail,
  toLoginHint,
  type EmailFirstEntry,
} from "@blocks-idp/authentication/utils/email-first.util";

/*
 * The IAM login page's email step (blocks-iam#754, story blocks-os#409): ask for the email first,
 * look up which company sign-in serves it, then go there, offer the matches, or fall back to the
 * usual form ("step 2") with the email kept. Nothing here is written to the URL or to storage.
 */

export type EmailFirstCopy = IOidcUiTemplate["pages"]["emailFirst"];

/** The email step applies: the options are in and IAM says it can change the outcome (rule 10). */
export const isEmailFirstOn = (loginOption: LoginOption | undefined, isOptionsLoading: boolean) =>
  !isOptionsLoading && loginOption?.signIn?.oidc?.emailFirst === true;

export type EmailFirstView = "step1" | "busy" | "redirect" | "choice" | "step2";

export interface EmailFirstState {
  view: EmailFirstView;
  /** The email of the last step 1 (or the hint): prefilled on step 1 and step 2. */
  email: string;
  /** The matches the choice view offers. */
  entries: EmailFirstEntry[];
  /** The match the redirect view is leaving for. */
  redirectEntry?: EmailFirstEntry;
  /** Step 2 after a lookup with no match while the password form is off. */
  noMatch: boolean;
  /** The lookup refused the email as invalid: step 1 shows the invalid-email message. */
  emailInvalid: boolean;
  /** The busy lookup came from the page's login_hint: the skeleton shows instead of step 1. */
  fromHint: boolean;
}

interface EmailFirstFlowOptions {
  /** Options loaded and `signIn.oidc.emailFirst` is true. Nothing runs while false. */
  enabled: boolean;
  clientId: string;
  tenantId?: string;
  /** `login_hint` from the page URL, as given. */
  loginHint?: string;
  /** Arrival error or expired page: a hint is only prefilled, never looked up (C10). */
  hintBlocked: boolean;
  /** This sign-in request already started the hint's match once (D16): prefill only (C8). */
  hintAlreadyStarted: boolean;
  /** Records the once-per-request guard, just before a hint-driven start. */
  recordHintStart: () => void;
  ssoContext: OidcSocialSignInContext;
  showPasswordLogin: boolean;
  /** Step 2 is about to show for this email: prefill the password form. */
  onStep2: (email: string) => void;
  /** The login options are still loading: the page shows its skeleton. */
  optionsLoading?: boolean;
  /** The template's email-step texts; the step's own views need them. */
  copy?: EmailFirstCopy;
  /** Told the shell heading for the current view (undefined: the login page's own). */
  onHeadingChange?: (heading: string | undefined) => void;
  /** Step 2 has appeared: move the focus (password, or the first provider). */
  focusStep2: () => void;
}

interface PendingLookup {
  seq: number;
  controller: AbortController;
  timer?: ReturnType<typeof setTimeout>;
  /** Answered, timed out or cancelled: nothing it returns later is applied. */
  over: boolean;
}

const initialEmailFirstState = (
  loginHint: string | undefined,
  hintBlocked: boolean,
  hintAlreadyStarted: boolean,
): EmailFirstState => {
  const hint = isValidEmail(loginHint) ? (loginHint as string).trim() : "";
  const lookUpHint = hint !== "" && !hintBlocked && !hintAlreadyStarted;
  return {
    view: lookUpHint ? "busy" : "step1",
    email: hint,
    entries: [],
    noMatch: false,
    emailInvalid: false,
    fromHint: lookUpHint,
  };
};

/**
 * State and actions of the email step. Each lookup gets its own AbortController and sequence
 * number and is given up after 10 s (D20): only the answer of the current lookup that arrives in
 * time is applied; a timed-out, superseded or unmounted lookup changes nothing.
 */
export const useEmailFirstFlow = ({
  enabled,
  clientId,
  tenantId,
  loginHint,
  hintBlocked,
  hintAlreadyStarted,
  recordHintStart,
  ssoContext,
  showPasswordLogin,
  onStep2,
  optionsLoading = false,
  copy,
  onHeadingChange,
  focusStep2,
}: EmailFirstFlowOptions) => {
  const [state, setState] = useState<EmailFirstState>(() =>
    initialEmailFirstState(loginHint, hintBlocked, hintAlreadyStarted),
  );
  const pendingRef = useRef<PendingLookup | null>(null);
  const seqRef = useRef(0);
  const mountedRef = useRef(false);
  const hintHandledRef = useRef(false);

  const cancelPending = useCallback(() => {
    const pending = pendingRef.current;
    if (!pending || pending.over) return;
    pending.over = true;
    clearTimeout(pending.timer);
    pending.controller.abort();
  }, []);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      // Checked a moment later: StrictMode's rehearsal unmount remounts at once and must not
      // cancel the lookup; a real unmount clears the timer and aborts the request.
      queueMicrotask(() => {
        if (!mountedRef.current) cancelPending();
      });
    };
  }, [cancelPending]);

  const goToStep2 = (email: string, noMatch: boolean) => {
    onStep2(email);
    setState((s) => ({
      ...s,
      view: "step2",
      email,
      noMatch,
      emailInvalid: false,
      fromHint: false,
    }));
  };

  const startEntry = (entry: EmailFirstEntry, email: string, fromHint: boolean) => {
    setState((s) => ({ ...s, view: "redirect", redirectEntry: entry, email, fromHint: false }));
    if (fromHint) recordHintStart();
    // A failed start already said why in a toast; the usual form is the way on.
    const afterStart = (leaving: boolean) => {
      if (!leaving && mountedRef.current) goToStep2(email, false);
    };
    startOidcSocialSignIn({
      provider: entry.providerConfig.provider,
      providerClientId: entry.clientId,
      oidcContext: ssoContext,
      loginHint: toLoginHint(email),
    })
      .then(afterStart)
      .catch(() => afterStart(false));
  };

  const applyAnswer = (response: unknown, email: string, fromHint: boolean) => {
    const outcome = getLookupOutcome(response);
    if (outcome.kind === "one") startEntry(outcome.entry, email, fromHint);
    else if (outcome.kind === "several") {
      setState((s) => ({ ...s, view: "choice", entries: outcome.entries, email, fromHint: false }));
    } else goToStep2(email, outcome.kind === "none" && !showPasswordLogin);
  };

  const applyError = (error: unknown, email: string) => {
    if (classifyLookupError(error) === "validation") {
      setState((s) => ({ ...s, view: "step1", email, emailInvalid: true, fromHint: false }));
    } else goToStep2(email, false);
  };

  const runLookup = (email: string, fromHint: boolean) => {
    // One lookup at a time: a double click or a repeated Enter sends no second request.
    if (pendingRef.current && !pendingRef.current.over) return;
    seqRef.current += 1;
    const pending: PendingLookup = {
      seq: seqRef.current,
      controller: new AbortController(),
      over: false,
    };
    pendingRef.current = pending;
    const isCurrent = () => mountedRef.current && !pending.over && seqRef.current === pending.seq;
    const settle = () => {
      pending.over = true;
      clearTimeout(pending.timer);
    };

    setState((s) => ({ ...s, view: "busy", email, fromHint, emailInvalid: false, noMatch: false }));
    pending.timer = setTimeout(() => {
      if (!isCurrent()) return;
      pending.over = true;
      pending.controller.abort();
      goToStep2(email, false);
    }, EMAIL_LOOKUP_TIMEOUT_MS);

    authService
      .getLoginOptionsByEmail({ email, clientId, tenantId, signal: pending.controller.signal })
      .then(
        (response) => {
          if (!isCurrent()) return;
          settle();
          applyAnswer(response, email, fromHint);
        },
        (error: unknown) => {
          if (!isCurrent()) return;
          settle();
          applyError(error, email);
        },
      );
  };

  // A valid hint not yet started for this request: looked up once, as if typed (H10, C11).
  useEffect(() => {
    if (!enabled || hintHandledRef.current) return;
    hintHandledRef.current = true;
    if (state.view === "busy" && state.fromHint) runLookup(state.email, true);
  });

  // The view the page shows; none while the step does not apply.
  const view = enabled ? state.view : undefined;
  const heading = emailFirstHeading(view, copy);
  const reportedHeadingRef = useRef<string | undefined>(undefined);
  const focusStep2Ref = useRef(focusStep2);

  useEffect(() => {
    focusStep2Ref.current = focusStep2;
  });

  useEffect(() => {
    if (reportedHeadingRef.current === heading) return;
    reportedHeadingRef.current = heading;
    onHeadingChange?.(heading);
  }, [heading, onHeadingChange]);

  useEffect(() => {
    if (view === "step2") focusStep2Ref.current();
  }, [view]);

  const isStep2 = view === "step2" && !!copy;

  return {
    state,
    view,
    /** The options are loading, or a hint lookup runs: the skeleton stands in for the page. */
    showSkeleton: optionsLoading || (view === "busy" && state.fromHint),
    /** Step 1, the redirect or the choice view: the step's own views replace the form. */
    ownView: !!copy && !!view && view !== "step2",
    /** Step 2: today's form with the step's additions. */
    isStep2,
    /** Step 2 after a lookup with no match while password sign-in is off. */
    showNoMatch: isStep2 && state.noMatch,
    /** Continue on step 1 with an email that passed the form's rule. */
    submitEmail: (email: string) => runLookup(email.trim(), false),
    /** "Sign in another way": step 2 with today's buttons, no no-match message. */
    signInAnotherWay: () => goToStep2(state.email, false),
    /** "Use a different email": back to step 1 with this email (else the last one) in the field. */
    chooseDifferentEmail: (email: string) =>
      setState((s) => ({
        ...s,
        view: "step1",
        email: email || s.email,
        entries: [],
        noMatch: false,
        emailInvalid: false,
        fromHint: false,
      })),
  };
};

/** "Use a different email" / "Sign in another way": a link-styled button, as today's links. */
export const EmailFirstLink = ({
  children,
  onClick,
}: {
  children: ReactNode;
  onClick: () => void;
}) => (
  <button
    type="button"
    className="oidc-sci-fi-link"
    style={{ fontSize: "0.75rem" }}
    onClick={onClick}
  >
    {children}
  </button>
);

interface OidcEmailStepProps {
  copy: EmailFirstCopy;
  /** The email the field starts with (the hint, or the last one). */
  email: string;
  busy: boolean;
  /** The lookup refused the email: show the invalid-email message on the field. */
  invalid: boolean;
  onSubmit: (email: string) => void;
  /** The login page's sign-up line, when sign-up is on. */
  signupLine?: ReactNode;
}

/** Step 1: only the email, Continue, and the sign-up line. */
export const OidcEmailStep = ({
  copy,
  email,
  busy,
  invalid,
  onSubmit,
  signupLine,
}: OidcEmailStepProps) => {
  const { t } = useT("iam.oidc");
  const schema = useMemo(
    () =>
      z.object({
        email: z.string().refine(isValidEmail, t("OIDC_LOGIN_FORM.INVALID_EMAIL")),
      }),
    [t],
  );
  const form = useForm<{ email: string }>({
    defaultValues: { email },
    resolver: zodResolver(schema),
  });
  const { setError } = form;
  const inputRef = useRef<HTMLInputElement | null>(null);

  // Focus on the field when the step appears.
  useEffect(() => {
    inputRef.current?.focus();
  }, []);

  useEffect(() => {
    if (invalid) {
      setError(
        "email",
        { type: "server", message: t("OIDC_LOGIN_FORM.INVALID_EMAIL") },
        { shouldFocus: true },
      );
    }
  }, [invalid, setError, t]);

  const submit = form.handleSubmit((values) => {
    if (!busy) onSubmit(values.email);
  });

  return (
    <>
      <Form {...form}>
        <form onSubmit={submit} className="flex flex-col gap-5 w-full" noValidate>
          <FormField
            control={form.control}
            name="email"
            render={({ field }) => (
              <FormItem>
                <div className="flex flex-col gap-2">
                  <label htmlFor="oidc-email-first" className="oidc-sci-fi-label">
                    {copy.emailLabel}
                  </label>
                  <FormControl>
                    <input
                      id="oidc-email-first"
                      type="email"
                      autoComplete="email"
                      placeholder={t("OIDC_LOGIN_FORM.EMAIL_PLACEHOLDER")}
                      className="oidc-sci-fi-input"
                      aria-invalid={!!form.formState.errors.email}
                      readOnly={busy}
                      {...field}
                      ref={(element) => {
                        field.ref(element);
                        inputRef.current = element;
                      }}
                    />
                  </FormControl>
                  <FormMessage
                    className="text-xs oidc-font-rajdhani"
                    style={{ color: "var(--danger)" }}
                  />
                </div>
              </FormItem>
            )}
          />
          <button
            type="submit"
            disabled={busy}
            aria-busy={busy}
            className="oidc-sci-fi-btn mt-3 w-full flex items-center justify-center gap-2"
          >
            {busy && <Loader size={16} className="oidc-spin-slow" aria-hidden />}
            <span>{copy.continueButton}</span>
            {!busy && <ArrowRight size={16} aria-hidden />}
          </button>
        </form>
      </Form>
      {signupLine}
    </>
  );
};

/** The status row while the browser leaves for the one match (today's auto-start row). */
export const OidcEmailFirstRedirect = ({
  copy,
  entry,
}: {
  copy: EmailFirstCopy;
  entry: EmailFirstEntry;
}) => (
  // <output> is a live status region (role "status"), as today's auto-start row.
  <output
    data-testid="oidc-email-first-redirect"
    className="mb-4 flex items-center gap-3 rounded-lg px-4 py-3"
    style={{
      background: "color-mix(in srgb, var(--accent) 8%, var(--surface))",
      border: "1px solid color-mix(in srgb, var(--accent) 35%, var(--surface))",
    }}
  >
    <Loader
      size={18}
      className="oidc-spin-slow shrink-0"
      style={{ color: "var(--accent)" }}
      aria-hidden
    />
    <span className="text-sm font-semibold break-words" style={{ color: "var(--fg)" }}>
      {formatRedirectMessage(copy.redirectingMessage, entry.label)}
    </span>
  </output>
);

interface OidcEmailFirstChoiceProps {
  copy: EmailFirstCopy;
  entries: EmailFirstEntry[];
  ssoContext: OidcSocialSignInContext;
  email: string;
  onSignInAnotherWay: () => void;
  onUseDifferentEmail: () => void;
}

/** Several matches: one button per entry, by its name, in lookup order (D14). */
export const OidcEmailFirstChoice = ({
  copy,
  entries,
  ssoContext,
  email,
  onSignInAnotherWay,
  onUseDifferentEmail,
}: OidcEmailFirstChoiceProps) => {
  const listRef = useRef<HTMLDivElement>(null);

  // Focus on the first entry when the choice appears.
  useEffect(() => {
    listRef.current?.querySelector("button")?.focus();
  }, []);

  return (
    <div className="flex flex-col gap-4">
      <div ref={listRef} className="grid grid-cols-1 gap-2">
        {entries.map((entry) => (
          <div key={entry.clientId} className="[&_button]:h-auto [&_button]:whitespace-normal">
            <SSOSigninCard
              providerConfig={entry.providerConfig}
              labelMode="short"
              mode="oidc"
              oidcContext={ssoContext}
              loginHint={toLoginHint(email)}
            />
          </div>
        ))}
      </div>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <EmailFirstLink onClick={onSignInAnotherWay}>{copy.signInAnotherWayLink}</EmailFirstLink>
        <EmailFirstLink onClick={onUseDifferentEmail}>{copy.useDifferentEmailLink}</EmailFirstLink>
      </div>
    </div>
  );
};

export type EmailFirstFlow = ReturnType<typeof useEmailFirstFlow>;

/**
 * The shell heading for a view of the email step: the choice view's own, the step's heading on
 * step 1 and the redirect, and none (the login page's heading) on step 2 or without the step.
 */
export const emailFirstHeading = (
  view: EmailFirstView | undefined,
  copy: EmailFirstCopy | undefined,
): string | undefined => {
  if (!view || !copy || view === "step2") return undefined;
  if (view === "choice") return copy.providerChoiceHeading;
  return copy.heading;
};

/** Step 1, the redirect view or the choice view, by the flow's state. */
export const OidcEmailFirstViews = ({
  flow,
  copy,
  ssoContext,
  signupLine,
}: {
  flow: EmailFirstFlow;
  copy: EmailFirstCopy;
  ssoContext: OidcSocialSignInContext;
  signupLine?: ReactNode;
}) => {
  const { state } = flow;
  if (state.view === "redirect" && state.redirectEntry) {
    return <OidcEmailFirstRedirect copy={copy} entry={state.redirectEntry} />;
  }
  if (state.view === "choice") {
    return (
      <OidcEmailFirstChoice
        copy={copy}
        entries={state.entries}
        ssoContext={ssoContext}
        email={state.email}
        onSignInAnotherWay={flow.signInAnotherWay}
        onUseDifferentEmail={() => flow.chooseDifferentEmail(state.email)}
      />
    );
  }
  return (
    <OidcEmailStep
      copy={copy}
      email={state.email}
      busy={state.view === "busy"}
      invalid={state.emailInvalid}
      onSubmit={flow.submitEmail}
      signupLine={signupLine}
    />
  );
};
