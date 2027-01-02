# Blocks IAM

Blocks IAM is the identity and access management service of the SELISE `<Blocks/>` platform: an **ASP.NET Core** API (Genesis-backed) with a **React** (Vite, TypeScript) single-page application built into `server/Api/wwwroot`, plus a background **Worker**. It implements sign-in and sign-up (including social and GitHub SSO), OIDC flows and client management, sessions and devices, MFA, tokens and personal access tokens, and the IAM domain itself (users, organizations, roles and permission grants) consumed by the other Blocks services.

## Project structure

```
blocks-iam/
├── client/                      # React + Vite + TypeScript
│   ├── app/                     # Application code (idp, cross-modules, pages, routes,
│   │                            #   components, guards, hooks, lib, providers, …)
│   ├── public/                  # Static assets copied as-is by Vite
│   ├── index.html
│   ├── vite.config.ts           # build.outDir → ../server/Api/wwwroot; `BLOCKS_*` env prefix
│   ├── package.json
│   └── .env.example             # Copy to .env (see below)
├── server/
│   ├── Api/                     # Web host (Kestrel, Genesis, controllers)
│   │   ├── Controllers/         # Authentication, Authorization, OIDC clients, IdP sessions,
│   │   │                        #   devices, MFA, security, token management, IAM
│   │   ├── wwwroot/             # Client app output from Vite (generated; do not edit by hand)
│   │   ├── Program.cs
│   │   └── GlobalApiRoutePrefixConvention.cs
│   ├── Worker/                  # Background worker (message consumers)
│   ├── Authentication.DomainService/  # Auth flows, OIDC, sessions, tokens
│   ├── Iam.DomainService/       # Users, organizations, roles, permissions
│   ├── Mfa.DomainService/       # Multi-factor authentication
│   ├── Captcha.Driver/          # Captcha provider integration
│   ├── XUnitTest/               # Backend unit tests (xUnit)
│   └── BlocksIAM.sln            # Solution: Api, domain projects, Worker, XUnitTest
├── e2e/                         # Playwright end-to-end tests (see e2e/README.md)
├── scripts/                     # scan.sh and deploy.sh entry points
├── run.sh                       # Build/run/test helpers (Unix/macOS)
├── run.ps1                      # Same role on Windows (PowerShell)
├── LICENSE
└── README.md
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (`TargetFramework` is `net10.0` in `server/Directory.Build.props`)
- [Node.js LTS](https://nodejs.org/) with npm for the client and e2e toolchains

## How to run

`run.sh` (Unix/macOS/Git Bash) and `run.ps1` (Windows PowerShell) wrap the common workflows and require an option:

```bash
./run.sh -b        # run the API (port 5000)
./run.sh -w        # run the Worker
./run.sh -f        # Vite dev server (port 4000)
./run.sh -a        # build the client into server/Api/wwwroot, then run API + Worker
./run.sh -k        # free the API port
./run.sh -h        # all options, including test shortcuts (-tf, -tb, -te, -ta)
```

At startup the API and Worker resolve their secrets (database, message bus, signing material) through the Genesis configuration layer, so a configured Blocks environment is needed for an end-to-end run; building and unit testing work without one.

If the client is already built into `wwwroot`, you can run only the host:

```bash
dotnet run --project server/Api/Api.csproj
```

Open the URL from `server/Api/Properties/launchSettings.json` (default `http://localhost:5000`). The same host serves the React app from `wwwroot` and the HTTP API under `/api/*`.

### Client environment (`BLOCKS_*`)

Vite exposes env vars prefixed with `BLOCKS_` (see `client/vite.config.ts`). Copy `client/.env.example` to `client/.env` and set values for your environment: the tenant key (`BLOCKS_X_BLOCKS_KEY`), captcha site key, construct URL, GitHub SSO client id, OIDC client id, base domain, and per-service base/callback URLs for the sibling Blocks apps. Rebuild the client after changing build-time values.

