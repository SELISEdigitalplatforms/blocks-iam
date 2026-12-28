import { serviceInstances } from "@/lib/http-client";
import {
  ISigninByEmailPayload,
  ISigninByEmailResponse,
  ISignupByEmailPayload,
  ISignupByEmailResponse,
  IVerifyMfaPayload,
  IVerifyMfaResponse,
  IActivateAccountPayload,
  IActivateAccountResponse,
  IRecoverAccountPayload,
  IRecoverAccountResponse,
  LoginOption,
  ILoginOptionsByEmailPayload,
  ILoginOptionsByEmailResponse,
  IOidcTokenExchangeResponse,
  IOidcLoginResponse,
  IOidcSelectAccountResponse,
} from "@blocks-idp/authentication/models/auth.model";
import { AUTH_ENDPOINTS } from "../constants/endpoint.constant";

export class AuthService {
  signinByEmail(payload: ISigninByEmailPayload): Promise<ISigninByEmailResponse> {
    if (payload.clientId) {
      sessionStorage.setItem("blocks-auth-client-id", payload.clientId);
    } else {
      sessionStorage.removeItem("blocks-auth-client-id");
    }

    return serviceInstances.idpService.post(
      AUTH_ENDPOINTS.LOGIN,
      {
        username: payload.username,
        password: payload.password,
        clientId: payload.clientId || "",
        ...(payload.captchaCode ? { captchaCode: payload.captchaCode } : {}),
      },
      undefined,
      {
        skipTokenRotation: true,
      },
    );
  }

  verifyMfa(payload: IVerifyMfaPayload): Promise<IVerifyMfaResponse> {
    const body = new URLSearchParams();
    body.append("grant_type", "mfa_code");
    body.append("code", payload.code);
    body.append("mfa_id", payload.mfa_id);
    body.append("mfa_type", payload.mfa_type.toString());
    return serviceInstances.idpService.post(AUTH_ENDPOINTS.OIDC_TOKEN, body, {
      "Content-Type": "application/x-www-form-urlencoded",
    });
  }

  verifyOidc(payload: {
    code: string;
    clientId?: string;
    redirectUri?: string;
    codeVerifier?: string;
    tenantId?: string;
    state?: string;
  }): Promise<IOidcTokenExchangeResponse> {
    const body: Record<string, string> = {
      code: payload.code,
    };

    // If state is provided, backend will use it to retrieve code_verifier from cache
    if (payload.state) {
      body.state = payload.state;
    } else {
      // Legacy support: send clientId, redirectUri, codeVerifier if no state
      if (payload.clientId) body.client_id = payload.clientId;
      if (payload.redirectUri) body.redirect_uri = payload.redirectUri;
      if (payload.codeVerifier) body.code_verifier = payload.codeVerifier;
    }

    if (payload.tenantId) {
      body.tenant_id = payload.tenantId;
    }

    return serviceInstances.idpService.post(AUTH_ENDPOINTS.TOKEN_EXCHANGE, body);
  }

  signupByEmail(
    payload: ISignupByEmailPayload,
    tenantId?: string,
  ): Promise<ISignupByEmailResponse> {
    const headers: Record<string, string> = {};
    if (tenantId) {
      headers["X-Blocks-Key"] = tenantId;
    }
    const { createOrganizationDuringSignup, organizationName, clientId, redirectUri, ...rest } =
      payload;
    return serviceInstances.idpService.post(
      AUTH_ENDPOINTS.SIGNUP,
      {
        ...rest,
        isSsoSignup: false,
        ...(clientId ? { clientId } : {}),
        ...(redirectUri ? { redirectUri } : {}),
        // Only sent when the tenant asked for an org name — the server rejects
        // the flag without a name, so never send a half-filled pair.
        ...(createOrganizationDuringSignup && organizationName
          ? { createOrganizationDuringSignup: true, organizationName }
          : {}),
      },
      headers,
      tenantId ? { skipBlocksKey: true } : undefined,
    );
  }

  activateAccount(payload: IActivateAccountPayload): Promise<IActivateAccountResponse> {
    return serviceInstances.idpService.post(AUTH_ENDPOINTS.ACTIVATE_ACCOUNT, payload);
  }

  recoverAccount(payload: IRecoverAccountPayload): Promise<IRecoverAccountResponse> {
    return serviceInstances.idpService.post(AUTH_ENDPOINTS.RECOVER, payload);
  }

