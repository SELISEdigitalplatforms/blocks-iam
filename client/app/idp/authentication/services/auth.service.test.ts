import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mockHttpClientFactory } from "@/test-utils/__mocks__";
import { AuthService } from "./auth.service";
import { AUTH_ENDPOINTS } from "../constants/endpoint.constant";
import {
  mockSigninPayload,
  mockSigninResponse,
  mockSignupPayload,
  mockSignupResponse,
  mockVerifyMfaPayload,
  mockVerifyMfaResponse,
} from "../../test-utils/__mocks__";

vi.mock("@/lib/http-client", () => mockHttpClientFactory());

describe("AuthService", () => {
  let service: AuthService;

  beforeEach(() => {
    service = new AuthService();
    vi.clearAllMocks();
  });

  afterEach(() => {
    vi.clearAllMocks();
  });

  // ─── signinByEmail ──────────────────────────────────────────────────────────
  describe("signinByEmail", () => {
    it("should POST JSON credentials to the LOGIN endpoint", async () => {
      vi.mocked(http.post).mockResolvedValue(mockSigninResponse);

      const result = await service.signinByEmail(mockSigninPayload);

      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.LOGIN,
        {
          username: mockSigninPayload.username,
          password: mockSigninPayload.password,
          clientId: mockSigninPayload.clientId || "",
        },
        undefined,
        { skipTokenRotation: true },
      );
      expect(result).toEqual(mockSigninResponse);
    });

    it("should throw when the API call fails", async () => {
      vi.mocked(http.post).mockRejectedValue(new Error("Network error"));

      await expect(service.signinByEmail(mockSigninPayload)).rejects.toThrow("Network error");
    });
  });

  // ─── verifyMfa ──────────────────────────────────────────────────────────────
  describe("verifyMfa", () => {
    it("should POST form-encoded MFA payload to the OIDC token endpoint", async () => {
      vi.mocked(http.post).mockResolvedValue(mockVerifyMfaResponse);

      const result = await service.verifyMfa(mockVerifyMfaPayload);

      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.OIDC_TOKEN,
        expect.any(URLSearchParams),
        {
          "Content-Type": "application/x-www-form-urlencoded",
        },
      );

      const body = vi.mocked(http.post).mock.calls[0][1] as URLSearchParams;
      expect(body.get("grant_type")).toBe("mfa_code");
      expect(body.get("code")).toBe(mockVerifyMfaPayload.code);
      expect(body.get("mfa_id")).toBe(mockVerifyMfaPayload.mfa_id);
      expect(body.get("mfa_type")).toBe(mockVerifyMfaPayload.mfa_type.toString());
      expect(result).toEqual(mockVerifyMfaResponse);
    });

    it("should throw when the API call fails", async () => {
      vi.mocked(http.post).mockRejectedValue(new Error("Network error"));

      await expect(service.verifyMfa(mockVerifyMfaPayload)).rejects.toThrow("Network error");
    });
  });

  // ─── signupByEmail ──────────────────────────────────────────────────────────
  describe("signupByEmail", () => {
    it("should POST to the SIGNUP endpoint with payload", async () => {
      vi.mocked(http.post).mockResolvedValue(mockSignupResponse);

      const result = await service.signupByEmail(mockSignupPayload);

      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.SIGNUP,
        { ...mockSignupPayload, isSsoSignup: false },
        {},
        undefined,
      );
      expect(result).toEqual(mockSignupResponse);
    });

    it("should throw when the API call fails", async () => {
      vi.mocked(http.post).mockRejectedValue(new Error("Network error"));

      await expect(service.signupByEmail(mockSignupPayload)).rejects.toThrow("Network error");
    });

    it("H14: drops a false creation flag and its name from the request (Join)", async () => {
      vi.mocked(http.post).mockResolvedValue(mockSignupResponse);

      await service.signupByEmail({
        ...mockSignupPayload,
        createOrganizationDuringSignup: false,
        organizationName: "Typed Then Switched To Join",
      });

      const body = vi.mocked(http.post).mock.calls[0][1] as Record<string, unknown>;
      expect(body).not.toHaveProperty("createOrganizationDuringSignup");
      expect(body).not.toHaveProperty("organizationName");
    });

    it("H14: sends the creation flag with the name (Create)", async () => {
      vi.mocked(http.post).mockResolvedValue(mockSignupResponse);

      await service.signupByEmail({
        ...mockSignupPayload,
        createOrganizationDuringSignup: true,
        organizationName: "AJ Org 2",
      });

      expect(vi.mocked(http.post).mock.calls[0][1]).toEqual(
        expect.objectContaining({
          createOrganizationDuringSignup: true,
          organizationName: "AJ Org 2",
        }),
      );
    });
  });

  // ─── logout ─────────────────────────────────────────────────────────────────
  describe("logout", () => {
    it("should POST to the LOGOUT endpoint", async () => {
      vi.mocked(http.post).mockResolvedValue(undefined);

      await service.logout();

      expect(http.post).toHaveBeenCalledWith(AUTH_ENDPOINTS.LOGOUT, {});
    });

    it("should throw when the API call fails", async () => {
      vi.mocked(http.post).mockRejectedValue(new Error("Network error"));

      await expect(service.logout()).rejects.toThrow("Network error");
    });
  });

  // ─── logoutAll ──────────────────────────────────────────────────────────────
  describe("logoutAll", () => {
    it("should POST once to the LOGOUT_ALL endpoint", async () => {
      vi.mocked(http.post).mockResolvedValue(undefined);

      await service.logoutAll();

      expect(AUTH_ENDPOINTS.LOGOUT_ALL).toBe("/api/auth/logout-all");
      expect(http.post).toHaveBeenCalledTimes(1);
      expect(http.post).toHaveBeenCalledWith(AUTH_ENDPOINTS.LOGOUT_ALL, {});
    });

    it("should throw when the API call fails", async () => {
      vi.mocked(http.post).mockRejectedValue(new Error("Network error"));

      await expect(service.logoutAll()).rejects.toThrow("Network error");
    });
  });

  // ─── signinByEmail (client id side effects) ──────────────────────────────────
  describe("signinByEmail client id handling", () => {
    it("persists clientId to sessionStorage when provided", async () => {
      vi.mocked(http.post).mockResolvedValue(mockSigninResponse);
      await service.signinByEmail({ ...mockSigninPayload, clientId: "client-9" });
      expect(sessionStorage.getItem("blocks-auth-client-id")).toBe("client-9");
    });

    it("removes the stored clientId when none is provided", async () => {
      sessionStorage.setItem("blocks-auth-client-id", "stale");
      vi.mocked(http.post).mockResolvedValue(mockSigninResponse);
      await service.signinByEmail(mockSigninPayload);
      expect(sessionStorage.getItem("blocks-auth-client-id")).toBeNull();
    });

    it("forwards a captchaCode into the request body when present", async () => {
      vi.mocked(http.post).mockResolvedValue(mockSigninResponse);
      await service.signinByEmail({ ...mockSigninPayload, captchaCode: "cap-1" });
      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.LOGIN,
        expect.objectContaining({ captchaCode: "cap-1" }),
        undefined,
        { skipTokenRotation: true },
      );
    });
  });

  // ─── verifyOidc ──────────────────────────────────────────────────────────────
  describe("verifyOidc", () => {
    it("sends only code + state when a state is present", async () => {
      vi.mocked(http.post).mockResolvedValue({ ok: true });
      await service.verifyOidc({ code: "c1", state: "s1", clientId: "ignored" });
      expect(http.post).toHaveBeenCalledWith(AUTH_ENDPOINTS.TOKEN_EXCHANGE, {
        code: "c1",
        state: "s1",
      });
    });

    it("falls back to legacy fields when no state is provided", async () => {
      vi.mocked(http.post).mockResolvedValue({ ok: true });
      await service.verifyOidc({
        code: "c2",
        clientId: "cid",
        redirectUri: "https://cb",
        codeVerifier: "verifier",
        tenantId: "t1",
      });
      expect(http.post).toHaveBeenCalledWith(AUTH_ENDPOINTS.TOKEN_EXCHANGE, {
        code: "c2",
        client_id: "cid",
        redirect_uri: "https://cb",
        code_verifier: "verifier",
        tenant_id: "t1",
      });
    });
  });

  // ─── getLoginOptions ─────────────────────────────────────────────────────────
  describe("getLoginOptions", () => {
    it("GETs the plain endpoint with empty headers when no tenant is given", async () => {
      vi.mocked(http.get).mockResolvedValue({ allowedGrantTypes: [] });
      await service.getLoginOptions();
      expect(http.get).toHaveBeenCalledWith(AUTH_ENDPOINTS.GET_LOGIN_OPTIONS, {}, undefined);
    });

    it("adds the tenant query, blocks-key header, and skip option when a tenant is given", async () => {
      vi.mocked(http.get).mockResolvedValue({ allowedGrantTypes: [] });
      await service.getLoginOptions("tenant-7");
      expect(http.get).toHaveBeenCalledWith(
        `${AUTH_ENDPOINTS.GET_LOGIN_OPTIONS}?tenantId=tenant-7`,
        { "X-Blocks-Key": "tenant-7" },
        { skipBlocksKey: true },
      );
    });

    it("adds the OIDC client id when one is given", async () => {
      vi.mocked(http.get).mockResolvedValue({ allowedGrantTypes: [] });
      await service.getLoginOptions("tenant-7", "app 1");
      expect(http.get).toHaveBeenCalledWith(
        `${AUTH_ENDPOINTS.GET_LOGIN_OPTIONS}?tenantId=tenant-7&client_id=app+1`,
        { "X-Blocks-Key": "tenant-7" },
        { skipBlocksKey: true },
      );
    });
  });
  // ─── getLoginOptionsByEmail (blocks-iam#754, H2, AC12, D20) ─────────────────
  describe("getLoginOptionsByEmail", () => {
    it("POSTs the email and client id in the body with the page's project key and no root key", async () => {
      vi.mocked(http.post).mockResolvedValue({ method: "password", providers: [] });
      const signal = new AbortController().signal;
      const result = await service.getLoginOptionsByEmail({
        email: "rafi@selisegroup.com",
        clientId: "app-1",
        tenantId: "proj-1",
        signal,
      });
      expect(result).toEqual({ method: "password", providers: [] });
      expect(http.post).toHaveBeenCalledTimes(1);
      expect(http.post).toHaveBeenCalledWith(
        "/api/auth/login-options/by-email",
        { email: "rafi@selisegroup.com", client_id: "app-1" },
        { "X-Blocks-Key": "proj-1" },
        { skipBlocksKey: true, signal },
      );
    });

    it("without a tenant sends no explicit key and keeps the client's default key, still with the signal", async () => {
      vi.mocked(http.post).mockResolvedValue({ method: "password", providers: [] });
      const signal = new AbortController().signal;
      await service.getLoginOptionsByEmail({ email: "a@b.co", clientId: "app-1", signal });
      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.GET_LOGIN_OPTIONS_BY_EMAIL,
        { email: "a@b.co", client_id: "app-1" },
        {},
        { signal },
      );
    });

    it("never puts the email in the URL", async () => {
      vi.mocked(http.post).mockResolvedValue({ method: "password", providers: [] });
      await service.getLoginOptionsByEmail({ email: "a@b.co", clientId: "c", tenantId: "t" });
      const [url] = vi.mocked(http.post).mock.calls[0];
      expect(url).not.toContain("a@b.co");
      expect(url).not.toContain("?");
    });
  });

  // ─── signinByOidcEmail (login_hint, blocks-iam#754, H3, H8, C19) ────────────
  describe("signinByOidcEmail", () => {
    const basePayload = {
      provider: "microsoft",
      clientId: "app-1",
      redirectUri: "https://app.example/cb",
      scope: "openid",
      state: "s1",
      nonce: "n1",
      code_challenge: "cc",
      code_challenge_method: "S256",
      tenantId: "proj-1",
      provider_client_id: "ms-a",
      provider_redirect_uri: "https://iam.example/oidc/microsoft/callback/proj-1",
    };
    const todaysBody = {
      provider: "microsoft",
      client_id: "app-1",
      redirect_uri: "https://app.example/cb",
      scope: "openid",
      state: "s1",
      nonce: "n1",
      code_challenge: "cc",
      code_challenge_method: "S256",
      tenant_id: "proj-1",
      provider_client_id: "ms-a",
      provider_redirect_uri: "https://iam.example/oidc/microsoft/callback/proj-1",
    };
    const options = { absoluteUrl: true, skipTokenRotation: true, skipBlocksKey: true };

    it("C19: without a login hint the body has exactly today's keys", async () => {
      vi.mocked(http.post).mockResolvedValue({ authorizationUrl: "https://p" });
      await service.signinByOidcEmail(basePayload);
      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.OIDC_LOGIN,
        todaysBody,
        { "X-Blocks-Key": "proj-1" },
        options,
      );
      const body = vi.mocked(http.post).mock.calls[0][1] as Record<string, unknown>;
      expect(Object.keys(body)).not.toContain("login_hint");
    });

    it("H3, H8: adds login_hint to the body when a hint is given", async () => {
      vi.mocked(http.post).mockResolvedValue({ authorizationUrl: "https://p" });
      await service.signinByOidcEmail({ ...basePayload, loginHint: "rafi@selisegroup.com" });
      expect(http.post).toHaveBeenCalledWith(
        AUTH_ENDPOINTS.OIDC_LOGIN,
        { ...todaysBody, login_hint: "rafi@selisegroup.com" },
        { "X-Blocks-Key": "proj-1" },
        options,
      );
    });
  });
});