## Tests

Run from the repository root:

```bash
# backend unit tests (xUnit); the solution is server/BlocksIAM.sln
dotnet test server/XUnitTest/XUnitTest.csproj

# frontend unit tests (Vitest)
npm --prefix client run test

# end-to-end tests (Playwright); needs a reachable app and e2e/.env.e2e,
# see e2e/README.md for setup and target modes
npm --prefix e2e run test
```

Coverage:

```bash
dotnet test server/XUnitTest/XUnitTest.csproj --collect:"XPlat Code Coverage"
npm --prefix client run test -- --coverage
```

## Scanning and deployment

- `scripts/scan.sh` is the security scan entry point (SAST, SCA and secret scanning). It is intentionally not tracked in git; internal environments provide it.
- `scripts/deploy.sh` is the maintainer deploy script for a systemd host: it checks out the latest `inception`, builds the client, publishes the Api and Worker projects, and installs and restarts their systemd services.

## Production / publish

Build the client, then publish the API (`wwwroot` must exist before publish if you want the SPA in the output):

```bash
(cd client && npm ci && npm run build)
dotnet publish server/Api/Api.csproj -c Release -o ./publish
```

No Node process is required on the server at runtime.

## API and routing

Controller route templates omit the `api` segment in code; `GlobalApiRoutePrefixConvention` in `Program.cs` prefixes `api` for all attribute-routed controllers. `/api` is reserved for the HTTP API; the React router redirects mistaken navigations to `/api` back home.

### Member access check (environment sessions)

Genesis's member access check narrows a console user's environment session to the menus and actions the project owner chose for them. It runs right after the root tenant guard and only for environment sessions: a project's own users, anonymous endpoints and the web pages are never checked.

- `MemberAccessMode`: `Off` (default, nothing is read), `Audit` (logs each request `Enforce` would refuse, refuses nothing) or `Enforce`. Set it in the `blocks-secret-iam` key-value document or in appsettings; a `MemberAccessMode` environment variable on the pod wins. An unknown value runs without the check and logs one warning. The appsettings files do not set it.
- Which action opens which endpoint is stored only in the root key-value store, under `project-feature-guards:blocks-iam`, not in this repository.
- **A new endpoint needs an entry in that document**: without one, a member with limited access is refused under `Enforce`, and the startup log names the missing entry.

### Ending all sessions of a user

`POST /api/security/users/{userId}/sessions/revoke` with `{ "reason": "..." }` (3 to 500 characters after trimming) ends every session of another user of the environment. It answers `{ "revokedSessions": n, "failedSessions": m }`; a session that was already gone counts in neither.

- Permission `blocks-iam::iam::mutate-security-audit`, the same as ending a single session. Only an environment session (the console inside an environment) may call it, never for its own user (use `POST /api/auth/logout-all`), and only for a user it may manage. A user who is also a member of another organization needs the console acting for the whole environment or a tenant-wide top user.
- Each session ends through the single-session sign-out, which stores its `user_revoked_session` audit record with the reason. The user gets one "Session ended" notification for the whole action, with the reason, and none when nothing ended.
- Member access: nothing to add. The permission is already listed under `users::status` in `project-feature-guards:blocks-iam`.

### Checks when roles, permissions and sign-in settings are saved

- **A role or permission must exist.** Every admin endpoint that saves a role slug, a permission resource or a permission id refuses one that does not exist or is archived: 400, `isSuccess: false`, nothing saved, and `errors["<field>"]` is `Unknown role: <value>` or `Unknown permission: <value>`. `POST /api/iam/batch/users` reports it per user as `role_not_found` or `permission_not_found`.
  - Users, bulk role changes and client credentials look in the organization they are saved for, a new organization's member defaults in `default`, and project-wide settings (identity providers, signup settings, signup link configurations, the MFA policy) in every organization.
  - Only values that are not stored yet are checked, so an old value that no longer exists blocks no other edit and can always be removed.
  - A worker copies the roles and permissions of `default` to a new organization. Until it has, those of `default` count as the new organization's (for one hour after it, or the role, was created).
  - Sign-in, self sign-up, the queue workers and gRPC are not checked. New admin endpoints that save roles or permissions use `IGrantExistenceCheck`, after the access grant check.
