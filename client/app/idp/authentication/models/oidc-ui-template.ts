import { tStatic } from "@seliseblocks/genesis-os/i18n";

const IAM_SHARED_MODULE = "iam.shared";
export interface IOidcUiThemePalette {
  primary: string;
  secondary: string;
  background: string;
  surface: string;
  text: string;
  mutedText: string;
  success: string;
  danger: string;
  border: string;
  borderStrong: string;
  accentSoft: string;
  buttonText: string;
}

export interface IOidcUiTemplate {
  layout: { showAnimationPanel: boolean };
  branding: { logoUrlLight: string | null; logoUrlDark: string | null; brandName: string };
  theme: { light: IOidcUiThemePalette; dark: IOidcUiThemePalette };
  pages: {
    login: {
      heading: string;
      emailLabel: string;
      passwordLabel: string;
      forgotPasswordLink: string;
      submitButton: string;
      signupPrompt: string;
      signupLink: string;
      ssoSeparatorText: string;
      activationErrorTitle: string;
      activationErrorMessage: string;
      activateAccountButton: string;
      backToLoginButton: string;
    };
    signup: {
      heading: string;
      firstNameLabel: string;
      lastNameLabel: string;
      emailLabel: string;
      organizationNameLabel: string;
      submitButton: string;
      creatingButton: string;
      termsPrefix: string;
      termsLinkText: string;
      termsLinkUrl: string;
      privacyLinkText: string;
      privacyLinkUrl: string;
      termsConjunction: string;
      loginPrompt: string;
      loginLink: string;
      ssoSeparatorText: string;
      successTitle: string;
      successSubtitle: string;
      emailSentTitle: string;
      emailSentSubtitle: string;
      resendPromptTitle: string;
      resendPromptSubtitle: string;
      resendButton: string;
      loginSentPrompt: string;
      loginSentLink: string;
    };
    forgotPassword: {
      heading: string;
      introText: string;
      emailLabel: string;
      submitButton: string;
      backToLoginButton: string;
      successTitle: string;
      successSubtitle: string;
      resendPromptTitle: string;
      resendPromptSubtitle: string;
      resendButton: string;
      loginPrompt: string;
      loginLink: string;
    };
    resetPassword: {
      heading: string;
      passwordLabel: string;
      confirmPasswordLabel: string;
      logoutFromDevicesLabel: string;
      submitButton: string;
      resettingButton: string;
      missingCodeMessage: string;
      requestNewLinkButton: string;
      backToLoginButton: string;
      successTitle: string;
      successSubtitle: string;
      readyTitle: string;
      readySubtitle: string;
      loginButton: string;
    };
    activation: {
      heading: string;
      firstNameLabel: string;
      lastNameLabel: string;
      passwordLabel: string;
      confirmPasswordLabel: string;
      submitButton: string;
      activatingButton: string;
      successTitle: string;
      successSubtitle: string;
      invalidHeading: string;
      invalidMessage: string;
      expiredHeading: string;
      expiredMessage: string;
      alreadyActiveHeading: string;
      alreadyActiveMessage: string;
      resendButton: string;
      resendSuccessMessage: string;
      resendFailureMessage: string;
      autoConfirmCaptchaText: string;
      autoConfirmProgressText: string;
      autoActivatingLabel: string;
      readyTitle: string;
      readyWithPasswordSubtitle: string;
      readySubtitle: string;
      loginButton: string;
      backToLoginButton: string;
    };
    mfa: { heading: string; submitButton: string; resendButton: string | null };
    accountSelector: { heading: string; subheading: string | null; bodyText: string };
    shared: { footerText: string; helpPrompt: string; supportLinkText: string; supportLinkUrl: string };
    /**
     * The login page's email step (shown when the project asks for the email first). In
     * redirectingMessage, every `{provider}` is replaced by the matched sign-in's name.
     */
    emailFirst: {
      heading: string;
      emailLabel: string;
      continueButton: string;
      providerChoiceHeading: string;
      redirectingMessage: string;
      signInAnotherWayLink: string;
      useDifferentEmailLink: string;
      noMatchMessage: string;
    };
  };
}

