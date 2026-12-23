using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Dtos;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.Dtos;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.TestDoubles;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth
{
    /// <summary>
    /// <c>POST auth/social/initiate</c> (<see cref="AuthenticationService.InitiateSocialAuthenticationAsync"/>) against
    /// today's GET (<see cref="AuthenticationService.GetSocialAuthorizationUrlAsync"/>), spec #753 §6.4: H9, H10, C14,
    /// C21, C22, C23; and the hint on the IAM login page's provider start (<see cref="AuthenticationService.GetOidcSocialAuthorizationUrlAsync"/>,
    /// §6.5, H11).
    /// </summary>
    public class SocialInitiateLoginHintTests : IDisposable
    {
        private readonly Mock<IAuthenticationRepository> _repo = new(MockBehavior.Strict);
        private readonly Mock<ICacheClient> _cache = new(MockBehavior.Strict);
        private readonly Mock<IAuthenticationDomainService> _domain = new(MockBehavior.Strict);
        private readonly Mock<IAuthSessionFacade> _session = new(MockBehavior.Strict);
        private readonly Mock<ITenants> _tenants = new(MockBehavior.Strict);
        private readonly Mock<IUserActivityDispatcher> _activity = new(MockBehavior.Strict);
        private readonly Mock<IRefreshTokenRepository> _refresh = new(MockBehavior.Strict);
        private readonly CapturingLogger<AuthenticationService> _logger = new();
        private FakeLoginPolicy LoginPolicy { get; } = new();
        private readonly List<string> _cachedValues = [];

        private const string RedirectUri = "https://app.example.com/cb";
        private const string Hint = "jdoe+x@selisegroup.com";

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        public SocialInitiateLoginHintTests()
        {
            SetContext();
        }

        private static void SetContext()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationService Create() =>
            new(_logger, _cache.Object, _repo.Object, _domain.Object, _session.Object, _tenants.Object,
                _activity.Object, _refresh.Object, LoginPolicy, new Mock<IHttpClientFactory>().Object);

        private static IdentityProvider Provider(string provider, string authorizationUrl) => new()
        {
            ItemId = $"{provider}-id",
            Provider = provider,
            ProviderType = "social",
            ClientId = "cid",
            ClientSecret = "s",
            TokenEndpointAuthMethod = "client_secret_post",
            DisplayName = provider,
            IsActive = true,
            AuthorizationUrl = authorizationUrl,
            RedirectUris = new List<string> { RedirectUri },
            Scope = "openid email"
        };

        private const string GoogleUrl = "https://accounts.google.com/o/oauth2/v2/auth";
        // An authorization URL that already has a query: the builder's "&" separator branch.
        private const string MicrosoftUrl = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?domain_hint=organizations";
        private const string GitHubUrl = "https://github.com/login/oauth/authorize";

        private void ProviderIs(IdentityProvider provider)
        {
            _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(provider);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((_, value, _) => _cachedValues.Add(value))
                .ReturnsAsync(true);
        }

        private static InitiateSocialAuthenticationRequest Post(string? loginHint = null, string? prompt = null, string? oidcClientId = null,
            string redirectUri = RedirectUri) => new()
        {
            ClientId = "cid",
            RedirectUri = redirectUri,
            OidcClientId = oidcClientId,
            LoginHint = loginHint,
            Prompt = prompt
        };

        private static string Body(IActionResult result) =>
            JsonSerializer.Serialize(result.Should().BeAssignableTo<ObjectResult>().Subject.Value, WebJson);

        private static string AuthorizationUrl(IActionResult result) =>
            JsonDocument.Parse(Body(result.Should().BeOfType<OkObjectResult>().Subject)).RootElement.GetProperty("authorizationUrl").GetString()!;

        private static Dictionary<string, string> Query(string url)
        {
            var query = new Uri(url).Query;
            return QueryHelpers.ParseQuery(query).ToDictionary(p => p.Key, p =>
            {
                p.Value.Count.Should().Be(1, $"parameter {p.Key} must appear once");
                return p.Value.ToString();
            });
        }

        private static Dictionary<string, string> WithoutState(Dictionary<string, string> query) =>
            query.Where(p => p.Key != "state").ToDictionary(p => p.Key, p => p.Value);

        /// <summary>GET's URL with its state swapped for POST's, so the two can be compared byte for byte.</summary>
        private static string WithStateOf(string getUrl, string postUrl) =>
            getUrl.Replace($"state={Query(getUrl)["state"]}", $"state={Query(postUrl)["state"]}", StringComparison.Ordinal);

        // ---------- H9: hint and prompt for Google and Microsoft ----------

        [Theory]
        [InlineData("google", GoogleUrl)]
        [InlineData("microsoft", MicrosoftUrl)]
        [InlineData(" Microsoft ", GoogleUrl)]
        public async Task H9_HintAndSelectAccount_AreAppendedToGetsUrl(string provider, string authorizationUrl)
        {
            ProviderIs(Provider(provider, authorizationUrl));
            var service = Create();

            var get = AuthorizationUrl(await service.GetSocialAuthorizationUrlAsync("cid", RedirectUri));
            var post = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(Hint, "select_account")));

            post.Should().Be(WithStateOf(get, post) + "&login_hint=jdoe%2Bx%40selisegroup.com&prompt=select_account");

            var expected = WithoutState(Query(get));
            expected["login_hint"] = Hint;
            expected["prompt"] = "select_account";
            WithoutState(Query(post)).Should().BeEquivalentTo(expected);
            Query(post)["state"].Should().NotBe(Query(get)["state"]);
        }

        [Fact]
        public async Task H9_HintAlone_AndPromptAlone_AreAppendedAlone()
        {
            ProviderIs(Provider("google", GoogleUrl));
            var service = Create();

            var get = AuthorizationUrl(await service.GetSocialAuthorizationUrlAsync("cid", RedirectUri));
            var hintOnly = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(loginHint: "jdoe@selisegroup.com")));
            var promptOnly = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(prompt: "select_account")));

            hintOnly.Should().Be(WithStateOf(get, hintOnly) + "&login_hint=jdoe%40selisegroup.com");
            promptOnly.Should().Be(WithStateOf(get, promptOnly) + "&prompt=select_account");
        }

        [Fact]
        public async Task H9_TheResponseKeepsTodaysShape()
        {
            var provider = Provider("google", GoogleUrl);
            provider.RequirePkce = true;
            ProviderIs(provider);

            var result = await Create().InitiateSocialAuthenticationAsync(Post(Hint, "select_account"));

            var root = JsonDocument.Parse(Body(result)).RootElement;
            root.EnumerateObject().Select(p => p.Name).Should().Equal("authorizationUrl", "requirePkce");
            root.GetProperty("requirePkce").GetBoolean().Should().BeTrue();
        }

        [Fact]
        public async Task H9_FallbackUrlBranch_AlsoCarriesTheHintAndPrompt()
        {
            // Without a request context the builder's tenant_id read fails and it falls back to its simple URL.
            ProviderIs(Provider("google", GoogleUrl));
            var service = Create();
            BlocksContext.SetContext(null);
            try
            {
                var get = AuthorizationUrl(await service.GetSocialAuthorizationUrlAsync("cid", RedirectUri));
                var post = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(Hint, "select_account")));

                get.Should().NotContain("tenant_id=", "this test is about the fallback branch");
                post.Should().Be(WithStateOf(get, post) + "&login_hint=jdoe%2Bx%40selisegroup.com&prompt=select_account");
            }
            finally
            {
                SetContext();
            }
        }

        // ---------- H10: nothing to add, or another provider ----------

        [Theory]
        [InlineData(null, null)]
        [InlineData("", "")]
        public async Task H10_NeitherHintNorPrompt_GivesExactlyGetsParameters(string? hint, string? prompt)
        {
            ProviderIs(Provider("google", GoogleUrl));
            var service = Create();

            var get = AuthorizationUrl(await service.GetSocialAuthorizationUrlAsync("cid", RedirectUri));
            var post = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(hint, prompt)));

            post.Should().Be(WithStateOf(get, post));
            WithoutState(Query(post)).Should().BeEquivalentTo(WithoutState(Query(get)));
            Query(post)["state"].Should().NotBe(Query(get)["state"]);
        }

        [Theory]
        [InlineData("github", GitHubUrl)]
        [InlineData("keycloak", "https://sso.example.com/realms/x/protocol/openid-connect/auth")]
        public async Task H10_OtherProviders_AcceptBoth_ButNothingIsAppended(string provider, string authorizationUrl)
        {
            ProviderIs(Provider(provider, authorizationUrl));
            var service = Create();

            var get = AuthorizationUrl(await service.GetSocialAuthorizationUrlAsync("cid", RedirectUri));
            var post = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(Hint, "select_account")));

            post.Should().Be(WithStateOf(get, post));
            post.Should().NotContain("login_hint").And.NotContain("prompt=");
        }

        // ---------- C14: invalid hint or prompt, before any I/O ----------

        public static TheoryData<string> InvalidHints() => new()
        {
            "not-an-email",
            "jdoe@",
            "@selisegroup.com",
            " ",
            " jdoe@selisegroup.com",
            new string('a', 239) + "@selisegroup.com", // 255 characters
        };

        [Theory]
        [MemberData(nameof(InvalidHints))]
        public async Task C14_InvalidLoginHint_Is400_WithoutReadingTheProviderOrWritingTheCache(string hint)
        {
            var result = await Create().InitiateSocialAuthenticationAsync(Post(hint, "select_account"));

            result.Should().BeOfType<BadRequestObjectResult>();
            Body(result).Should().Be(
                "{\"error\":\"invalid_request\",\"error_description\":\"loginHint must be a valid email address of at most 254 characters.\"}");
            _repo.VerifyNoOtherCalls();
            _cache.VerifyNoOtherCalls();
            LoginPolicy.Checks.Should().BeEmpty();
        }

        [Fact]
        public async Task C14_AHintOfExactly254Characters_IsAccepted()
        {
            ProviderIs(Provider("google", GoogleUrl));
            var hint = new string('a', 238) + "@selisegroup.com";
            hint.Length.Should().Be(254);

            var result = await Create().InitiateSocialAuthenticationAsync(Post(hint));

            AuthorizationUrl(result).Should().EndWith("&login_hint=" + Uri.EscapeDataString(hint));
        }

        [Theory]
        [InlineData("consent")]
        [InlineData("login")]
        [InlineData("none")]
        [InlineData("SELECT_ACCOUNT")]
        [InlineData(" select_account")]
        public async Task C14_PromptOtherThanSelectAccount_Is400_WithoutAnyIo(string prompt)
        {
            var result = await Create().InitiateSocialAuthenticationAsync(Post(Hint, prompt));

            result.Should().BeOfType<BadRequestObjectResult>();
            Body(result).Should().Be("{\"error\":\"invalid_request\",\"error_description\":\"prompt supports only select_account.\"}");
            _repo.VerifyNoOtherCalls();
            _cache.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task C14_AnInvalidHint_BeatsAnUnknownProvider()
        {
            // No provider is set up: a provider read would throw on the strict mock.
            var result = await Create().InitiateSocialAuthenticationAsync(Post("nope", null));

            Body(result).Should().Contain("loginHint must be a valid email");
        }

        // ---------- C22: URL-significant characters ----------

        [Theory]
        [InlineData("a&prompt=none@selisegroup.com")]
        [InlineData("a=b@selisegroup.com")]
        [InlineData("a#c@selisegroup.com")]
        [InlineData("a+b@selisegroup.com")]
        [InlineData("x&client_id=evil&redirect_uri=y@selisegroup.com")]
        public async Task C22_UrlSignificantCharacters_ArePercentEncoded_SoNoParameterIsAddedOrReplaced(string hint)
        {
            ProviderIs(Provider("google", GoogleUrl));
            var service = Create();

            var get = Query(AuthorizationUrl(await service.GetSocialAuthorizationUrlAsync("cid", RedirectUri)));
            var postUrl = AuthorizationUrl(await service.InitiateSocialAuthenticationAsync(Post(hint)));
            var post = Query(postUrl);

            new Uri(postUrl).Fragment.Should().BeEmpty();
            post.Keys.Should().BeEquivalentTo(get.Keys.Append("login_hint"));
            post["login_hint"].Should().Be(hint);
            WithoutState(post).Where(p => p.Key != "login_hint").Should().BeEquivalentTo(WithoutState(get));
        }

        // ---------- C23: the hint never reaches the cached state ----------

        [Fact]
        public async Task C23_TheCachedStateInfo_NeverHoldsTheHint()
        {
            ProviderIs(Provider("microsoft", MicrosoftUrl));

            var result = await Create().InitiateSocialAuthenticationAsync(Post(Hint, "select_account"));

            result.Should().BeOfType<OkObjectResult>();
            var cached = _cachedValues.Should().ContainSingle().Subject;
            cached.Should().NotContain("jdoe").And.NotContain("selisegroup").And.NotContainEquivalentOf("hint");
            var state = JsonSerializer.Deserialize<StateInfo>(cached)!;
            state.ClientId.Should().Be("cid");
            state.RedirectUri.Should().Be(RedirectUri);
        }

        // ---------- today's GET errors still apply on POST ----------

        public enum Failure { ProviderNotFound, ProviderInactive, NotSocial, UnknownAppClient, PolicyRefused, UnregisteredRedirectUri }

        [Theory]
        [InlineData(Failure.ProviderNotFound, 404)]
        [InlineData(Failure.ProviderInactive, 400)]
        [InlineData(Failure.NotSocial, 400)]
        [InlineData(Failure.UnknownAppClient, 400)]
        [InlineData(Failure.PolicyRefused, 403)]
        [InlineData(Failure.UnregisteredRedirectUri, 400)]
        public async Task C19_GetsErrors_AreAnsweredTheSameOnPost_EvenWithAValidHint(Failure failure, int status)
        {
            var provider = Provider("google", GoogleUrl);
            string? appClientId = null;
            var redirectUri = RedirectUri;
            switch (failure)
            {
                case Failure.ProviderNotFound:
                    _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync((IdentityProvider)null!);
                    break;
                case Failure.ProviderInactive:
                    provider.IsActive = false;
                    break;
                case Failure.NotSocial:
                    provider.ProviderType = "enterprise";
                    break;
                case Failure.UnknownAppClient:
                    appClientId = "app-missing";
                    _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-missing")).ReturnsAsync((OidcClientRegistration)null!);
                    break;
                case Failure.PolicyRefused:
                    LoginPolicy.Decide = (_, _, _, _) => LoginPolicyDecision.Denied("Social sign-in is turned off for this project.");
                    break;
                case Failure.UnregisteredRedirectUri:
                    redirectUri = "https://evil.example.com/cb";
                    break;
            }
            if (failure != Failure.ProviderNotFound)
                _repo.Setup(r => r.GetIdentityProviderByClientIdAsync("cid")).ReturnsAsync(provider);
            var service = Create();

            var get = await service.GetSocialAuthorizationUrlAsync("cid", redirectUri, appClientId);
            var post = await service.InitiateSocialAuthenticationAsync(Post(Hint, "select_account", appClientId, redirectUri));

            post.GetType().Should().Be(get.GetType());
            var postResult = (ObjectResult)post;
            (postResult.StatusCode ?? (post is NotFoundObjectResult ? 404 : 400)).Should().Be(status);
            postResult.StatusCode.Should().Be(((ObjectResult)get).StatusCode);
            Body(post).Should().Be(Body(get));
            _cache.VerifyNoOtherCalls();
        }

        // ---------- C21: logging ----------

        [Fact]
        public async Task C21_TheDebugLine_MasksTheHintsLocalPart()
        {
            ProviderIs(Provider("google", GoogleUrl));

            await Create().InitiateSocialAuthenticationAsync(Post(Hint, "select_account"));

            var line = _logger.Entries.Should().ContainSingle(e => e.Message.Contains("carries a login hint")).Subject;
            line.Level.Should().Be(LogLevel.Debug);
            line.Message.Should().Be("Social sign-in for cid carries a login hint ***@selisegroup.com");
            _logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text =>
            {
                text.Should().NotContain(Hint);
                text.Should().NotContain("jdoe");
            });
        }

        [Fact]
        public async Task C21_ARefusedHint_IsNeverLogged()
        {
            await Create().InitiateSocialAuthenticationAsync(Post("jdoe.private&x", null));

            _logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text => text.Should().NotContain("jdoe.private"));
        }

        // ---------- H11: the IAM login page's provider start (OidcContext.LoginHint) ----------

        private async Task<string> OidcStartUrl(OidcContext context, string provider = "google", string authorizationUrl = GoogleUrl)
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync(JsonSerializer.Serialize(context));
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" });
            ProviderIs(Provider(provider, authorizationUrl));

            var result = await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", RedirectUri);

            return AuthorizationUrl(result);
        }

        [Theory]
        [InlineData("google", GoogleUrl)]
        [InlineData("microsoft", MicrosoftUrl)]
        public async Task H11_AContextWithAHint_AppendsItForGoogleAndMicrosoft(string provider, string authorizationUrl)
        {
            var without = await OidcStartUrl(new OidcContext { ClientId = "app-1" }, provider, authorizationUrl);
            var with = await OidcStartUrl(new OidcContext { ClientId = "app-1", LoginHint = "jdoe@selisegroup.com" }, provider, authorizationUrl);

            with.Should().Be(WithStateOf(without, with) + "&login_hint=jdoe%40selisegroup.com");
        }

        [Fact]
        public async Task H11_AContextWithoutAHint_GivesTodaysUrl()
        {
            var url = await OidcStartUrl(new OidcContext { ClientId = "app-1" });

            Query(url).Keys.Should().BeEquivalentTo("response_type", "client_id", "redirect_uri", "scope", "state", "tenant_id");
            url.Should().NotContain("login_hint").And.NotContain("prompt=");
        }

        [Fact]
        public async Task H11_AnOlderCachedContextWithoutTheField_MeansNoHint()
        {
            _cache.Setup(c => c.GetStringValueAsync("oidc_context:state")).ReturnsAsync("{\"clientId\":\"app-1\"}");
            _repo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ReturnsAsync(new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1" });
            ProviderIs(Provider("google", GoogleUrl));

            var url = AuthorizationUrl(await Create().GetOidcSocialAuthorizationUrlAsync("cid", "state", RedirectUri));

            url.Should().NotContain("login_hint");
        }

        [Fact]
        public async Task H11_OtherProviders_GetNoHint()
        {
            var url = await OidcStartUrl(new OidcContext { ClientId = "app-1", LoginHint = "jdoe@selisegroup.com" }, "github", GitHubUrl);

            url.Should().NotContain("login_hint").And.NotContain("selisegroup");
        }

        [Fact]
        public async Task H11_HintAndSelectAccountPrompt_AreBothSent()
        {
            var url = await OidcStartUrl(new OidcContext
            {
                ClientId = "app-1",
                LoginHint = "jdoe+x@selisegroup.com",
                ProviderPrompt = SsoSignInIntent.SelectAccountPrompt
            }, "microsoft", MicrosoftUrl);

            url.Should().EndWith("&login_hint=jdoe%2Bx%40selisegroup.com&prompt=select_account");
            Query(url)["login_hint"].Should().Be("jdoe+x@selisegroup.com");
        }

        [Fact]
        public async Task H11_C21_TheOidcStartsLogLine_MasksTheHint()
        {
            await OidcStartUrl(new OidcContext { ClientId = "app-1", LoginHint = "jdoe.private@selisegroup.com" });

            _logger.Entries.Should().Contain(e => e.Message == "Social sign-in for cid carries a login hint ***@selisegroup.com");
            _logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text => text.Should().NotContain("jdoe.private"));
        }

        [Fact]
        public async Task H11_C23_TheSocialStateNeverHoldsTheHint()
        {
            await OidcStartUrl(new OidcContext { ClientId = "app-1", LoginHint = "jdoe@selisegroup.com" });

            _cachedValues.Should().ContainSingle().Which.Should().NotContain("jdoe").And.NotContain("selisegroup");
        }
    }
}