- **Token lifetimes must be in order**: access <= refresh (idle) <= maximum refresh, and remember-me refresh >= access. `POST /api/auth/config` checks the values that would be stored, and only when the request changes one of them. `POST /api/oidc-clients` checks a client's own `tokenLifetimes`, with the project value for an empty field. Both answer 400 with both numbers in the message.
- **Scopes of an identity provider.** A provider created without a discovery URL, and every Google and Microsoft one, is stored with `openid profile email` followed by the other scopes that were sent. One with a discovery URL keeps the scopes as sent. On update, an empty scope keeps the stored one.

### Shared captcha and MFA check

A project can require captcha, MFA or both on selected IAM APIs. The check itself is in Genesis (`AddApiVerification` in `Api/Security/ApiVerificationSetup.cs`, API host only); the rules are saved in blocks-os and read from the environment's `ApiVerificationRules`. Without a rule every API answers as before.

- **Named APIs.** Only an action with a route name can be protected, for example `[HttpPost("users/create", Name = "iam.user.create")]`. The 23 names are listed in `XUnitTest/Api/ApiNameTests.cs`; adding, renaming or moving one means changing that list on purpose. Names must stay unique without regard to case, and never go on sign-in, MFA setup or an API that already checks captcha or MFA. The Swagger document does not change: `SwaggerOperationIdSetup` keeps it without `operationId` (`SwaggerNamesTests`).
- **MFA for other services.** `GET /api/mfa/api-verification/status` answers `{ "usable": true | false }` and `POST /api/mfa/api-verification/verify` with `{ "mfaId": "...", "code": "..." }` answers `{ "result": "valid" | "invalid" | "setup_required" | "locked" }`. Both act only for the user of the token, answer 401 without a user, 503 `{ "error": "verification_unavailable" }` when a read fails, and carry `Cache-Control: no-store`. The challenge is the one from `POST /api/mfa/generate`; codes, used authenticator time steps and the failed-attempt lockout are shared with sign-in. Inside IAM the same service runs in process, with no HTTP call. Member access: both paths need `["open"]` in `project-feature-guards:blocks-iam`.
- **Captcha secret.** The check uses the environment's reCAPTCHA v3 settings when they are switched on in blocks-os, otherwise the configuration that sign-in also uses. The secret of both is read from Blocks Secrets for the current environment on every call (`ApiVerificationCaptchaSecret`); a missing secret refuses the call as unavailable. With v3 on, refusals also name `CaptchaVersion`, `CaptchaSiteKey` and `CaptchaAction`. Sign-in and the account APIs never use v3.
- **MFA still needed.** `POST /api/mfa/config` answers `409 { "error": "mfa_required_by_api_rules", "count": n }` and saves nothing when the save would leave the environment without MFA enabled for email or authenticator codes while `n` rules (of any service) require MFA.

### Outbound calls to configured URLs

OIDC discovery (`wellKnownUrl`, `externalDiscoveryEndpoint`), sign-in providers (`tokenUrl`, `userInfoUrl`) and back-channel logout call URLs that a tenant user configured. All connect only to public addresses and do not follow redirects; loopback, private, link-local and cloud metadata addresses are refused when the connection is made.

- When a deployment's own OIDC endpoints are on an internal address (local development, or a host name that resolves privately inside the cluster), list the exact `host:port` in `OidcDiscovery:AllowedInternalHosts`, for example `OidcDiscovery__AllowedInternalHosts__0=localhost:5000`. The list is empty by default. It opens every path on that host and port to discovery and sign-in providers, and it does not apply to back-channel logout.
- The back-channel logout body's `session_id` is a fingerprint, not the session id: the first 12 hex characters (lowercase) of its SHA-256. A receiver that holds a token's `sid` can compute the same value from it.

