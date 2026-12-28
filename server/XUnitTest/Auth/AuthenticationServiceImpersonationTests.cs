using XUnitTest.TestSupport;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Dtos;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using FluentAssertions;
using Idp.DomainService.Oidc.Contracts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Dtos;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth
{
    /// <summary>
    /// Covers the impersonation, cookie, session-cookie and pass-through methods of
    /// <see cref="AuthenticationService"/> that <c>AuthenticationServiceTests</c> does not touch:
    /// ExecuteImpersonateAsync (+ org-switch), ExecuteStopImpersonationAsync, CookieToken,
    /// DeleteCookie, ClearIdpSessionCookie, LogoutUser, ProcessTimeline,
    /// EnsureIdpSessionForOidcCallbackAsync happy paths, identity-provider create/update/rotate
    /// pass-throughs, and TriggerBackchannelLogoutAllAsync with a configured (unreachable) URI.
    /// </summary>
    public class AuthenticationServiceImpersonationTests : IDisposable
    {
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IAuthenticationRepository> _repo = new();
        private readonly Mock<IAuthenticationDomainService> _domain = new();
        private readonly Mock<IAuthSessionFacade> _session = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<IUserActivityDispatcher> _activity = new();
        private readonly Mock<IRefreshTokenRepository> _refresh = new();
        private readonly Mock<IHttpClientFactory> _httpFactory = new();

        private const string TenantId = "tenant-1";
        private const string ActorId = "actor-1";
        private const string TargetTenantId = "target-1";
        private const string AppOrigin = "https://app.example.com";

        public AuthenticationServiceImpersonationTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: ActorId, impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));
            _activity.Setup(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).Returns(Task.CompletedTask);
            _session.Setup(s => s.RevokeRefreshToken(It.IsAny<string>())).Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationService Create(ILogger<AuthenticationService>? logger = null) =>
            new(logger ?? NullLogger<AuthenticationService>.Instance, _cache.Object, _repo.Object, _domain.Object,
                _session.Object, _tenants.Object, _activity.Object, _refresh.Object, new FakeLoginPolicy(), _httpFactory.Object);

        // ---------------- helpers ----------------

        private static Tenant RootTenant(bool root = true, bool withApps = false) => new()
        {
            TenantId = TenantId,
            IsRootTenant = root,
            DbConnectionString = string.Empty,
            JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
            Applications = withApps
                ? new List<Applications> { new() { Domain = AppOrigin, CookieDomain = ".example.com" } }
                : new List<Applications>()
        };

        private static Tenant PlainTenant(string id) => new()
        {
            TenantId = id,
            DbConnectionString = string.Empty,
            JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
            Applications = new List<Applications>()
        };

        private static DefaultHttpContext HttpContext(string? origin = null, string? cookieHeader = null)
        {
            var ctx = new DefaultHttpContext();
            if (origin != null) ctx.Request.Headers["Origin"] = origin;
            if (cookieHeader != null) ctx.Request.Headers["Cookie"] = cookieHeader;
            return ctx;
        }

        /// <summary>
        /// A ProjectPeoples collection that answers with one row (or none) whatever the filter says.
        /// Pass <paramref name="captured"/> to collect each filter so a test can assert the rule itself.
        /// </summary>
        private static Mock<IMongoCollection<BsonDocument>> MockProjectPeoples(bool shared, List<FilterDefinition<BsonDocument>>? captured = null)
        {
            var list = shared ? new List<BsonDocument> { new() } : new List<BsonDocument>();
            var cursor = new Mock<IAsyncCursor<BsonDocument>>();
            cursor.Setup(c => c.Current).Returns(list);
            cursor.SetupSequence(c => c.MoveNext(It.IsAny<CancellationToken>())).Returns(list.Count > 0).Returns(false);
            cursor.SetupSequence(c => c.MoveNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(list.Count > 0).ReturnsAsync(false);

            var collection = new Mock<IMongoCollection<BsonDocument>>();
            collection.Setup(c => c.FindAsync(
                    It.IsAny<FilterDefinition<BsonDocument>>(),
                    It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                    It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<BsonDocument>, FindOptions<BsonDocument, BsonDocument>, CancellationToken>((filter, _, _) => captured?.Add(filter))
                .ReturnsAsync(cursor.Object);
            return collection;
        }

        /// <summary>Sets up the mocks so ValidateImpersonationRequestAsync passes for actor-1 -> target-1.</summary>
        private void SetupValidationPasses(Tenant rootTenant, bool shared = true, List<FilterDefinition<BsonDocument>>? captured = null)
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(rootTenant);
            _tenants.Setup(t => t.GetTenantByID(TargetTenantId)).Returns(PlainTenant(TargetTenantId));
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync(new User { ItemId = ActorId, Email = "a@b.com" });
            _repo.Setup(r => r.GetCollectionByName<BsonDocument>("ProjectPeoples")).Returns(MockProjectPeoples(shared, captured).Object);
        }

        private static RefreshTokenCache ValidRootCache(string clientId = "c1") => new()
        {
            ClientId = clientId,
            RefreshToken = "root-rt",
            ExpiresUtc = DateTime.UtcNow.AddHours(1),
            Impersonated = false
        };

        private static string? ErrorOf(IActionResult result)
        {
            var value = (result as ObjectResult)?.Value;
            return value?.GetType().GetProperty("error")?.GetValue(value) as string;
        }

        // ============ ExecuteImpersonateAsync — validation branches ============

        [Fact]
        public async Task ExecuteImpersonate_RootTenantMissing_ReturnsForbidden()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns((Tenant)null!);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task ExecuteImpersonate_NonRootTenant_ReturnsForbidden()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant(root: false));
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task ExecuteImpersonate_MissingTargetTenant_ReturnsBadRequest()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            var req = new ImpersonateRequest { TargetTenantId = "" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<BadRequestObjectResult>();
            ErrorOf(result).Should().Be("invalid_request");
        }

        [Fact]
        public async Task ExecuteImpersonate_TargetTenantNotFound_ReturnsBadRequest()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _tenants.Setup(t => t.GetTenantByID(TargetTenantId)).Returns((Tenant)null!);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<BadRequestObjectResult>();
            ErrorOf(result).Should().Be("invalid_target_tenant");
        }

        [Fact]
        public async Task ExecuteImpersonate_UserNotFound_ReturnsUnauthorized()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _tenants.Setup(t => t.GetTenantByID(TargetTenantId)).Returns(PlainTenant(TargetTenantId));
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync((User)null!);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
        }

        [Fact]
        public async Task ExecuteImpersonate_NotSharedWithUser_ReturnsForbidden()
        {
            SetupValidationPasses(RootTenant(), shared: false);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        // ============ ExecuteImpersonateAsync — refresh/session branches ============

        [Fact]
        public async Task ExecuteImpersonate_NoRefreshToken_ReturnsSessionExpired()
        {
            SetupValidationPasses(RootTenant()); // no apps => CookieToken cannot resolve
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be(OAuthError.SessionExpired);
        }

        [Fact]
        public async Task ExecuteImpersonate_RefreshCacheMissing_ReturnsSessionExpired()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync((RefreshTokenCache?)null);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be(OAuthError.SessionExpired);
        }

        [Fact]
        public async Task ExecuteImpersonate_RefreshCacheExpired_ReturnsSessionExpired()
        {
            SetupValidationPasses(RootTenant());
            // The shared validity check owns expiry now: an idled-out session simply does not resolve.
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync((RefreshTokenCache?)null);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be(OAuthError.SessionExpired);
        }

        [Fact]
        public async Task ExecuteImpersonate_InvalidClient_ReturnsUnauthorized()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync((OidcClientRegistration)null!);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            ErrorOf(result).Should().Be("invalid_client");
        }

        [Fact]
        public async Task ExecuteImpersonate_SessionCreationThrows_ReturnsServerError()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            _session.Setup(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("insert failed"));
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
            ErrorOf(result).Should().Be(OAuthError.SessionCreationFailed);
        }

        [Fact]
        public async Task ExecuteImpersonate_HappyPath_NoCookies_ReturnsTokens()
        {
            SetupValidationPasses(RootTenant()); // no apps => AppendCookies returns false
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            _session.Setup(s => s.CreateAndBackupImpersonationSessionAsync(ActorId, TenantId, TargetTenantId, "c1", "default"))
                .ReturnsAsync("sess-new");
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "at", RefreshToken = "rt", TokenType = "Bearer", ExpiresIn = 3600 });
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var payload = ok.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload["impersonation_session_id"].Should().Be("sess-new");
            payload["cookie_set"].Should().Be(false);
            payload["access_token"].Should().Be("at");
            _session.Verify(s => s.CreateAndBackupImpersonationSessionAsync(ActorId, TenantId, TargetTenantId, "c1", "default"), Times.Once);
            // The root token is carried in as the rotation predecessor and superseded by that path,
            // so there is no separate revocation any more.
            _session.Verify(s => s.ManageTokenAsync(
                It.Is<TokenRequest>(t => t.RefreshToken == "root-rt"), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Once);
            _session.Verify(s => s.RevokeRefreshToken(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteImpersonate_HappyPath_WithResolvedDomain_SetsCookies()
        {
            SetupValidationPasses(RootTenant(withApps: true)); // apps + Origin => AppendCookies true
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            _session.Setup(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync("sess-new");
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "at", RefreshToken = "rt", TokenType = "Bearer", ExpiresIn = 3600, ExpiresUtc = DateTime.UtcNow.AddHours(1), RefreshExpiresUtc = DateTime.UtcNow.AddDays(1) });

            var ctx = HttpContext(origin: AppOrigin);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, ctx.Request, ctx.Response);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var payload = ok.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload["impersonation_mode"].Should().Be(true);
            payload["cookie_set"].Should().Be(true);
            payload.Should().NotContainKey("access_token");
            ctx.Response.Headers.Should().ContainKey("Set-Cookie");
        }

        // ============ ExecuteImpersonateAsync — organization switch path ============

        [Fact]
        public async Task ExecuteImpersonate_OrgSwitch_Success_ReturnsOk()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", TargetTenantId = TargetTenantId });
            _session.Setup(s => s.SwitchOrganizationContextAsync("imp-1", "org-2")).ReturnsAsync(true);
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "at2", RefreshToken = "rt2", TokenType = "Bearer" });
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt", ImpersonationId = "imp-1", OrganizationId = "org-2" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.SwitchOrganizationContextAsync("imp-1", "org-2"), Times.Once);
            _session.Verify(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteImpersonate_OrgSwitch_TokenError_ReturnsServerError()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", TargetTenantId = TargetTenantId });
            _session.Setup(s => s.SwitchOrganizationContextAsync("imp-1", "org-2")).ReturnsAsync(true);
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { Error = "server_error" });
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt", ImpersonationId = "imp-1", OrganizationId = "org-2" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        }

        [Fact]
        public async Task ExecuteImpersonate_OrgSwitch_TargetMismatch_FallsThroughToMainPath()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            // Existing session targets a DIFFERENT tenant => TrySwitch returns null and flow continues to main impersonation.
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", TargetTenantId = "other-tenant" });
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            _session.Setup(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync("sess-new");
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "at", TokenType = "Bearer" });
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt", ImpersonationId = "imp-1" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.SwitchOrganizationContextAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }

        // ============ ExecuteImpersonateAsync — whose session and whose user ============

        private void SetupImpersonationSucceeds()
        {
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            _session.Setup(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync("sess-new");
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "at", RefreshToken = "rt", TokenType = "Bearer", ExpiresIn = 3600 });
        }

        private static RefreshTokenCache RootCacheOf(string userId)
        {
            var cache = ValidRootCache();
            cache.UserId = userId;
            return cache;
        }

        /// <summary>A token without a user: a client credential of the root tenant.</summary>
        private static void SignedInAsClientCredential() =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test", clientId: "client-1"));

        [Fact]
        public void ImpersonateRequest_body_cannot_name_the_user_to_impersonate()
        {
            // What MVC's System.Text.Json input formatter does with a request body.
            var body = $$"""{"targeted_tenant_id":"{{TargetTenantId}}","refresh_token":"root-rt","ImpersontingUserId":"{{ActorId}}","impersontingUserId":"{{ActorId}}"}""";

            var request = JsonSerializer.Deserialize<ImpersonateRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            request!.TargetTenantId.Should().Be(TargetTenantId);
            request.ImpersontingUserId.Should().BeNull();
        }

        [Fact]
        public async Task ExecuteImpersonate_CallerWithoutAUser_IsRefused_AndIssuesNothing()
        {
            SignedInAsClientCredential();
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(RootCacheOf("someone"));
            SetupImpersonationSucceeds();
            var body = $$"""{"targeted_tenant_id":"{{TargetTenantId}}","refresh_token":"root-rt","ImpersontingUserId":"{{ActorId}}"}""";
            var req = JsonSerializer.Deserialize<ImpersonateRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be("invalid_user");
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteImpersonate_RefreshSessionOfAnotherUser_IsRefused_AndIssuesNothing()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(RootCacheOf("another-user"));
            SetupImpersonationSucceeds();
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be(OAuthError.SessionExpired);
            _session.Verify(s => s.CreateAndBackupImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteImpersonate_RefreshSessionOfTheCaller_Proceeds()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(RootCacheOf(ActorId));
            SetupImpersonationSucceeds();
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.ManageTokenAsync(
                It.Is<TokenRequest>(t => t.ImpersonatorUserId == ActorId), It.IsAny<IdentityConfiguration>(), It.Is<User>(u => u.ItemId == ActorId)), Times.Once);
        }

        [Fact]
        public async Task ExecuteImpersonate_FromTheIdpCallback_StillUsesTheUserTheServerSet()
        {
            // The IdP callback has no signed-in caller; it names the user in code and rotates the session its own
            // code exchange has just issued.
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(RootCacheOf(ActorId));
            SetupImpersonationSucceeds();
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt", ImpersontingUserId = ActorId };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.ManageTokenAsync(
                It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.Is<User>(u => u.ItemId == ActorId)), Times.Once);
        }

        [Fact]
        public async Task ExecuteImpersonate_OrgSwitch_OfAnotherUsersSession_IsNotSwitched()
        {
            SetupValidationPasses(RootTenant());
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(RootCacheOf(ActorId));
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", TargetTenantId = TargetTenantId, UserId = "another-user" });
            _session.Setup(s => s.SwitchOrganizationContextAsync("imp-1", It.IsAny<string>())).ReturnsAsync(true);
            SetupImpersonationSucceeds();
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt", ImpersonationId = "imp-1", OrganizationId = "org-2" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            _session.Verify(s => s.SwitchOrganizationContextAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.CreateAndBackupImpersonationSessionAsync(ActorId, TenantId, TargetTenantId, "c1", "org-2"), Times.Once);
        }

        // ============ ExecuteStopImpersonationAsync ============

        [Fact]
        public async Task ExecuteStop_SessionNotFound_ReturnsUnauthorized()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            var req = new StopImpersonationRequest(); // no impersonation id => session stays null

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be(OAuthError.SessionExpired);
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.AtLeastOnce);
        }

        [Fact]
        public async Task ExecuteStop_H7_ImpersonationAudit_TrustedGatewayXff_RecordsResolvedClientIp()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            UserActivityEvent? audit = null;
            _activity.Setup(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()))
                .Callback<UserActivityEvent>(e => audit = e).Returns(Task.CompletedTask);

            // RemoteIpAddress as the forwarded-header middleware leaves it for a trusted gateway hop.
            // Multi-entry header: a call site reading the raw header would record the spoofable first entry.
            var ctx = await XUnitTest.ApiTests.ForwardedHeadersTestPipeline.ThroughTrustedGatewayAsync("198.51.100.99, 203.0.113.10");
            await Create().ExecuteStopImpersonationAsync(new StopImpersonationRequest(), ctx.Request, ctx.Response);

            audit!.Source.Should().Be("auth-impersonation");
            audit.Context.IpAddress.Should().Be("203.0.113.10");
            audit.Context.IpAddress.Should().NotContain("198.51.100.99");
        }

        [Fact]
        public async Task ExecuteStop_NoRefreshToken_ReturnsUnauthorized()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be("invalid_refresh_token");
        }

        [Fact]
        public async Task ExecuteStop_CacheNotImpersonated_ReturnsUnauthorized()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            _session.Setup(a => a.TryResolveRefreshSessionAsync("imp-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(new RefreshTokenCache { Impersonated = false });
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be("invalid_refresh_token");
        }

        [Fact]
        public async Task ExecuteStop_RootUserNotFound_ReturnsBadRequest()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            _session.Setup(a => a.TryResolveRefreshSessionAsync("imp-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(new RefreshTokenCache { Impersonated = true, ClientId = "c1" });
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync((User)null!);
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task ExecuteStop_TokenError_ReturnsBadRequest()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            _session.Setup(a => a.TryResolveRefreshSessionAsync("imp-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(new RefreshTokenCache { Impersonated = true, ClientId = "c1" });
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync(new User { ItemId = ActorId });
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { Error = "invalid_grant" });
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<BadRequestObjectResult>();
            ErrorOf(result).Should().Be("invalid_grant");
        }

        [Fact]
        public async Task ExecuteStop_HappyPath_NoCookies_ReturnsTokens_AndEndsSession()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            _session.Setup(a => a.TryResolveRefreshSessionAsync("imp-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(new RefreshTokenCache { Impersonated = true, ClientId = "c1" });
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync(new User { ItemId = ActorId });
            _repo.Setup(r => r.UpdateImpersonationSessionAsync("imp-1", It.IsAny<Dictionary<string, object>>())).ReturnsAsync(true);
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "root-at", RefreshToken = "root-rt2", TokenType = "Bearer" });
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            _repo.Verify(r => r.UpdateImpersonationSessionAsync("imp-1", It.IsAny<Dictionary<string, object>>()), Times.Once);
            // Stopping impersonation rotates the same lineage, so the impersonated token is superseded
            // by the rotation rather than revoked on its own.
            _session.Verify(s => s.ManageTokenAsync(
                It.Is<TokenRequest>(t => t.RefreshToken == "imp-rt"), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Once);
            _session.Verify(s => s.RevokeRefreshToken(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteStop_WhenTheEnvironmentWasDeleted_StillReturnsTheRootSession()
        {
            // The target tenant is not set up, so the lookup answers null for it, as it does for a deleted environment.
            CallerImpersonating("imp-1");
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            _session.Setup(a => a.TryResolveRefreshSessionAsync("imp-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(new RefreshTokenCache { Impersonated = true, ClientId = "c1" });
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync(new User { ItemId = ActorId });
            _repo.Setup(r => r.UpdateImpersonationSessionAsync("imp-1", It.IsAny<Dictionary<string, object>>())).ReturnsAsync(true);
            string? tenantOfTheTokenCall = null;
            _session.Setup(s => s.ManageTokenAsync(It.Is<TokenRequest>(t => !t.IsImpersonation), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .Callback(() => tenantOfTheTokenCall = BlocksContext.GetContext()?.TenantId)
                .ReturnsAsync(new TokenResponse { AccessToken = "root-at", RefreshToken = "root-rt2", TokenType = "Bearer" });

            var result = await Create().ExecuteStopImpersonationAsync(new StopImpersonationRequest { RefreshToken = "imp-rt" }, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            tenantOfTheTokenCall.Should().Be(TenantId, "the root tenant issues the token");
            _tenants.Verify(t => t.GetTenantByID(TargetTenantId), Times.Never);
        }

        // A stop whose answer never reached the client: the presented impersonated token resolves onto the
        // root token that stop issued, and the client still holds the project's cookies. Retrying must
        // finish the stop rather than strand the client in the project.

        /// <summary>
        /// The caller's access token is the project's, issued for impersonation <paramref name="sessionId"/>,
        /// and the context is reset to root the way the stop endpoint does before calling the service.
        /// </summary>
        private static void CallerImpersonating(string sessionId)
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TargetTenantId, roles: null, userId: ActorId, impersonated: true,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: sessionId, applicationDomain: "test"));
            DomainResolver.ResetToOriginalBlocksContextForImpersonation();
        }

        // The session record keeps the status it had while the impersonation ran: the retry is recognised
        // from the lineage, not from the record.
        private void StopAlreadyFinished(RefreshTokenCache resolved, string callerSessionId = "imp-1")
        {
            CallerImpersonating(callerSessionId);
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant());
            _repo.Setup(r => r.GetImpersonationSessionByIdAsync("imp-1"))
                .ReturnsAsync(new ImpersonationSession { Id = "imp-1", Status = "active", ClientId = "c1", OrganizationId = "org", RootTenantId = TenantId, TargetTenantId = TargetTenantId });
            _session.Setup(a => a.TryResolveRefreshSessionAsync("imp-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(resolved);
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetUserByIdAsync(ActorId)).ReturnsAsync(new User { ItemId = ActorId });
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "root-at", RefreshToken = "root-rt3", TokenType = "Bearer" });
        }

        private static RefreshTokenCache RootSuccessor(string tokenId = "root-rt2", string userId = ActorId) =>
            new() { RefreshToken = tokenId, Impersonated = false, ClientId = "c1", UserId = userId };

        [Fact]
        public async Task ExecuteStop_RetryOfAStopThatAlreadyFinished_IssuesTheRootSessionAgain()
        {
            StopAlreadyFinished(RootSuccessor());
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            // Rotates away from the root token the first attempt issued, not from the replaced project token.
            _session.Verify(s => s.ManageTokenAsync(
                It.Is<TokenRequest>(t => t.RefreshToken == "root-rt2" && !t.IsImpersonation), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Once);
            // Recorded and audited by the attempt whose answer was lost.
            _repo.Verify(r => r.UpdateImpersonationSessionAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteStop_RootSuccessorForACallerOutsideTheImpersonation_IsRefused()
        {
            // The caller's access token is root: there is no impersonation of its own to finish stopping.
            StopAlreadyFinished(RootSuccessor());
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: ActorId, impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be("invalid_refresh_token");
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteStop_RootSuccessorForAnotherImpersonation_IsRefused()
        {
            // The caller is impersonating, but under a different session than the one it asks to stop.
            StopAlreadyFinished(RootSuccessor(), callerSessionId: "imp-2");
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            ErrorOf(result).Should().Be("invalid_refresh_token");
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteStop_RootTokenPresentedDirectly_IsRefused()
        {
            // Not a replay: the presented token itself is root, so there is no lost stop to finish.
            StopAlreadyFinished(RootSuccessor(tokenId: "imp-rt"));
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteStop_RootSuccessorOfAnotherUser_IsRefused()
        {
            StopAlreadyFinished(RootSuccessor(userId: "someone-else"));
            var req = new StopImpersonationRequest { ImpersonationId = "imp-1", RefreshToken = "imp-rt" };

            var result = await Create().ExecuteStopImpersonationAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<UnauthorizedObjectResult>();
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        // ============ CookieToken ============

        [Fact]
        public void CookieToken_ResolvedDomain_ReturnsTokenFromCookie()
        {
            var tenant = RootTenant(withApps: true);
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(tenant);

            var probe = HttpContext(origin: AppOrigin);
            var (domain, _, resolved) = DomainResolver.ResolveDomain(tenant, probe.Request);
            resolved.Should().BeTrue();

            var ctx = HttpContext(origin: AppOrigin, cookieHeader: $"rt_{domain}=the-token");

            var result = Create().CookieToken(ctx.Request);

            result.Should().Be("the-token");
        }

        [Fact]
        public void CookieToken_UnresolvedDomain_ReturnsEmpty()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant()); // no apps

            var result = Create().CookieToken(HttpContext(origin: AppOrigin).Request);

            result.Should().BeEmpty();
        }

        // ============ DeleteCookie ============

        [Fact]
        public void DeleteCookie_ResolvedDomain_ReturnsTrue_AndWritesDeletionCookies()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant(withApps: true));
            var ctx = HttpContext(origin: AppOrigin);

            var result = Create().DeleteCookie(ctx.Request);

            result.Should().BeTrue();
            ctx.Response.Headers.Should().ContainKey("Set-Cookie");
        }

        // ============ DeleteAllCookies ============

        [Fact]
        public void DeleteAllCookies_ResolvedDomain_DeletesEveryRequestCookie()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant(withApps: true));
            var ctx = HttpContext(
                origin: AppOrigin,
                cookieHeader: "alpha=1; bravo=2; charlie=3");

            var result = Create().DeleteAllCookies(ctx.Request);

            result.Should().BeTrue();
            var setCookie = ctx.Response.Headers["Set-Cookie"].ToString();
            setCookie.Should().Contain("alpha=");
            setCookie.Should().Contain("bravo=");
            setCookie.Should().Contain("charlie=");
            setCookie.Should().Contain("expires=");
        }

        [Fact]
        public void DeleteAllCookies_NoRequestCookies_ReturnsTrue_AndWritesNothing()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant(withApps: true));
            var ctx = HttpContext(origin: AppOrigin);

            var result = Create().DeleteAllCookies(ctx.Request);

            result.Should().BeTrue();
            ctx.Response.Headers.Should().NotContainKey("Set-Cookie");
        }

        // ============ AppendSessionCookies ============

        [Fact]
        public async Task AppendSessionCookies_UnresolvedDomain_WritesNoCookies()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant()); // no apps
            var ctx = HttpContext(origin: AppOrigin);

            await Create().AppendSessionCookies(ctx, "at", "rt");

            ctx.Response.Headers.Should().NotContainKey("Set-Cookie");
        }

        [Fact]
        public async Task AppendSessionCookies_ResolvedDomain_WritesCookies()
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant(withApps: true));
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync())
                .ReturnsAsync(new IdentityConfiguration { AccessTokenValidForNumberMinutes = 15, AbsoluteRefreshTokenValidForNumberMinutes = 60 });
            var ctx = HttpContext(origin: AppOrigin);

            await Create().AppendSessionCookies(ctx, "at", "rt");

            ctx.Response.Headers.Should().ContainKey("Set-Cookie");
        }

        // ============ ClearIdpSessionCookie ============

        [Fact]
        public void ClearIdpSessionCookie_WritesDeletionCookie()
        {
            var ctx = new DefaultHttpContext();

            Create().ClearIdpSessionCookie(ctx.Response);

            ctx.Response.Headers.Should().ContainKey("Set-Cookie");
        }

        // ============ LogoutUser / ProcessTimeline ============

        [Fact]
        public async Task LogoutUser_NoCache_ReturnsFailure_AndDispatchesTimeline()
        {
            _cache.Setup(c => c.GetStringValueAsync("rt")).ReturnsAsync((string)null!);
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });

            var result = await Create().LogoutUser("rt", new DefaultHttpContext().Request);

            result.IsSuccess.Should().BeFalse();
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        [Fact]
        public async Task ProcessTimeline_DispatchesActivity_ReturnsTrue()
        {
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "9.9.9.9" });

            var result = await Create().ProcessTimeline(new DefaultHttpContext().Request, isFromAll: true);

            result.Should().BeTrue();
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e => e.Event == "LOGOUT_ALL")), Times.Once);
        }

        // ============ LogoutUserFromAllSites ============

        [Fact]
        public async Task LogoutUserFromAllSites_NoRtCookies_ReturnsTrue_AndDispatchesTimelineOnce()
        {
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });

            var ctx = HttpContext(cookieHeader: $"{IdpCookieKey}=sess-1; alpha=1");

            var result = await Create().LogoutUserFromAllSites(ctx.Request);

            result.IsSuccess.Should().BeTrue();
            result.IdpSessionIds.Should().BeEmpty();
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        [Fact]
        public async Task LogoutUserFromAllSites_ProcessesAllRtPrefixedCookies()
        {
            var sessionFor = new Dictionary<string, string>
            {
                ["token-a"] = "idp-sess-a",
                ["token-b"] = "idp-sess-b"
            };

            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => key switch
                {
                    var k when sessionFor.ContainsKey(k) => JsonSerializer.Serialize(new RefreshTokenCache
                    {
                        RefreshToken = k,
                        TenantId = TenantId,
                        SessionId = sessionFor[k],
                        ClientId = "client-1"
                    }),
                    _ => null!
                });
            _session.Setup(s => s.RevokeTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new TokenRevocationResult { Success = true });
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });

            var ctx = HttpContext(cookieHeader: "rt_a.com=token-a; rt_b.com=token-b; rt_c.com=; other=skip");

            var result = await Create().LogoutUserFromAllSites(ctx.Request);

            // Two non-empty rt_* cookies should be processed; empty one is skipped; "other" is skipped.
            _session.Verify(s => s.RevokeTokenAsync("token-a", It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            _session.Verify(s => s.RevokeTokenAsync("token-b", It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            _refresh.Verify(r => r.RevokeByTokenIdAsync("token-a", "logout"), Times.Once);
            _refresh.Verify(r => r.RevokeByTokenIdAsync("token-b", "logout"), Times.Once);
            result.IsSuccess.Should().BeTrue();
            result.IdpSessionIds.Should().BeEquivalentTo(new[] { "idp-sess-a", "idp-sess-b" });
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.Once);
        }

        // ============ ExecuteLogoutAsync — which tokens it revokes ============

        /// <summary>Live tokens map to an IdP session holding only this user; anything else is unknown.</summary>
        private void SetupLogout(bool root, params string[] liveTokens)
        {
            _tenants.Setup(t => t.GetTenantByID(TenantId)).Returns(RootTenant(root));
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => liveTokens.Contains(key)
                    ? JsonSerializer.Serialize(new RefreshTokenCache { RefreshToken = key, TenantId = TenantId, SessionId = $"sess-{key}", ClientId = "client-1" })
                    : null!);
            _session.Setup(s => s.RevokeTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new TokenRevocationResult { Success = true });
            _session.Setup(s => s.GetSessionAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => new IdpSessionModel
                {
                    SessionId = id,
                    IdleExpiry = DateTime.UtcNow.AddHours(1),
                    AbsoluteExpiry = DateTime.UtcNow.AddDays(1),
                    Accounts = new List<IdpSessionAccount> { new() { UserId = ActorId, TenantId = TenantId } }
                });
            _session.Setup(s => s.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });
        }

        private void VerifyLoggedOut(string token)
        {
            _refresh.Verify(r => r.RevokeByTokenIdAsync(token, "logout"), Times.Once);
            _cache.Verify(c => c.RemoveKeyAsync(token), Times.Once);
            _session.Verify(s => s.RevokeSessionAsync($"sess-{token}", "logout"), Times.Once);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task ExecuteLogout_BodyTokenWithoutCookies_RevokesTheTokenAndItsSession(bool root, bool oauthName)
        {
            SetupLogout(root, "body");
            var request = oauthName
                ? new LogoutRequest { OAuthRefreshToken = "body" }
                : new LogoutRequest { RefreshToken = "body" };

            var result = await Create().ExecuteLogoutAsync(request, HttpContext());

            result.StatusCode.Should().Be(StatusCodes.Status200OK);
            VerifyLoggedOut("body");
        }

        [Fact]
        public async Task ExecuteLogout_Root_BodyTokenAndCookies_RevokesAllOfThem()
        {
            SetupLogout(root: true, "body", "cookie");

            var result = await Create().ExecuteLogoutAsync(
                new LogoutRequest { RefreshToken = "body" }, HttpContext(cookieHeader: "rt_a.com=cookie"));

            result.StatusCode.Should().Be(StatusCodes.Status200OK);
            VerifyLoggedOut("body");
            VerifyLoggedOut("cookie");
        }

        [Fact]
        public async Task ExecuteLogout_Root_BodyTokenAlsoInACookie_IsRevokedOnce()
        {
            SetupLogout(root: true, "same");

            var result = await Create().ExecuteLogoutAsync(
                new LogoutRequest { RefreshToken = "same" }, HttpContext(cookieHeader: "rt_a.com=same"));

            result.StatusCode.Should().Be(StatusCodes.Status200OK);
            VerifyLoggedOut("same");
        }

        [Fact]
        public async Task ExecuteLogout_Root_UnknownBodyTokenWithoutCookies_DoesNotReportSuccess()
        {
            SetupLogout(root: true);

            var result = await Create().ExecuteLogoutAsync(new LogoutRequest { RefreshToken = "gone" }, HttpContext());

            result.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            result.LogoutResponse!.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task ExecuteLogout_Root_UnknownBodyToken_StillLogsOutTheCookieToken()
        {
            SetupLogout(root: true, "cookie");

            var result = await Create().ExecuteLogoutAsync(
                new LogoutRequest { RefreshToken = "gone" }, HttpContext(cookieHeader: "rt_a.com=cookie"));

            result.StatusCode.Should().Be(StatusCodes.Status200OK);
            VerifyLoggedOut("cookie");
        }

        // ============ EnsureIdpSessionForOidcCallbackAsync — happy paths ============

        private static string IdpCookieKey => IdpConstants.BuildIdpSessionCookieKey(TenantId);

        private static IdpSessionModel ValidIdpSession(string sessionId, string userId, string tenantId) => new()
        {
            SessionId = sessionId,
            TenantId = tenantId,
            Accounts = new List<IdpSessionAccount> { new() { UserId = userId, TenantId = tenantId, LoginAt = DateTime.UtcNow } },
            CreatedAt = DateTime.UtcNow,
            LastActivityAt = DateTime.UtcNow,
            IdleExpiry = DateTime.UtcNow.AddHours(1),
            AbsoluteExpiry = DateTime.UtcNow.AddDays(30)
        };

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_NoCookie_CreatesSession_ReturnsTrue()
        {
            _session.Setup(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>())).ReturnsAsync("new-sess");

            var ctx = new DefaultHttpContext();
            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(ctx, "user-1", TenantId);

            result.Should().BeTrue();
            _session.Verify(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>()), Times.Once);
            ctx.Response.Headers.Should().ContainKey("Set-Cookie");
        }

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_H3_TrustedGatewayXff_StoresResolvedClientIp()
        {
            _session.Setup(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>())).ReturnsAsync("new-sess");

            // RemoteIpAddress as the forwarded-header middleware leaves it for a trusted gateway hop.
            // Multi-entry header: a call site reading the raw header would store the spoofable first entry.
            var ctx = await XUnitTest.ApiTests.ForwardedHeadersTestPipeline.ThroughTrustedGatewayAsync("198.51.100.99, 203.0.113.10");
            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(ctx, "user-1", TenantId);

            result.Should().BeTrue();
            _session.Verify(s => s.CreateSessionAsync("user-1", TenantId, "203.0.113.10"), Times.Once);
            _session.Verify(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.Is<string>(ip => ip != null && ip.Contains("198.51.100.99"))), Times.Never);
        }

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_ExistingSession_AccountExists_UpdatesActivity()
        {
            _session.Setup(s => s.GetSessionAsync("sess-1")).ReturnsAsync(ValidIdpSession("sess-1", "user-1", TenantId));
            _session.Setup(s => s.UpdateActivityAsync("sess-1")).ReturnsAsync(true);
            _session.Setup(s => s.RotateSessionAsync("sess-1", It.IsAny<string>())).ReturnsAsync("sess-rot");

            var ctx = HttpContext(cookieHeader: $"{IdpCookieKey}=sess-1");
            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(ctx, "user-1", TenantId);

            result.Should().BeTrue();
            _session.Verify(s => s.UpdateActivityAsync("sess-1"), Times.Once);
            _session.Verify(s => s.AddAccountAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_ExistingSession_NewAccount_AddsAccount()
        {
            _session.Setup(s => s.GetSessionAsync("sess-1")).ReturnsAsync(ValidIdpSession("sess-1", "other-user", TenantId));
            _session.Setup(s => s.AddAccountAsync("sess-1", "user-1", TenantId, "user-1")).ReturnsAsync(true);
            _session.Setup(s => s.RotateSessionAsync("sess-1", It.IsAny<string>())).ReturnsAsync("sess-rot");

            var ctx = HttpContext(cookieHeader: $"{IdpCookieKey}=sess-1");
            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(ctx, "user-1", TenantId);

            result.Should().BeTrue();
            _session.Verify(s => s.AddAccountAsync("sess-1", "user-1", TenantId, "user-1"), Times.Once);
        }

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_InvalidExistingSession_CreatesNew()
        {
            var revoked = ValidIdpSession("sess-1", "user-1", TenantId);
            revoked.RevokedAt = DateTime.UtcNow;
            _session.Setup(s => s.GetSessionAsync("sess-1")).ReturnsAsync(revoked);
            _session.Setup(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>())).ReturnsAsync("new-sess");

            var ctx = HttpContext(cookieHeader: $"{IdpCookieKey}=sess-1");
            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(ctx, "user-1", TenantId);

            result.Should().BeTrue();
            _session.Verify(s => s.CreateSessionAsync("user-1", TenantId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task EnsureIdpSessionForOidcCallback_Exception_ReturnsFalse()
        {
            _session.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new Exception("session store down"));

            var result = await Create().EnsureIdpSessionForOidcCallbackAsync(new DefaultHttpContext(), "user-1", TenantId);

            result.Should().BeFalse();
        }

        // ============ identity-provider pass-throughs ============

        [Fact]
        public async Task CreateIdentityProvider_DelegatesToDomainService()
        {
            _domain.Setup(d => d.CreateIdentityProviderAsync(It.IsAny<SaveIdentityProviderRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await Create().CreateIdentityProviderAsync(new SaveIdentityProviderRequest { Provider = "google" });

            result.IsSuccess.Should().BeTrue();
            _domain.Verify(d => d.CreateIdentityProviderAsync(It.IsAny<SaveIdentityProviderRequest>()), Times.Once);
        }

        [Fact]
        public async Task UpdateIdentityProvider_DelegatesToDomainService()
        {
            _domain.Setup(d => d.UpdateIdentityProviderAsync("idp-1", It.IsAny<UpdateIdentityProviderRequest>()))
                .ReturnsAsync(new BaseResponse { IsSuccess = true });

            var result = await Create().UpdateIdentityProviderAsync("idp-1", new UpdateIdentityProviderRequest());

            result.IsSuccess.Should().BeTrue();
            _domain.Verify(d => d.UpdateIdentityProviderAsync("idp-1", It.IsAny<UpdateIdentityProviderRequest>()), Times.Once);
        }

        [Fact]
        public async Task RotateOidcClientSecret_DelegatesToDomainService()
        {
            _domain.Setup(d => d.RotateOidcClientSecretAsync("idp-1"))
                .ReturnsAsync(new RotateOidcClientSecretResponse { ItemId = "idp-1", ClientId = "c1", ClientSecret = "new-secret" });

            var result = await Create().RotateOidcClientSecretAsync("idp-1");

            result.ClientSecret.Should().Be("new-secret");
        }

        // ============ TriggerBackchannelLogoutAllAsync — configured (unreachable) URI ============

        [Fact]
        public async Task TriggerBackchannelLogoutAll_WithUnreachableUri_ReturnsFalse_AndAudits()
        {
            _repo.Setup(r => r.GetOIDCCredentialsByTenantAsync()).ReturnsAsync(new List<OidcClientRegistration>
            {
                new() { ItemId = "c1", ClientId = "c1", BackChannelLogoutUri = "http://127.0.0.1:1/backchannel-logout" }
            });
            _domain.Setup(d => d.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.2.3.4" });
            _domain.Setup(d => d.GetDeviceInfo(It.IsAny<string>())).Returns((DeviceInformation)null!);

            _httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());

            var result = await Create().TriggerBackchannelLogoutAllAsync(new DefaultHttpContext().Request);

            result.Should().BeFalse();
            // Each failed attempt persists a delivery audit + a security event via the dispatcher.
            _activity.Verify(a => a.SendUserActivityAsync(It.IsAny<UserActivityEvent>()), Times.AtLeastOnce);
        }

        // ============ IsTenantSharedWithUserAsync — the membership rule (SPEC38) ============
        // A person belongs to an environment when their ProjectPeoples row for it has IsCreator = true
        // or IsInvitationConfirmed = true. The mocked collection cannot evaluate a filter, so the filter
        // itself is rendered and asserted; the real-Mongo cases below prove what it admits and refuses.

        private static readonly BsonDocument ExpectedMembershipFilter = new()
        {
            { "UserId", ActorId },
            { "TenantId", TargetTenantId },
            { "$or", new BsonArray { new BsonDocument("IsCreator", true), new BsonDocument("IsInvitationConfirmed", true) } }
        };

        /// <summary>The filter as the driver sends it, as JSON, so a mismatch reads as a diff.</summary>
        private static string Render(FilterDefinition<BsonDocument> filter) =>
            filter.Render(new RenderArgs<BsonDocument>(BsonSerializer.LookupSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry)).ToJson();

        private static readonly object ForbiddenBody = new
        {
            error = "forbidden",
            error_description = "Target tenant is not shared with the requesting user"
        };

        [Fact]
        public async Task IsTenantShared_FilterAsksForTheUserTheTenantAndAnAcceptedOrOwnerRow_InOneRead()
        {
            var captured = new List<FilterDefinition<BsonDocument>>();
            var collection = MockProjectPeoples(shared: true, captured);
            _repo.Setup(r => r.GetCollectionByName<BsonDocument>("ProjectPeoples")).Returns(collection.Object);

            var shared = await Create().IsTenantSharedWithUserAsync(ActorId, TargetTenantId);

            shared.Should().BeTrue();
            captured.Should().ContainSingle();
            Render(captured[0]).Should().Be(ExpectedMembershipFilter.ToJson());
            collection.Verify(c => c.FindAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task IsTenantShared_NoRowMeetsTheRule_ReturnsFalse()
        {
            var captured = new List<FilterDefinition<BsonDocument>>();
            _repo.Setup(r => r.GetCollectionByName<BsonDocument>("ProjectPeoples")).Returns(MockProjectPeoples(shared: false, captured).Object);

            var shared = await Create().IsTenantSharedWithUserAsync(ActorId, TargetTenantId);

            shared.Should().BeFalse();
            Render(captured.Should().ContainSingle().Subject).Should().Be(ExpectedMembershipFilter.ToJson());
        }

        [Fact]
        public async Task IsTenantShared_ReadThrows_ReturnsFalse_AndLogsOneError()
        {
            var collection = new Mock<IMongoCollection<BsonDocument>>();
            collection.Setup(c => c.FindAsync(
                    It.IsAny<FilterDefinition<BsonDocument>>(),
                    It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("store unavailable"));
            _repo.Setup(r => r.GetCollectionByName<BsonDocument>("ProjectPeoples")).Returns(collection.Object);
            var logger = new Mock<ILogger<AuthenticationService>>();

            var shared = await Create(logger.Object).IsTenantSharedWithUserAsync(ActorId, TargetTenantId);

            shared.Should().BeFalse();
            logger.Verify(l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<TimeoutException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteImpersonate_RowNeitherAcceptedNorOwned_Returns403WithTheExistingBody_AndAuditsTheDenial()
        {
            var captured = new List<FilterDefinition<BsonDocument>>();
            SetupValidationPasses(RootTenant(), shared: false, captured);
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            var forbidden = result.Should().BeOfType<ObjectResult>().Subject;
            forbidden.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            forbidden.Value.Should().BeEquivalentTo(ForbiddenBody);
            Render(captured.Should().ContainSingle().Subject).Should().Be(ExpectedMembershipFilter.ToJson());
            _activity.Verify(a => a.SendUserActivityAsync(It.Is<UserActivityEvent>(e =>
                e.Event == LoginAuditEvents.ImpersonationStartDenied && e.Outcome == OAuthError.NotSharedWithUser)), Times.Once);
            _session.Verify(s => s.CreateAndBackupImpersonationSessionAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _session.Verify(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task ExecuteImpersonate_AcceptedMember_AsksWithTheRule_AndIssuesTokens()
        {
            var captured = new List<FilterDefinition<BsonDocument>>();
            SetupValidationPasses(RootTenant(), shared: true, captured);
            _session.Setup(a => a.TryResolveRefreshSessionAsync("root-rt", It.IsAny<IdentityConfiguration>())).ReturnsAsync(ValidRootCache());
            _repo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c1")).ReturnsAsync(new OidcClientRegistration { ItemId = "c1", ClientId = "c1" });
            _session.Setup(s => s.CreateAndBackupImpersonationSessionAsync(ActorId, TenantId, TargetTenantId, "c1", "default"))
                .ReturnsAsync("sess-new");
            _session.Setup(s => s.ManageTokenAsync(It.IsAny<TokenRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<User>()))
                .ReturnsAsync(new TokenResponse { AccessToken = "at", RefreshToken = "rt", TokenType = "Bearer", ExpiresIn = 3600 });
            var req = new ImpersonateRequest { TargetTenantId = TargetTenantId, RefreshToken = "root-rt" };

            var result = await Create().ExecuteImpersonateAsync(req, HttpContext().Request, HttpContext().Response);

            result.Should().BeOfType<OkObjectResult>();
            Render(captured.Should().ContainSingle().Subject).Should().Be(ExpectedMembershipFilter.ToJson());
        }

        // ---- the rule against a real (local, throwaway) Mongo ----

        public static TheoryData<string, string, bool> MembershipRows => new()
        {
            // Spec §7 examples 1-4, C3, C4, C8, C9 and C10, and H6 (several rows, one is enough).
            { "accepted member", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:true, IsCreator:false}]", true },
            { "invited, not accepted", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:false, IsCreator:false}]", false },
            { "owner without the accepted flag", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:false, IsCreator:true}]", true },
            { "neither field", "[{UserId:'actor-1', TenantId:'target-1'}]", false },
            { "no row", "[]", false },
            { "flags stored as text", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:'true', IsCreator:'true'}]", false },
            { "flags stored as numbers", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:1, IsCreator:1}]", false },
            { "flags stored as null", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:null, IsCreator:null}]", false },
            { "accepted row of another user", "[{UserId:'someone-else', TenantId:'target-1', IsInvitationConfirmed:true, IsCreator:true}]", false },
            { "accepted row of another environment", "[{UserId:'actor-1', TenantId:'other-env', IsInvitationConfirmed:true, IsCreator:true}]", false },
            { "several rows, one accepted", "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:false}, {UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:true}]", true },
        };

        private IMongoCollection<BsonDocument> UseRealProjectPeoples(RealMongo mongo, string rowsJson)
        {
            var collection = mongo.Database.GetCollection<BsonDocument>("ProjectPeoples");
            var rows = BsonSerializer.Deserialize<BsonArray>(rowsJson).Select(r => r.AsBsonDocument).ToList();
            if (rows.Count > 0)
            {
                collection.InsertMany(rows);
            }

            _repo.Setup(r => r.GetCollectionByName<BsonDocument>("ProjectPeoples")).Returns(collection);
            return collection;
        }

        [RealMongoTheory]
        [MemberData(nameof(MembershipRows))]
        public async Task IsTenantShared_RealMongo_AdmitsOnlyAnAcceptedOrOwnedRow(string because, string rowsJson, bool expected)
        {
            using var mongo = new RealMongo();
            UseRealProjectPeoples(mongo, rowsJson);

            var shared = await Create().IsTenantSharedWithUserAsync(ActorId, TargetTenantId);

            shared.Should().Be(expected, because);
        }

        [RealMongoFact]
        public async Task IsTenantShared_RealMongo_RootProjectFollowsTheSameRule()
        {
            using var mongo = new RealMongo();
            UseRealProjectPeoples(mongo,
                "[{UserId:'actor-1', TenantId:'tenant-1', IsInvitationConfirmed:false, IsCreator:false}]");

            (await Create().IsTenantSharedWithUserAsync(ActorId, TenantId)).Should().BeFalse();
        }

        [RealMongoFact]
        public async Task IsTenantShared_RealMongo_AcceptingAdmitsAtOnce_AndRemovingTheRowRefusesAgain()
        {
            using var mongo = new RealMongo();
            var collection = UseRealProjectPeoples(mongo,
                "[{UserId:'actor-1', TenantId:'target-1', IsInvitationConfirmed:false, IsCreator:false}]");
            var service = Create();
            var row = Builders<BsonDocument>.Filter.Eq("UserId", ActorId);

            (await service.IsTenantSharedWithUserAsync(ActorId, TargetTenantId)).Should().BeFalse();

            await collection.UpdateOneAsync(row, Builders<BsonDocument>.Update.Set("IsInvitationConfirmed", true));
            (await service.IsTenantSharedWithUserAsync(ActorId, TargetTenantId)).Should().BeTrue();

            await collection.DeleteOneAsync(row);
            (await service.IsTenantSharedWithUserAsync(ActorId, TargetTenantId)).Should().BeFalse();
        }

        [RealMongoFact]
        public async Task IsTenantShared_RealMongo_AcceptedInOneEnvironmentOnly_AdmitsOnlyThere()
        {
            using var mongo = new RealMongo();
            UseRealProjectPeoples(mongo,
                "[{UserId:'actor-1', TenantId:'t-dev', IsInvitationConfirmed:true, IsCreator:false},"
                + " {UserId:'actor-1', TenantId:'t-prod', IsInvitationConfirmed:false, IsCreator:false}]");
            var service = Create();

            (await service.IsTenantSharedWithUserAsync(ActorId, "t-dev")).Should().BeTrue();
            (await service.IsTenantSharedWithUserAsync(ActorId, "t-prod")).Should().BeFalse();
        }
    }
}
