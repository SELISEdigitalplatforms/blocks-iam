export interface ISignupByEmailPayload {
  email: string;
  firstName: string;
  lastName: string;
  captchaCode: string;
  createOrganizationDuringSignup?: boolean;
  organizationName?: string;
  // Carried into the activation email so the user returns to the application they
  // signed up from rather than the IAM root login.
  clientId?: string;
  redirectUri?: string;
}
export interface ISignupByEmailResponse {
  itemId: string | null;
  errors: unknown | null;
  isSuccess: boolean;
}

export interface ISigninByEmailPayload {
  username: string;
  password: string;
  clientId?: string;
  state?: string;
  nonce?: string;
  scope?: string;
  redirectUri?: string;
  captchaCode?: string;
}
/**
 * An MFA challenge is delivered as a 200 whose body carries `error: "mfa_enabled"`
 * plus the handle needed to answer it. The HTTP client only rejects non-2xx, so a
 * challenge resolves like a success and callers must check `mfa_required` before
 * treating the response as a completed login.
 */
export interface IMfaChallengeFields {
  error?: string;
  error_description?: string;
  mfa_required?: boolean;
  mfa_id?: string;
  mfa_type?: number;
  mfa_methods?: string | null;
}

export interface ISigninByEmailResponse extends IMfaChallengeFields {
  access_token: string;
  token_type: string;
  expires_in: number;
  refresh_token: string;
  /** `"disabled"` when the sign-in succeeded into a disabled organization; absent otherwise. */
  org_status?: string;
}
export interface IVerifyMfaPayload {
  code: string;
  mfa_id: string;
  mfa_type: number;
}

export interface IVerifyMfaResponse {
  access_token: string;
  token_type: string;
  expires_in: number;
  refresh_token: string;
}

export interface LoginOptionSsoInfo {
  provider: string;
  audience: string;
  isAvailable?: boolean;
  [key: string]: unknown;
}

export interface LoginOption {
  allowedGrantTypes: string[];
  ssoInfo?: LoginOptionSsoInfo[];
  /**
   * What works in each place for this app. `oidc.emailFirst` is true when the IAM login page asks for
   * the email first; absent (older servers) or anything but true means it does not.
   */
  signIn?: {
    embedded?: { password?: boolean; social?: boolean };
    oidc?: { password?: boolean; social?: boolean; emailFirst?: boolean };
  };
  [key: string]: unknown;
}

/** Body of `POST /api/auth/login-options/by-email` as the IAM login page sends it. */
export interface ILoginOptionsByEmailPayload {
  email: string;
  client_id: string;
}

/** The provider entries that serve the email's domain (`ssoInfo` items), or none. */
export interface ILoginOptionsByEmailResponse {
  method: "provider" | "password";
  providers: LoginOptionSsoInfo[];
}

export interface IOidcTokenExchangeResponse {
  access_token?: string;
  refresh_token?: string;
  [key: string]: unknown;
}

export interface IOidcLoginResponse {
  authorizationUrl?: string;
  error?: string;
  [key: string]: unknown;
}

export interface IOidcSelectAccountResponse {
  redirect_url?: string;
  [key: string]: unknown;
}

export interface IActivateAccountPayload {
  code: string;
  password: string;
  captchaCode?: string;
  mailPurpose?: string;
  preventPostEvent?: boolean;
}

export interface IActivateAccountResponse {
  isSuccess: boolean;
  errors?: unknown;
}

export interface IRecoverAccountPayload {
  email: string;
  captchaCode?: string;
}

export interface IRecoverAccountResponse {
  isSuccess: boolean;
  errors?: unknown;
}