### Email-domain SSO routing

A project can send people with a given email domain to a social sign-in (for example, its own Microsoft Entra entry). Nothing changes for a project that has no domains and leaves the switch off. The routing only advises: the signed-in identity always comes from the provider, and password sign-in stays as the login policy allows.

- **Domains on identity providers.** `POST /api/auth/identity-providers` and `PUT /api/auth/identity-providers/{id}` accept an optional `domains: string[]`. The permissions don't change.
  - Only `social` providers can have domains. A non-empty list on any other type returns 400 `errors["Domains"]`.
  - Each entry is trimmed, lower-cased, has one trailing dot removed and is converted to punycode.
  - An entry is valid only as a host name with at least two labels. Each label has 1–63 characters of `a-z`, `0-9` and `-`. The whole name has at most 253 characters, and the last label is not all digits. So `@`, a scheme, a path, a port, a wildcard, `localhost` and IPv4 addresses are refused.
  - Each invalid entry returns 400 `errors["Domains[i]"]`. Duplicates are collapsed, keeping the first order. More than 50 distinct domains returns 400 `errors["Domains"]`.
  - On update, an omitted or `null` list keeps the stored domains, `[]` clears them and a list replaces them.
  - The domains are written after the provider is saved. If that write fails, the response is a 500 and the provider stays saved; sending the same update again repairs it.
  - Reads (`GET /api/auth/identity-providers` and `GET /api/auth/identity-providers/{id}`) return `domains` on every provider, `[]` when there are none.
  - Deleting a provider deletes its domains. Activating or deactivating it keeps them.
  - The domains live in the project collection `IdentityProviderDomains` (one record per provider id). It has no data access schema, and a domains write follows the provider's own edit permission.
- **Lookup: `POST /api/auth/login-options/by-email`** (anonymous). The project comes from the usual `x-blocks-key` / `tenant_id`, never from the body, and the query string is ignored.
  - Body: `{ "email"?: string, "domain"?: string, "client_id"?: string, "oidcClientId"?: string }`. Send exactly one of `email` (its domain is the part after the last `@`) or `domain`, and at most one client id.
  - `client_id` uses the IAM login page's options for that OIDC client. `oidcClientId` uses an app's own form, narrowed by that client. With neither, the embedded options with the tenant policy apply.
  - It answers 200 `{ "method": "provider", "providers": [ { "provider", "displayName", "icon", "clientId" } ] }` with the allowed entries whose domains contain the domain exactly, in `ssoInfo` order (oldest first). With no match it answers `{ "method": "password", "providers": [] }`.
  - Every input error returns 400 `{ "error": "invalid_request", "error_description": "Send exactly one of email or domain with a valid domain, and at most one of client_id or oidcClientId." }`. An unknown or inactive client returns 400 `invalid_client`.
  - It never reads accounts and never returns a domain list. It is not cached and not rate-limited, and it doesn't depend on the email-first switch.
- **`POST /api/auth/social/initiate`** (anonymous). Body: `{ "clientId": string, "redirectUri": string, "oidcClientId"?: string, "loginHint"?: string, "prompt"?: string }`.
  - `clientId` and `redirectUri` are required. It runs the same checks and returns the same errors and response as `GET /api/auth/social/initiate` (`{ authorizationUrl, requirePkce }`).
  - `loginHint` must be a valid email of at most 254 characters. Otherwise it returns 400 `invalid_request` "loginHint must be a valid email address of at most 254 characters.".
  - `prompt` accepts only `select_account`. Otherwise it returns 400 `invalid_request` "prompt supports only select_account.".
  - For Google and Microsoft, `&login_hint=<percent-encoded>` and/or `&prompt=select_account` are added to `authorizationUrl`. Other providers accept both but get neither. The GET takes no hint.