export const DEFAULT_OIDC_UI_TEMPLATE: IOidcUiTemplate = {
  layout: { showAnimationPanel: true },
  branding: { logoUrlLight: null, logoUrlDark: null, brandName: "Blocks IAM" },
  theme: {
    light: {
      primary: "#0066b2",
      secondary: "#0084d4",
      background: "#f5f7fb",
      surface: "#ffffff",
      text: "#0c1024",
      mutedText: "#5b6378",
      success: "#16a34a",
      danger: "#dc2626",
      border: "#dde2ec",
      borderStrong: "rgba(0, 102, 178, 0.45)",
      accentSoft: "rgba(0, 102, 178, 0.08)",
      buttonText: "#ffffff",
    },
    dark: {
      primary: "#0066b2",
      secondary: "#00b2ff",
      background: "#050510",
      surface: "#0a0a1a",
      text: "#e8e8f0",
      mutedText: "#5e5e7a",
      success: "#17a34a",
      danger: "#f87171",
      border: "#16162a",
      borderStrong: "rgba(0, 102, 178, 0.35)",
      accentSoft: "rgba(0, 102, 178, 0.10)",
      buttonText: "#ffffff",
    },
  },
  get pages() {
    return {
      login: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_HEADING"),
        emailLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_EMAIL_LABEL"),
        passwordLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_PASSWORD_LABEL"),
        forgotPasswordLink: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.LOGIN_FORGOT_PASSWORD_LINK",
        ),
        submitButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_SUBMIT_BUTTON"),
        signupPrompt: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_SIGNUP_PROMPT"),
        signupLink: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_SIGNUP_LINK"),
        ssoSeparatorText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.LOGIN_SSO_SEPARATOR_TEXT"),
        activationErrorTitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.LOGIN_ACTIVATION_ERROR_TITLE",
        ),
        activationErrorMessage: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.LOGIN_ACTIVATION_ERROR_MESSAGE",
        ),
        activateAccountButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.LOGIN_ACTIVATE_ACCOUNT_BUTTON",
        ),
        backToLoginButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.LOGIN_BACK_TO_LOGIN_BUTTON",
        ),
      },
      signup: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_HEADING"),
        firstNameLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_FIRST_NAME_LABEL"),
        lastNameLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_LAST_NAME_LABEL"),
        emailLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_EMAIL_LABEL"),
        organizationNameLabel: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.SIGNUP_ORGANIZATION_NAME_LABEL",
        ),
        submitButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_SUBMIT_BUTTON"),
        creatingButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_CREATING_BUTTON"),
        termsPrefix: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_TERMS_PREFIX"),
        termsLinkText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_TERMS_LINK_TEXT"),
        termsLinkUrl: "https://selisegroup.com/software-development-terms/",
        privacyLinkText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_PRIVACY_LINK_TEXT"),
        privacyLinkUrl: "https://selisegroup.com/privacy-policy/",
        termsConjunction: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_TERMS_CONJUNCTION"),
        loginPrompt: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_LOGIN_PROMPT"),
        loginLink: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_LOGIN_LINK"),
        ssoSeparatorText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_SSO_SEPARATOR_TEXT"),
        successTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_SUCCESS_TITLE"),
        successSubtitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_SUCCESS_SUBTITLE"),
        emailSentTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_EMAIL_SENT_TITLE"),
        emailSentSubtitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.SIGNUP_EMAIL_SENT_SUBTITLE",
        ),
        resendPromptTitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.SIGNUP_RESEND_PROMPT_TITLE",
        ),
        resendPromptSubtitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.SIGNUP_RESEND_PROMPT_SUBTITLE",
        ),
        resendButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_RESEND_BUTTON"),
        loginSentPrompt: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_LOGIN_SENT_PROMPT"),
        loginSentLink: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SIGNUP_LOGIN_SENT_LINK"),
      },
      forgotPassword: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_HEADING"),
        introText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_INTRO_TEXT"),
        emailLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_EMAIL_LABEL"),
        submitButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_SUBMIT_BUTTON"),
        backToLoginButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_BACK_TO_LOGIN_BUTTON",
        ),
        successTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_SUCCESS_TITLE"),
        successSubtitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_SUCCESS_SUBTITLE",
        ),
        resendPromptTitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_RESEND_PROMPT_TITLE",
        ),
        resendPromptSubtitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_RESEND_PROMPT_SUBTITLE",
        ),
        resendButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_RESEND_BUTTON"),
        loginPrompt: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_LOGIN_PROMPT"),
        loginLink: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.FORGOT_PASSWORD_LOGIN_LINK"),
      },
      resetPassword: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_HEADING"),
        passwordLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_PASSWORD_LABEL"),
        confirmPasswordLabel: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_CONFIRM_PASSWORD_LABEL",
        ),
        logoutFromDevicesLabel: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_LOGOUT_FROM_DEVICES_LABEL",
        ),
        submitButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_SUBMIT_BUTTON"),
        resettingButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_RESETTING_BUTTON",
        ),
        missingCodeMessage: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_MISSING_CODE_MESSAGE",
        ),
        requestNewLinkButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_REQUEST_NEW_LINK_BUTTON",
        ),
        backToLoginButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_BACK_TO_LOGIN_BUTTON",
        ),
        successTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_SUCCESS_TITLE"),
        successSubtitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.RESET_PASSWORD_SUCCESS_SUBTITLE",
        ),
        readyTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_READY_TITLE"),
        readySubtitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_READY_SUBTITLE"),
        loginButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.RESET_PASSWORD_LOGIN_BUTTON"),
      },
      activation: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_HEADING"),
        firstNameLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_FIRST_NAME_LABEL"),
        lastNameLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_LAST_NAME_LABEL"),
        passwordLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_PASSWORD_LABEL"),
        confirmPasswordLabel: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_CONFIRM_PASSWORD_LABEL",
        ),
        submitButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_SUBMIT_BUTTON"),
        activatingButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_ACTIVATING_BUTTON",
        ),
        successTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_SUCCESS_TITLE"),
        successSubtitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_SUCCESS_SUBTITLE"),
        invalidHeading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_INVALID_HEADING"),
        invalidMessage: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_INVALID_MESSAGE"),
        expiredHeading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_EXPIRED_HEADING"),
        expiredMessage: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_EXPIRED_MESSAGE"),
        alreadyActiveHeading: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_ALREADY_ACTIVE_HEADING",
        ),
        alreadyActiveMessage: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_ALREADY_ACTIVE_MESSAGE",
        ),
        resendButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_RESEND_BUTTON"),
        resendSuccessMessage: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_RESEND_SUCCESS_MESSAGE",
        ),
        resendFailureMessage: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_RESEND_FAILURE_MESSAGE",
        ),
        autoConfirmCaptchaText: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_AUTO_CONFIRM_CAPTCHA_TEXT",
        ),
        autoConfirmProgressText: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_AUTO_CONFIRM_PROGRESS_TEXT",
        ),
        autoActivatingLabel: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_AUTO_ACTIVATING_LABEL",
        ),
        readyTitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_READY_TITLE"),
        readyWithPasswordSubtitle: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_READY_WITH_PASSWORD_SUBTITLE",
        ),
        readySubtitle: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_READY_SUBTITLE"),
        loginButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACTIVATION_LOGIN_BUTTON"),
        backToLoginButton: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.ACTIVATION_BACK_TO_LOGIN_BUTTON",
        ),
      },
      mfa: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.MFA_HEADING"),
        submitButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.MFA_SUBMIT_BUTTON"),
        resendButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.MFA_RESEND_BUTTON"),
      },
      accountSelector: {
        heading: "Blocks IAM",
        subheading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACCOUNT_SELECTOR_SUBHEADING"),
        bodyText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.ACCOUNT_SELECTOR_BODY_TEXT"),
      },
      shared: {
        footerText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SHARED_FOOTER_TEXT"),
        helpPrompt: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SHARED_HELP_PROMPT"),
        supportLinkText: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.SHARED_SUPPORT_LINK_TEXT"),
        supportLinkUrl: "https://docs.seliseblocks.com/",
      },
      emailFirst: {
        heading: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.EMAIL_FIRST_HEADING"),
        emailLabel: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.EMAIL_FIRST_EMAIL_LABEL"),
        continueButton: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.EMAIL_FIRST_CONTINUE_BUTTON"),
        providerChoiceHeading: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.EMAIL_FIRST_PROVIDER_CHOICE_HEADING",
        ),
        redirectingMessage: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.EMAIL_FIRST_REDIRECTING_MESSAGE",
        ),
        signInAnotherWayLink: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.EMAIL_FIRST_SIGN_IN_ANOTHER_WAY_LINK",
        ),
        useDifferentEmailLink: tStatic(
          IAM_SHARED_MODULE,
          "OIDC_UI_TEMPLATE.EMAIL_FIRST_USE_DIFFERENT_EMAIL_LINK",
        ),
        noMatchMessage: tStatic(IAM_SHARED_MODULE, "OIDC_UI_TEMPLATE.EMAIL_FIRST_NO_MATCH_MESSAGE"),
      },
    };
  },
};

