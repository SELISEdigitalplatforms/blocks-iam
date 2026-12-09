using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.OAuth
{
    /// <summary>
    /// Covers Microsoft profile resolution: the consumer-safe Graph retry, the profile gaps filled from the validated
    /// id_token, and the identity (directory + object id) and roles taken only from a token the real validator accepted.
    /// </summary>
    public class MicrosoftProfileEnrichmentTests
    {
        private const string ClientId = "client-1";
        private const string TokenUrl = "https://login.microsoftonline.com/common/oauth2/v2.0/token";
        private const string GraphUrl = "https://graph.microsoft.com/v1.0/me";
        private const string Consumer = MicrosoftTestTokens.ConsumerTenantId;

        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<IHttpService> _http = new();
        private readonly List<string> _graphCalls = [];

        private MicrosoftLogInService CreateMicrosoft() =>
            new(NullLogger<MicrosoftLogInService>.Instance, _authRepo.Object, _http.Object,
                TestDoubles.IdentityProviderSecretTestDoubles.Resolver(), MicrosoftTestTokens.Validator());

        private static IdentityProvider Provider() => new()
        {
            Provider = "microsoft",
            ProviderType = "social",
            ClientId = ClientId,
            ClientSecret = "secret-1",
            TokenEndpointAuthMethod = "client_secret_post",
            TokenUrl = TokenUrl,
            UserInfoUrl = GraphUrl,
            InitialRoles = ["init-role"],
            InitialPermissions = ["perm-1"]
        };

        private static StateInfo State() => new()
        {
            ClientId = ClientId,
            Provider = "microsoft",
            Audience = "aud-1",
            Code = "auth-code",
            RedirectUri = "https://app/callback"
        };

        private void SetupProviderAndToken(string idToken)
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(Provider());
            _http.Setup(h => h.SendFormUrlEncoded<SocialOauthAccessToken>(
                    It.IsAny<HttpMethod>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(),
                    It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
                .ReturnsAsync((new SocialOauthAccessToken { AccessToken = "at-1", IdToken = idToken }, ""));
        }

        /// <summary>Answers the Graph call based on whether the projection asks for directory-only attributes.</summary>
        private void SetupGraph(MicrosoftUserData? directoryResult, string directoryError, MicrosoftUserData? consumerResult, string consumerError)
        {
            _http.Setup(h => h.Get<MicrosoftUserData>(
                    It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(),
                    It.IsAny<CancellationToken>(), It.IsAny<int?>()))
                .ReturnsAsync((string url, Dictionary<string, string> _, CancellationToken _, int? _) =>
                {
                    _graphCalls.Add(url);
                    return url.Contains("department", StringComparison.Ordinal)
                        ? (directoryResult!, directoryError)
                        : (consumerResult!, consumerError);
                });
        }

        private static string Token(string objectId, string tenantId = Consumer, params (string Key, string Value)[] claims) =>
            MicrosoftTestTokens.Issue(ClientId, claims, tenantId: tenantId, objectId: objectId);

        private const string Graph403 =
            "{\"error\":{\"code\":\"UnknownError\",\"message\":\"\",\"innerError\":{\"date\":\"2026-08-16T10:47:19\"}}}";

        // ---------- consumer-safe Graph projection ----------

        [Fact]
        public async Task Callback_RetriesWithoutDirectoryAttributes_WhenGraphRejectsProjection()
        {
            SetupProviderAndToken(Token("msa-1", Consumer, ("preferred_username", "user@outlook.com")));
            SetupGraph(null, Graph403, new MicrosoftUserData { UserPrincipalName = "user@outlook.com", ExternalProviderUserId = "msa-1" }, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            _graphCalls.Should().HaveCount(2);
            _graphCalls[0].Should().Contain("department").And.Contain("employeeId");
            _graphCalls[1].Should().NotContain("department").And.NotContain("employeeId");
            result.ExternalUserData.UserPrincipalName.Should().Be("user@outlook.com");
            result.ExternalUserData.ExternalProviderUserId.Should().Be("msa-1");
        }

        [Fact]
        public async Task Callback_CompletesWithEmptyDirectoryAttributes_WhenRetryPathUsed()
        {
            SetupProviderAndToken(Token("msa-1", Consumer, ("preferred_username", "user@outlook.com")));
            SetupGraph(null, Graph403, new MicrosoftUserData { UserPrincipalName = "user@outlook.com", ExternalProviderUserId = "msa-1" }, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.Department.Should().BeNullOrEmpty();
            result.ExternalUserData.EmployeeId.Should().BeNullOrEmpty();
            result.ExternalUserData.UserPrincipalName.Should().Be("user@outlook.com");
        }

        // ---------- organizational accounts ----------

        [Fact]
        public async Task Callback_OrgAccount_MakesSingleGraphCall_AndKeepsDirectoryAttributes()
        {
            SetupProviderAndToken(Token("aad-1", MicrosoftTestTokens.OrgTenantId, ("preferred_username", "other@outlook.com")));
            SetupGraph(
                new MicrosoftUserData
                {
                    Email = "user@company.com",
                    UserPrincipalName = "user@company.com",
                    ExternalProviderUserId = "aad-1",
                    Department = "Engineering",
                    EmployeeId = "E-42"
                },
                "", null, "should not be reached");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            _graphCalls.Should().ContainSingle();
            result.ErrorCode.Should().BeNull();
            result.ExternalUserData.Email.Should().Be("user@company.com");
            result.ExternalUserData.Department.Should().Be("Engineering");
            result.ExternalUserData.EmployeeId.Should().Be("E-42");
            result.ExternalUserData.ExternalProviderUserId.Should().Be("aad-1");
        }

        [Fact]
        public async Task Callback_OrgAccount_GraphEmailWins_OverIdTokenClaim()
        {
            SetupProviderAndToken(Token("aad-1", MicrosoftTestTokens.OrgTenantId, ("preferred_username", "claim@outlook.com")));
            SetupGraph(new MicrosoftUserData { Email = "user@company.com", ExternalProviderUserId = "aad-1" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.Email.Should().Be("user@company.com");
            result.ExternalUserData.ExternalProviderUserId.Should().Be("aad-1");
        }

        [Fact]
        public async Task Callback_SetsTheTenantSpecificIssuer_FromTheValidatedToken()
        {
            SetupProviderAndToken(Token("aad-1", MicrosoftTestTokens.OrgTenantId, ("preferred_username", "user@company.com")));
            SetupGraph(new MicrosoftUserData { Email = "user@company.com", ExternalProviderUserId = "aad-1" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.ExternalIssuer.Should().Be(MicrosoftTestTokens.IssuerFor(MicrosoftTestTokens.OrgTenantId));
        }

        [Fact]
        public async Task Callback_Refuses_WhenGraphNamesADifferentObjectIdThanTheToken()
        {
            SetupProviderAndToken(Token("token-oid", MicrosoftTestTokens.OrgTenantId, ("preferred_username", "user@company.com")));
            SetupGraph(new MicrosoftUserData { Email = "user@company.com", ExternalProviderUserId = "graph-oid" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
            result.ExternalUserData.Email.Should().BeNullOrEmpty();
            result.ExternalUserData.ExternalProviderUserId.Should().BeNullOrEmpty();
        }

        // ---------- profile gaps filled from the validated id_token ----------

        /// <summary>Graph 403 on both projections: the person comes from the validated token alone.</summary>
        [Fact]
        public async Task Callback_ResolvesEmailAndUserIdFromIdToken_WhenGraphFailsEntirely()
        {
            SetupProviderAndToken(Token("msa-oid", Consumer, new[]
            {
                ("preferred_username", "user@outlook.com"), ("name", "MSA User"), ("given_name", "MSA"), ("family_name", "User")
            }));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.Email.Should().Be("user@outlook.com");
            result.ExternalUserData.ExternalProviderUserId.Should().Be("msa-oid");
            result.ExternalUserData.DisplayName.Should().Be("MSA User");
            result.ExternalUserData.FirstName.Should().Be("MSA");
            result.ExternalUserData.LastName.Should().Be("User");
        }

        [Fact]
        public async Task Callback_Refuses_WhenTheTokenHasNoObjectId()
        {
            SetupProviderAndToken(MicrosoftTestTokens.Issue(ClientId, new[] { ("preferred_username", "user@outlook.com"), ("sub", "msa-sub") },
                tenantId: Consumer, objectId: null));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
            result.ExternalUserData.ExternalProviderUserId.Should().BeNullOrEmpty();
        }

        [Fact]
        public async Task Callback_ResolvesEmailFromEmailClaim_WhenGraphReturnsNullEmailFields()
        {
            SetupProviderAndToken(Token("msa-1", Consumer, ("email", "live.user@hotmail.com")));
            SetupGraph(new MicrosoftUserData { Email = null!, UserPrincipalName = null!, ExternalProviderUserId = "msa-1" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            _graphCalls.Should().ContainSingle();
            result.ExternalUserData.Email.Should().Be("live.user@hotmail.com");
            result.ExternalUserData.ExternalProviderUserId.Should().Be("msa-1");
        }

        [Fact]
        public async Task Callback_ResolvesEmailFromUpnClaim_WhenPreferredUsernameAndEmailAbsent()
        {
            SetupProviderAndToken(Token("oid-1", MicrosoftTestTokens.OrgTenantId, ("upn", "upn.user@company.com")));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.Email.Should().Be("upn.user@company.com");
        }

        [Fact]
        public async Task Callback_DoesNotOverrideGraphUserPrincipalName_WithIdTokenClaim()
        {
            SetupProviderAndToken(Token("aad-1", MicrosoftTestTokens.OrgTenantId, ("preferred_username", "claim@outlook.com")));
            SetupGraph(new MicrosoftUserData { Email = null!, UserPrincipalName = "graph@company.com", ExternalProviderUserId = "aad-1" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            // UserPrincipalName is a valid email source; NormalizeExternalUserEmail promotes it later.
            result.ExternalUserData.Email.Should().BeNull();
            result.ExternalUserData.UserPrincipalName.Should().Be("graph@company.com");
        }

        // ---------- an unusable id_token ends the sign-in: no Graph-only identity ----------

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not-a-jwt")]
        [InlineData("aaa.bbb.ccc")]
        public async Task Callback_RefusesWithoutThrowing_WhenIdTokenUnusable(string? idToken)
        {
            SetupProviderAndToken(idToken!);
            SetupGraph(new MicrosoftUserData { Email = "user@company.com", ExternalProviderUserId = "aad-1" }, "", null, "");

            var act = async () => await CreateMicrosoft().HandleSocialLoginCallback(State());

            var result = await act.Should().NotThrowAsync();
            result.Subject.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
            result.Subject.ExternalUserData.Email.Should().BeNullOrEmpty();
            result.Subject.ExternalUserData.Roles.Should().BeNullOrEmpty();
            _graphCalls.Should().BeEmpty("Graph is never asked for an identity the token could not vouch for");
        }

        [Fact]
        public async Task Callback_Refuses_WhenAudienceDoesNotMatchClientId()
        {
            SetupProviderAndToken(MicrosoftTestTokens.Issue("some-other-client", new[] { ("preferred_username", "attacker@evil.com") }));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
            result.ExternalUserData.Email.Should().BeNullOrEmpty();
            result.ExternalUserData.ExternalProviderUserId.Should().BeNullOrEmpty();
        }

        [Fact]
        public async Task Callback_Refuses_WhenIssuerIsNotMicrosoft()
        {
            SetupProviderAndToken(MicrosoftTestTokens.Issue(ClientId, new[] { ("preferred_username", "attacker@evil.com") },
                issuer: "https://evil.example.com/v2.0"));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
            result.ExternalUserData.Email.Should().BeNullOrEmpty();
        }

        [Fact]
        public async Task Callback_Refuses_WhenSignedWithAKeyMicrosoftNeverPublished()
        {
            SetupProviderAndToken(MicrosoftTestTokens.Issue(ClientId, new[] { ("preferred_username", "user@outlook.com"), ("roles", "admin") },
                signingKey: MicrosoftTestTokens.OtherKey));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
            result.ExternalUserData.Roles.Should().NotContain("admin");
        }

        [Fact]
        public async Task Callback_AcceptsAValidToken_WithAMicrosoftIssuer()
        {
            SetupProviderAndToken(Token("msa-oid", Consumer, ("preferred_username", "user@outlook.com")));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().BeNull();
            result.ExternalUserData.Email.Should().Be("user@outlook.com");
        }

        // ---------- roles come from the validated token ----------

        [Fact]
        public async Task Callback_StillExtractsRoles_WhenGraphFails()
        {
            SetupProviderAndToken(Token("msa-oid", Consumer, new[] { ("preferred_username", "user@outlook.com"), ("roles", "ms-role") }));
            SetupGraph(null, Graph403, null, Graph403);

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.Roles.Should().BeEquivalentTo(new[] { "ms-role", "init-role" });
        }

        [Fact]
        public async Task Callback_FailsClosed_WhenNoValidatorIsConfigured()
        {
            SetupProviderAndToken(Token("msa-oid", Consumer, ("preferred_username", "user@outlook.com")));
            SetupGraph(null, Graph403, null, Graph403);
            var service = new MicrosoftLogInService(NullLogger<MicrosoftLogInService>.Instance, _authRepo.Object, _http.Object,
                TestDoubles.IdentityProviderSecretTestDoubles.Resolver(), null!);

            var result = await service.HandleSocialLoginCallback(State());

            result.ErrorCode.Should().Be(ExternalIdentityErrors.MicrosoftTokenInvalid);
        }
    
        // ---------- xms_edov and the issuer come only from the validated id_token (724c9698) ----------

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Callback_CarriesTheTokensEmailDomainVerdict(bool verdict)
        {
            var token = MicrosoftTestTokens.Issue(ClientId, tenantId: MicrosoftTestTokens.OrgTenantId, objectId: "aad-1", typedClaims:
                [new System.Security.Claims.Claim("xms_edov", verdict ? "true" : "false", System.Security.Claims.ClaimValueTypes.Boolean)]);
            SetupProviderAndToken(token);
            SetupGraph(new MicrosoftUserData { Email = "jane@acme.com", ExternalProviderUserId = "aad-1" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ErrorCode.Should().BeNull();
            result.ExternalUserData.EmailDomainVerified.Should().Be(verdict);
            result.ExternalUserData.ExternalIssuer.Should().Be(MicrosoftTestTokens.IssuerFor(MicrosoftTestTokens.OrgTenantId));
        }

        [Fact]
        public async Task Callback_WithoutXmsEdov_LeavesTheVerdictUnknown()
        {
            SetupProviderAndToken(Token("aad-1", MicrosoftTestTokens.OrgTenantId));
            SetupGraph(new MicrosoftUserData { Email = "jane@acme.com", ExternalProviderUserId = "aad-1" }, "", null, "");

            var result = await CreateMicrosoft().HandleSocialLoginCallback(State());

            result.ExternalUserData.EmailDomainVerified.Should().BeNull();
        }

        [Fact]
        public void GraphJson_CanNeverSetTheIssuerOrTheEmailDomainVerdict()
        {
            const string json =
                "{\"mail\":\"jane@acme.com\",\"id\":\"aad-1\",\"ExternalIssuer\":\"https://evil\",\"externalIssuer\":\"https://evil\"," +
                "\"EmailDomainVerified\":true,\"emailDomainVerified\":true,\"xms_edov\":true}";

            var viaSystemText = System.Text.Json.JsonSerializer.Deserialize<MicrosoftUserData>(
                json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            var viaNewtonsoft = Newtonsoft.Json.JsonConvert.DeserializeObject<MicrosoftUserData>(json)!;

            foreach (var user in new[] { viaSystemText, viaNewtonsoft })
            {
                user.ExternalIssuer.Should().BeNull();
                user.EmailDomainVerified.Should().BeNull();
            }

            viaSystemText.Email.Should().Be("jane@acme.com");
        }

        [Fact]
        public void ProvidersWithoutAVerifiedToken_NeverCarryAnEmailDomainVerdict()
        {
            IExternalUserData google = new GoogleUserData();
            google.EmailDomainVerified = false;

            google.EmailDomainVerified.Should().BeNull("only the Microsoft data class keeps the token's verdict");
        }
    }
}