- **Login hints in the OIDC flow.** `POST /api/oidc/login` takes an optional `login_hint` with `provider_client_id`. It is validated as above (400 `invalid_request` "login_hint must be a valid email address of at most 254 characters."), kept in the OIDC context and sent to Google and Microsoft. "Use a different account" clears it.
  - `GET /api/oidc/authorize` takes an optional `login_hint` and passes it on, unchecked and percent-encoded, only in the login page URL of an unauthenticated request. Error redirects and restart URLs never carry it.
- **Only registered application addresses.** A `redirect_uri` counts as registered only when it equals one of the client's registered entries exactly (no case, slash, encoding or port normalisation).
  - `GET /api/oidc/authorize` checks it right after the client, before the login policy. A browser refusal made before the address is verified (invalid request, unknown or inactive client, unregistered address, an unexpected error), and any refusal for a device-flow client, redirects to `/oidc/error?error=…&error_description=…[&tenant_id=…]` with no client or address. Later refusals still return to the login page with the verified address. API callers get the same JSON bodies as before.
  - `POST /api/oidc/login` runs one client check first in all three branches (password, social start with `provider_client_id`, MFA completion on the cached pair), after only the social `login_hint` check and the MFA field and session checks. It answers 400 `invalid_client` "client_id is required"; 400 `invalid_request` "redirect_uri is required" (a blank address is allowed only for an active device-flow client); 400 `invalid_client` "OIDC client '<client_id>' not found or not configured in the tenant resolved from the request"; and the new 400 `invalid_request` "Invalid redirect_uri" for a non-blank address that is not registered. Nothing else runs on these answers: no user read, captcha, password or code check, attempt count, audit event, cache write or provider call. The client check now comes before "username and password are required".
  - **`GET /api/idp/return-target?clientId=…&redirectUri=…`** (anonymous, tenant from `X-Blocks-Key`, `Cache-Control: no-store, no-cache, must-revalidate`) always answers 200 `{ "redirectUri": string | null, "applicationOrigin": string | null }`. `redirectUri` is the registered entry equal to the request; `applicationOrigin` is `scheme://host[:port]` built from the first registered http(s) entry with the same scheme, host and port as the requested http(s) address without user-info. Unknown and inactive clients, unregistered addresses, and missing or oversize input (client id over 200 characters, address over 2,048) answer both `null`, the last without a read. The sign-in pages lead back to an application only through this answer; until it arrives they offer IAM's own sign-in.
  - Account emails (recovery, re-activation, activation) keep the request's `clientId` and `redirect_uri` only when the address is registered for an active client; otherwise they carry the tenant's default client, or no pair when there is none.
- **The email-first switch.** `GET /api/auth/config` returns `emailFirstSignIn` (`false` if never saved). `POST /api/auth/config` accepts `emailFirstSignIn`, and an omitted or `null` value keeps the stored one.
  - `GET /api/auth/login-options` adds `signIn.oidc.emailFirst`. It is `true` only when all three hold:
    - the switch and the project's OIDC switch are both on;
    - the IAM login page offers more than one way to sign in for that client (password and at least one provider entry, or at least two entries);
    - at least one of its entries has a domain.
- **Template page.** The OIDC UI template may carry `pages.emailFirst` with `heading`, `emailLabel`, `continueButton`, `providerChoiceHeading`, `signInAnotherWayLink` and `useDifferentEmailLink` (at most 200 characters each), plus `redirectingMessage` and `noMatchMessage` (at most 500 each).
  - The page and each field are optional. A field that is sent must not be blank (400 `errors["Pages.EmailFirst.<Field>"]`).
- **Logging.** IAM's own log lines never hold a typed email or hint in full. The local part is masked (`***@example.com`).

### Email code (OTP) sign-up and sign-in

For apps with their own login form. Both switches are off until a project admin turns them on, and the root tenant never offers it.