  /** With a clientId, the IAM login page's options for that OIDC application. */
  getLoginOptions(tenantId?: string, clientId?: string): Promise<LoginOption> {
    const params = new URLSearchParams();
    if (tenantId) params.set("tenantId", tenantId);
    if (clientId) params.set("client_id", clientId);
    const query = params.toString();
    const url = query
      ? `${AUTH_ENDPOINTS.GET_LOGIN_OPTIONS}?${query}`
      : AUTH_ENDPOINTS.GET_LOGIN_OPTIONS;
    const headers: Record<string, string> = tenantId ? { "X-Blocks-Key": tenantId } : {};
    return serviceInstances.idpService.get(
      url,
      headers,
      tenantId ? { skipBlocksKey: true } : undefined,
    );
  }

  /**
   * The IAM login page's email step: which provider entries of the page's project and OIDC client
   * serve this email's domain. The email travels in the body only, never in the query string. The
   * project key is the page's tenant, as for getLoginOptions; `signal` lets the page give up.
   */
  getLoginOptionsByEmail({
    email,
    clientId,
    tenantId,
    signal,
  }: {
    email: string;
    clientId: string;
    tenantId?: string;
    signal?: AbortSignal;
  }): Promise<ILoginOptionsByEmailResponse> {
    const body: ILoginOptionsByEmailPayload = { email, client_id: clientId };
    const headers: Record<string, string> = tenantId ? { "X-Blocks-Key": tenantId } : {};
    return serviceInstances.idpService.post(
      AUTH_ENDPOINTS.GET_LOGIN_OPTIONS_BY_EMAIL,
      body,
      headers,
      tenantId ? { skipBlocksKey: true, signal } : { signal },
    );
  }

  logout() {
    return serviceInstances.idpService.post(AUTH_ENDPOINTS.LOGOUT, {});
  }

  /** Signs the caller out of every session, this device included. */
  logoutAll() {
    return serviceInstances.idpService.post(AUTH_ENDPOINTS.LOGOUT_ALL, {});
  }

  signinByOidcEmail(payload: {
    provider?: string;
    clientId: string;
    redirectUri: string;
    scope?: string;
    state?: string;
    nonce?: string;
    code_challenge?: string;
    code_challenge_method?: string;
    tenantId?: string;
    provider_client_id: string;
    provider_redirect_uri: string;
    /** "signup" when the social sign-in starts on the sign-up page; otherwise a log in. */
    intent?: "login" | "signup";
    /** The email the user gave the email step, sent on to Google and Microsoft. Absent: today's body. */
    loginHint?: string;
  }): Promise<IOidcLoginResponse> {
    const tenantId = payload.tenantId?.trim();

    const headers: Record<string, string> = tenantId ? { "X-Blocks-Key": tenantId } : {};
    return serviceInstances.idpService.post(
      AUTH_ENDPOINTS.OIDC_LOGIN,
      {
        ...(payload.provider && { provider: payload.provider }),
        client_id: payload.clientId,
        redirect_uri: payload.redirectUri,
        scope: payload.scope,
        state: payload.state,
        nonce: payload.nonce,
        code_challenge: payload.code_challenge,
        code_challenge_method: payload.code_challenge_method,
        tenant_id: tenantId,
        provider_client_id: payload.provider_client_id,
        provider_redirect_uri: payload.provider_redirect_uri,
        ...(payload.intent && { intent: payload.intent }),
        ...(payload.loginHint && { login_hint: payload.loginHint }),
      },
      headers,
      {
        absoluteUrl: true,
        skipTokenRotation: true,
        skipBlocksKey: true,
      },
    );
  }

  selectOidcAccount(payload: {
    userId: string;
    tenantId: string;
    clientId: string;
    redirectUri: string;
    scope?: string;
    state?: string;
    nonce?: string;
    code_challenge?: string;
    code_challenge_method?: string;
  }): Promise<IOidcSelectAccountResponse> {
    const headers: Record<string, string> = payload.tenantId
      ? { "X-Blocks-Key": payload.tenantId }
      : {};
    return serviceInstances.idpService.post(
      AUTH_ENDPOINTS.OIDC_LOGIN_SELECT_ACCOUNT,
      {
        user_id: payload.userId,
        tenant_id: payload.tenantId,
        client_id: payload.clientId,
        redirect_uri: payload.redirectUri,
        scope: payload.scope,
        state: payload.state,
        nonce: payload.nonce,
        code_challenge: payload.code_challenge,
        code_challenge_method: payload.code_challenge_method,
      },
      headers,
      {
        skipTokenRotation: true,
        skipBlocksKey: true,
      },
    );
  }
}

export const authService = new AuthService();