// Built-in copy for the sign-up page's create-organization opt-in. Deliberately not part of
// IOidcUiTemplate: these labels are not tenant-editable. None of it names the project's
// organization: a user who leaves the box unticked joins it without being told.
export const SIGNUP_ORGANIZATION_CHOICE_COPY = {
  get createOption() {
    return tStatic(IAM_SHARED_MODULE, "SIGNUP_ORGANIZATION_CHOICE.CREATE_OPTION");
  },
  get createHint() {
    return tStatic(IAM_SHARED_MODULE, "SIGNUP_ORGANIZATION_CHOICE.CREATE_HINT");
  },
  get organizationNameHint() {
    return tStatic(IAM_SHARED_MODULE, "SIGNUP_ORGANIZATION_CHOICE.ORGANIZATION_NAME_HINT");
  },
  // The auto-join organization is unavailable and the user may create their own instead.
  get nameRequiredMessage() {
    return tStatic(IAM_SHARED_MODULE, "SIGNUP_ORGANIZATION_CHOICE.NAME_REQUIRED");
  },
  // The auto-join organization is unavailable and creating one from sign-up is off.
  get unavailableMessage() {
    return tStatic(IAM_SHARED_MODULE, "SIGNUP_ORGANIZATION_CHOICE.UNAVAILABLE");
  },
} as const;

// A stored template saved before a field existed comes back with that field as null (the
// server serializes unset string? properties), so null falls back to the default like undefined.
const mergeDefaults = (defaults: unknown, value: unknown): unknown => {
  if (value === undefined || value === null) return structuredClone(defaults);
  if (
    defaults !== null &&
    value !== null &&
    typeof defaults === "object" &&
    typeof value === "object" &&
    !Array.isArray(defaults) &&
    !Array.isArray(value)
  ) {
    return Object.fromEntries(
      Object.entries(defaults).map(([key, defaultValue]) => [
        key,
        mergeDefaults(defaultValue, (value as Record<string, unknown>)[key]),
      ]),
    );
  }
  return value;
};

export const normalizeOidcUiTemplate = (template: IOidcUiTemplate): IOidcUiTemplate =>
  mergeDefaults(DEFAULT_OIDC_UI_TEMPLATE, template) as IOidcUiTemplate;