- **Settings** (permission `blocks-iam::iam::mutate-tenant-configs`, system user): `isEmailOtpSignUpEnabled` on `POST/GET /api/iam/signup-settings` (and `/admin`), `allowEmailOtp` on `POST/GET /api/iam/login-policy`. An omitted or `null` value keeps the stored one. `isSignUpEnable` keeps meaning password or SSO sign-up. Email codes never count as the method that must stay on.
- **`GET /api/auth/login-options`** adds `signIn.embedded.emailOtp`: `true` only when embedded login and email code sign-in are both on.
- **`POST /api/auth/otp/start`** `{ "email", "captchaCode"? }` answers every email alike: `200 { isSuccess, challengeId, expiresInSeconds: 300, resendAfterSeconds: 60 }` plus the HttpOnly cookie `blocks-email-otp-{tenantId}` (Secure, `SameSite=Lax`, `Path=/`). A 6-digit code is mailed only when verifying could succeed.
- **`POST /api/auth/otp/resend`** `{ "challengeId" }`: a new code under the same id, 60 s after the last send; the expiry and the wrong-code count stay.
- **`POST /api/auth/otp/verify`** `{ "challengeId", "code" }`, or `{ "mfaId", "mfaCode", "mfaType" }` to finish a second factor. Answers exactly as `POST /api/auth/login`. A new email is signed up only here, once the code is proven.
- **Browser binding.** The code works only with the cookie of the browser that asked for it. The app and IAM must be same-site; a cross-site app proxies these calls through its own backend and forwards the cookie both ways.
- **Limits.** 5 wrong codes per challenge, 5 sends per email and 50 per IP per hour (`EmailOtp:MaxSendsPerIpPerHour`), with `Retry-After` on `429`. Before turning it on, set `ForwardedHeaders:KnownNetworks` in that environment, or all users share the proxy's IP limit.
- **Redis.** Challenges live under `iam:{tenantId}:email-otp:challenge:{id}` for at most 300 s, with only the code's HMAC and the cookie secret's SHA-256. Without Redis the endpoints answer `503 otp_unavailable`.

## Role assignment

After the endpoint permission check, organization callers may assign live roles they already
hold and roles below their management roles. A role above the caller or in another branch is
refused unless the caller has the existing top/system administrator authority. Roles and
permissions are resolved from the database in the caller's current organization.

This shared rule applies to user role grants and to the creator's automatic membership when
`POST /api/iam/organizations/create` uses `createdFrom: 3`. A creator holding `org_admin` can
receive `org_admin` in the new organization, either explicitly through `defaultRoleForMembers`
or through the fallback to their current roles. The assignable-role picker and
`GET /api/iam/grant-scope` include held roles too.

Assigning a held role does not make it editable or make an existing peer user manageable.
The separate checks for managing users, editing roles, direct permissions and organization
scope still apply.

## Delegated access (RFC 8693 token exchange)

IAM lets a background worker redeem a **delegation grant** for a short-lived access token carrying the
originating user's context — the grant is written to Redis by `blocks-genesis-*` at message-send time,
and its opaque id travels in a message header.

This is served by the **existing OIDC token endpoint**, `POST {api}/oidc/token`. No alias, no new
route. Being under `/oidc` does not make it OIDC-only: it is a plain form POST that any service may
call.

```
POST {api}/oidc/token            Content-Type: application/x-www-form-urlencoded
x-blocks-key: {tenantId}

grant_type=urn:ietf:params:oauth:grant-type:token-exchange
subject_token={dg_...}           # the opaque grant id
subject_token_type=urn:blocks:params:oauth:token-type:delegation-grant
nonce={hex}&ts={unix seconds}&sig={hex HMAC-SHA256}
```

`sig` is HMAC-SHA256 over `{tenantId}|{delegationId}|{nonce}|{ts}`, keyed by the tenant salt.
Success returns `access_token`, `token_type=Bearer`, `expires_in` — and deliberately **no refresh
token**: a delegated token is renewed by redeeming the grant again, never by rotation.

Validation runs in a fixed order (`TokenExchangeAuthorizationService`): clock window (±60s) → nonce
replay → signature → grant lookup → tenant cross-check → rate cap → live user state
(active, `token_version`, `security_stamp`) → mint. **A bad signature performs no Redis read.**

Identity sourcing is non-negotiable: the **tenant** comes from `BlocksContext` (set by
`TenantValidationMiddleware` from `x-blocks-key`, since this endpoint is `[AllowAnonymous]`), and the
**user and organization come from the Redis record only** — never from anything the caller supplies.
Roles and permissions are re-resolved live at mint time, so a permission revoked after the grant was
written is absent from the token.

Tokens from this exchange (user and impersonated grants) carry the signed boolean claim `blocks_background: true`, which the shared captcha and MFA check uses for its "Background work" option; no other token has it, and nothing the caller sends can add it.

Deployment: keep this endpoint on the **internal listener, not public ingress**, and verify **NTP** on
all IAM nodes — the ±60s signature window makes clock drift a hard auth failure.

> **Note on `DelegationPolicy.cs`.** The wire contract — key prefixes, grant id shape, subject-token
> type, clock window, nonce TTL, the signature scheme, and `DelegationGrantRecord` — comes from
> `DelegationConstants` / `DelegationSignature` in `SeliseBlocks.Genesis.OS` (4.0.8+). Do not restate
> any of it in IAM: a second copy is a second thing to keep in sync with blocks-genesis-py.
> `DelegationPolicy` holds only what the SDK does not publish and IAM is free to set — the redemption
> rate limit (`RedemptionWindow`, `RedemptionsPerWindow`), the Redis key builders, and the grant-id
> format check. `DelegationProtocolConformanceTests` asserts the published package against the same
> fixed vector both Genesis SDKs assert, so a wire-contract change fails a test rather than a
> production exchange.

## Local HTTPS

Frontend dev server and backend API serve HTTPS on `dev-iam.blocksdevelopers.com` when the machine env vars `IAM_SSL_CERT` and `IAM_SSL_KEY` (mkcert PEM cert + key paths) are both set and both files exist; otherwise they fall back to HTTP (no crash). No cert path is committed, and the deployed Docker artifact is unaffected. One-time setup: generate a certificate for the named host with mkcert, add a hosts entry pointing it at `127.0.0.1`, and set the two environment variables.

## Tenant database routing

The API and worker use the `SeliseBlocks.Genesis.OS` version set in `server/Directory.Packages.props`. Runtime operations follow each tenant's persisted `DbConnectionString` and `DBName`; IAM does not choose a connection from the environment name. Tenant-aware repositories resolve collections per operation, so shared service instances can serve different placements.

Keep `DatabaseConnectionString` and `RootDatabaseName` pointed at the single main/root registry. Permission propagation discovers tenants there regardless of the worker's ambient tenant, uses each target's stored connection, and keeps the root template target in main's `BlocksConfiguration`. Registry failures propagate for worker retries; target failures remain individually reported. The global password blacklist and certificate storage also remain on main/root.

Run `dotnet test server/XUnitTest/XUnitTest.csproj` with local MongoDB available. Routing tests cover explicit root discovery, matching database names on different configured targets, partial propagation failures, and shared repositories serving concurrent users, organizations, MFA data, roles, permissions, refresh tokens and sessions. Integration tests use disposable databases on local MongoDB; validate authentication and propagation against independent dev/other/main deployments before enabling split placement in OS. Existing tenant migration and reliable cache cutover remain separate rollout work.

## Contributing and security

- Contribution conventions and workflow: [CONTRIBUTING.md](CONTRIBUTING.md)
- Reporting a vulnerability: [SECURITY.md](SECURITY.md)
- Community standards: [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)

## License

See [LICENSE](LICENSE).
