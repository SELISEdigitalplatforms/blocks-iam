using Authentication.DomainService.Authentication;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared.RequestModel;
using Authentication.DomainService.Shared.ResponseModel;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Secrets;
using FluentAssertions;
using Iam.DomainService.Dtos;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Idp.DomainService.Oidc.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth
{
    public class IdpServiceTests : IDisposable
    {
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<IAuthorizationCodeRepository> _authCodeRepo = new();
        private readonly Mock<IAuthenticationFlowService> _flowService = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<IHttpService> _httpService = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<ICaptchaConfigurationRepository> _captchaRepo = new();
        private readonly Mock<IIdentityAccessManagementRepository> _iamRepo = new();
        private readonly Mock<ISecretService> _secrets = new(MockBehavior.Strict);
        private readonly IdpTokenExchangeClient _tokenExchange;

        private const string TenantId = "tenant-1";

        public IdpServiceTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: TenantId, roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: TenantId, impersonationSessionId: null, applicationDomain: "test"));

            _tokenExchange = new IdpTokenExchangeClient(_httpService.Object);
            _authRepo.Setup(r => r.GetOidcUiTemplateAsync()).ReturnsAsync((OidcUiTemplate?)null);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private IdpService Create(string? iamBaseUrl = null) =>
            new(_authRepo.Object, _authCodeRepo.Object, _flowService.Object, _cache.Object,
                _tokenExchange, _tenants.Object, _captchaRepo.Object, _iamRepo.Object,
                NullLogger<IdpService>.Instance, TestDoubles.IdentityProviderSecretTestDoubles.Resolver(_secrets),
                TestSupport.IamBaseUrlConfiguration.With(iamBaseUrl));

        private static object? Prop(object? value, string name) =>
            value?.GetType().GetProperty(name)?.GetValue(value);

        private static IdentityProvider ActiveProvider() => new()
        {
            Provider = "google",
            ProviderType = "oidc",
            IsActive = true,
            ClientId = "client-1",
            ClientSecret = "secret-1",
            TokenEndpointAuthMethod = "client_secret_post",
            AuthorizationUrl = "https://idp.example.com/authorize",
            TokenUrl = "https://idp.example.com/token",
            RedirectUris = new List<string> { "https://app.example.com/callback" },
            RequirePkce = false,
            Scope = "openid profile email",
            ResponseType = "code"
        };

        private static Tenant BuildTenant(List<Applications> applications) => new()
        {
            TenantId = TenantId,
            DbConnectionString = "",
            Applications = applications,
            JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = "", IssueDate = DateTime.UtcNow }
        };

        private void SetupHttpTokenResponse(OidcTokenEndpointResponse? response, string error = "")
        {
            _httpService.Setup(h => h.SendFormUrlEncoded<OidcTokenEndpointResponse>(
                    It.IsAny<HttpMethod>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(),
                    It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
                .ReturnsAsync((response!, error));
        }

        private void SetupFlowContext(string state, object? flowContext)
        {
            var json = flowContext == null ? null : JsonSerializer.Serialize(flowContext);
            _cache.Setup(c => c.GetStringValueAsync($"idp_flow:{state}")).ReturnsAsync(json!);
        }

        // ---------- SPEC16: structured passwordPolicy ----------

        [Theory]
        // No regex stored is the only case that publishes nothing: the client then falls back to
        // its own baseline rather than showing no requirements at all.
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task GetUiConfig_PublishesNothing_WhenNoRegexIsStored(string? regex)
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration
            {
                PasswordStrengthCheckerRegex = regex!
            });

            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            var response = (OidcUiConfigResponse)result.Value!;

            response.PasswordPolicy.Should().BeNull();
        }

        [Fact]
        public async Task GetUiConfig_PublishesPolicyDerivedFromTheRegex_WhenEnabled()
        {
            // H1/H2: the rule is read out of the tenant's regex as plain flags, and the pattern
            // itself never leaks into the response.
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration
            {
                PasswordStrengthCheckerRegex = @"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d)(?=.*[\W_])[A-Za-z\d\W_]{5,30}$",
                PasswordStrengthCheckerMessage = "At least 5 characters including one number."
            });

            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            var response = (OidcUiConfigResponse)result.Value!;

            response.PasswordPolicy.Should().NotBeNull();
            response.PasswordPolicy!.MinLength.Should().Be(5);
            response.PasswordPolicy.MaxLength.Should().Be(30);
            response.PasswordPolicy.RequireUppercase.Should().BeTrue();
            response.PasswordPolicy.RequireLowercase.Should().BeTrue();
            response.PasswordPolicy.RequireNumbers.Should().BeTrue();
            response.PasswordPolicy.RequireSpecialChars.Should().BeTrue();

            response.PasswordPolicy.RequiresServerCheck.Should().BeFalse("the flags say the whole rule");

            var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            json.ToLowerInvariant().Should().NotContain("regex");
            json.Should().NotContain("(?=");
        }

        [Fact]
        public async Task GetUiConfig_PublishesOnlyTheClassesTheRegexActuallyAsserts()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration
            {
                PasswordStrengthCheckerRegex = @"^(?=.*[A-Z])(?=.*\d).{10,64}$"
            });

            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            var response = (OidcUiConfigResponse)result.Value!;

            response.PasswordPolicy!.MinLength.Should().Be(10);
            response.PasswordPolicy.MaxLength.Should().Be(64);
            response.PasswordPolicy.RequireUppercase.Should().BeTrue();
            response.PasswordPolicy.RequireNumbers.Should().BeTrue();
            response.PasswordPolicy.RequireLowercase.Should().BeFalse();
            response.PasswordPolicy.RequireSpecialChars.Should().BeFalse();
        }

        [Fact]
        public async Task GetUiConfig_AsksForAServerCheck_WhenTheFlagsCannotSayTheRule()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration
            {
                PasswordStrengthCheckerRegex = @"^(?=.*[a-zA-Z])(?!.*password).{8,30}$",
                PasswordStrengthCheckerMessage = "Ask IT if unsure."
            });

            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            var response = (OidcUiConfigResponse)result.Value!;

            response.PasswordPolicy!.RequiresServerCheck.Should().BeTrue();
            response.PasswordPolicy.MinLength.Should().Be(8);
            response.PasswordPolicy.MaxLength.Should().Be(30);
            response.PasswordPolicy.RequireUppercase.Should().BeFalse();

            // The config endpoint is anonymous: the rule itself must never reach it.
            var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            json.Should().NotContain("(?=");
            json.Should().NotContain("password)");
        }

        [Fact]
        public async Task GetUiConfig_AsksForAServerCheck_ForAPatternNoBrowserCouldRun()
        {
            // Catastrophically slow: never handed to a browser, but still enforced on submit.
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration
            { PasswordStrengthCheckerRegex = "^(a+)+$"
            });

            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            var response = (OidcUiConfigResponse)result.Value!;

            response.PasswordPolicy.Should().NotBeNull();
            response.PasswordPolicy!.RequiresServerCheck.Should().BeTrue();
        }

        // ---------- POST /api/idp/password-check ----------

        private static bool MeetsRequirements(IActionResult result) =>
            (bool)Prop(((OkObjectResult)result).Value, "meetsRequirements")!;

        [Theory]
        [InlineData("Sunflower7!", true)]
        [InlineData("Sunflower!", false)]   // no digit
        [InlineData("Sun7!", false)]        // too short
        public async Task CheckPassword_AnswersForARuleTheClientCannotEvaluate(string password, bool expected)
        {
            _iamRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                PasswordStrengthCheckerRegex = @"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d)(?=.*[\W_])[A-Za-z\d\W_]{8,30}$"
            });

            var result = await Create().CheckPasswordAsync(password);

            MeetsRequirements(result).Should().Be(expected);
        }

        [Fact]
        public async Task CheckPassword_RefusesAPasswordWithoutTheRequiredUppercaseLetter()
        {
            // The endpoint makes the same PasswordStrengthEvaluator call as the submit, which
            // matches the tenant's rule as written, so both refuse this password.
            _iamRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                PasswordStrengthCheckerRegex = @"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d)(?=.*[\W_])[A-Za-z\d\W_]{8,30}$"
            });

            MeetsRequirements(await Create().CheckPasswordAsync("sunflower7!")).Should().BeFalse();
        }

        [Fact]
        public async Task CheckPassword_AnswersWithNothingButTheVerdict()
        {
            // The whole point of the endpoint: it says pass or fail and discloses no rule.
            var pattern = @"^(?=.*[a-zA-Z])(?!.*acmecorp).{8,30}$";
            _iamRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                PasswordStrengthCheckerRegex = pattern
            });

            var result = (OkObjectResult)await Create().CheckPasswordAsync("letmein123");
            var json = JsonSerializer.Serialize(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            json.Should().Be("{\"meetsRequirements\":true}");
            json.Should().NotContain("acmecorp");
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        public async Task CheckPassword_TreatsNothingAsAFailureRatherThanThrowing(string? password)
        {
            _iamRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                PasswordStrengthCheckerRegex = @"^.{8,30}$"
            });

            MeetsRequirements(await Create().CheckPasswordAsync(password)).Should().BeFalse();
        }

        [Fact]
        public async Task CheckPassword_AllowsAnythingWhenNoTenantRuleIsConfigured()
        {
            // Matches enforcement: no rule stored means nothing to fail.
            _iamRepo.Setup(r => r.GetIamConfigurationAsync()).ReturnsAsync(new IamConfiguration
            {
                PasswordStrengthCheckerRegex = string.Empty
            });

            MeetsRequirements(await Create().CheckPasswordAsync("a")).Should().BeTrue();
        }

        [Theory]
        // No rule configured at all -- the only case that still publishes nothing.
        [InlineData("")]
        [InlineData(null)]
        public async Task GetUiConfig_PublishesNothing_WhenNoRuleIsConfigured(string? regex)
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration
            { PasswordStrengthCheckerRegex = regex!
            });

            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            var response = (OidcUiConfigResponse)result.Value!;

            response.PasswordPolicy.Should().BeNull();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("zzz-not-a-tenant")]
        public async Task GetUiConfig_NoTenantConfigurationReturnsFullShape(string? tenantId)
        {
            BlocksContext.SetContext(tenantId == null ? null : BlocksContext.Create(
                tenantId: tenantId, roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "test"));
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync((IdentityConfiguration)null!);
            var result = (OkObjectResult)await Create().GetUiConfigAsync();
            result.StatusCode.Should().Be(200);
            var response = (OidcUiConfigResponse)result.Value!;
            var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var document = JsonDocument.Parse(json);
            document.RootElement.GetProperty("passwordPolicy").ValueKind.Should().Be(JsonValueKind.Null);
            document.RootElement.GetProperty("captcha").ValueKind.Should().Be(JsonValueKind.Null);
            document.RootElement.GetProperty("template").ValueKind.Should().Be(JsonValueKind.Null);
            document.RootElement.GetProperty("collectPasswordOnActivation").GetBoolean().Should().BeTrue();
        }

        // ---------- GetUiConfigAsync ----------

        [Fact]
        public async Task GetUiConfigAsync_ReturnsNullCaptchaAndTemplate_WhenNeitherIsConfigured()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync((CaptchaConfiguration)null!);
            _authRepo.Setup(r => r.GetOidcUiTemplateAsync()).ReturnsAsync((OidcUiTemplate?)null);

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.Captcha.Should().BeNull();
            response.Template.Should().BeNull();
        }

        [Fact]
        public async Task GetUiConfigAsync_ReturnsNullCaptcha_WhenDisabled()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync())
                .ReturnsAsync(new CaptchaConfiguration { IsEnable = false, CaptchaKey = "k" });

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.Captcha.Should().BeNull();
        }

        [Fact]
        public async Task GetUiConfigAsync_ReturnsCaptcha_WhenEnabled()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync())
                .ReturnsAsync(new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key", Provider = "recaptcha", CaptchaGenerator = "gen" });

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.Captcha.Should().BeEquivalentTo(new OidcUiCaptchaResponse
            {
                Key = "site-key",
                Provider = "recaptcha",
                Generator = "gen"
            });
            response.Template.Should().BeNull();
        }

        [Fact]
        public async Task GetUiConfigAsync_ReturnsCollectPasswordOnActivationFalse_WhenOidcEnabledAndFlagOff()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync((CaptchaConfiguration)null!);
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync())
                .ReturnsAsync(new IdentityConfiguration { IsOidcEnabled = true, CollectPasswordOnActivation = false });

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.CollectPasswordOnActivation.Should().BeFalse();
        }

        [Fact]
        public async Task GetUiConfigAsync_ReturnsCollectPasswordOnActivationTrue_WhenOidcEnabledAndFlagOn()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync((CaptchaConfiguration)null!);
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync())
                .ReturnsAsync(new IdentityConfiguration { IsOidcEnabled = true, CollectPasswordOnActivation = true });

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.CollectPasswordOnActivation.Should().BeTrue();
        }

        [Fact]
        public async Task GetUiConfigAsync_IgnoresStoredFlag_WhenOidcDisabled()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync((CaptchaConfiguration)null!);
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync())
                .ReturnsAsync(new IdentityConfiguration { IsOidcEnabled = false, CollectPasswordOnActivation = false });

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.CollectPasswordOnActivation.Should().BeTrue();
        }

        [Fact]
        public async Task GetUiConfigAsync_DefaultsCollectPasswordOnActivationTrue_WhenNoConfigurationStored()
        {
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync((CaptchaConfiguration)null!);
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync((IdentityConfiguration)null!);

            var result = await Create().GetUiConfigAsync();

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = ok.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.CollectPasswordOnActivation.Should().BeTrue();
            response.PasswordPolicy.Should().BeNull();
        }

        [Fact]
        public async Task GetUiConfigAsync_ReturnsStoredTemplateWithoutModification()
        {
            var storedTemplate = new OidcUiTemplate
            {
                Branding = new OidcUiTemplateBranding { BrandName = "Acme Corp" },
                Theme = new OidcUiTemplateTheme { Primary = "#ff0000", Border = null },
                Pages = new OidcUiTemplatePages
                {
                    Login = new OidcUiLoginPage { Heading = "Welcome to Acme" }
                }
            };
            _authRepo.Setup(r => r.GetOidcUiTemplateAsync()).ReturnsAsync(storedTemplate);

            var result = await Create().GetUiConfigAsync();

            var response = ((OkObjectResult)result).Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.Template.Should().BeSameAs(storedTemplate);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GetUiConfigAsync_PublishesLayoutWithOneTemplateRead(bool showAnimationPanel)
        {
            var template = OidcUiTemplateTestData.ValidTemplate();
            template.Layout = new OidcUiTemplateLayout { ShowAnimationPanel = showAnimationPanel };
            _authRepo.Setup(r => r.GetOidcUiTemplateAsync()).ReturnsAsync(template);

            var result = (OkObjectResult)await Create().GetUiConfigAsync();

            var response = result.Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            response.Template!.Layout!.ShowAnimationPanel.Should().Be(showAnimationPanel);
            _authRepo.Verify(r => r.GetOidcUiTemplateAsync(), Times.Once);
        }

        [Fact]
        public async Task GetUiConfigAsync_PropagatesTemplateLookupFailure()
        {
            _authRepo.Setup(r => r.GetOidcUiTemplateAsync())
                .ThrowsAsync(new InvalidOperationException("store unavailable"));

            var action = () => Create().GetUiConfigAsync();

            await action.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("store unavailable");
        }

        [Fact]
        public async Task GetUiConfigAsync_PreservesCaptchaJsonContract()
        {
            var configuration = new CaptchaConfiguration
            {
                IsEnable = true,
                CaptchaKey = "site-key",
                Provider = "recaptcha",
                CaptchaGenerator = "gen"
            };
            _captchaRepo.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync(configuration);

            var result = await Create().GetUiConfigAsync();

            var response = ((OkObjectResult)result).Value.Should().BeOfType<OidcUiConfigResponse>().Subject;
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var actualCaptcha = JsonSerializer.Serialize(response.Captcha, options);
            var previousCaptcha = JsonSerializer.Serialize(new
            {
                Key = configuration.CaptchaKey,
                Provider = configuration.Provider,
                Generator = configuration.CaptchaGenerator
            }, options);
            actualCaptcha.Should().Be(previousCaptcha);
        }

        // ---------- StartAuthenticationFlowAsync ----------

        [Fact]
        public async Task StartAuthenticationFlow_ReturnsInvalidClient_WhenProviderNull()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>()))
                .ReturnsAsync((IdentityProvider)null!);

            var result = await Create().StartAuthenticationFlowAsync("client-1", "https://app.example.com/callback", null);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
        }

        [Fact]
        public async Task StartAuthenticationFlow_ReturnsInvalidClient_WhenProviderInactive()
        {
            var provider = ActiveProvider();
            provider.IsActive = false;
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(provider);

            var result = await Create().StartAuthenticationFlowAsync("client-1", "https://app.example.com/callback", null);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_client");
        }

        [Fact]
        public async Task StartAuthenticationFlow_ReturnsInvalidRequest_WhenRedirectUriBlank()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());

            var result = await Create().StartAuthenticationFlowAsync("client-1", "  ", null);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
        }

        [Fact]
        public async Task StartAuthenticationFlow_ReturnsInvalidRedirectUri_WhenNotRegistered()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());

            var result = await Create().StartAuthenticationFlowAsync("client-1", "https://evil.example.com/callback", null);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_redirect_uri");
        }

        [Fact]
        public async Task StartAuthenticationFlow_ReturnsAuthorizeUrl_AndCachesFlow_OnSuccess()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().StartAuthenticationFlowAsync("client-1", "https://app.example.com/callback", "next");

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var redirect = Prop(ok.Value, "redirect_uri") as string;
            redirect.Should().StartWith("https://idp.example.com/authorize");
            redirect.Should().Contain("client_id=client-1").And.Contain("state=");
            _cache.Verify(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("idp_flow:")), It.IsAny<string>(), It.IsAny<long>()), Times.Once);
        }

        [Fact]
        public async Task StartAuthenticationFlow_IncludesPkce_WhenRequired()
        {
            var provider = ActiveProvider();
            provider.RequirePkce = true;
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(provider);
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().StartAuthenticationFlowAsync("client-1", "https://app.example.com/callback", null);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            (Prop(ok.Value, "redirect_uri") as string).Should().Contain("code_challenge=").And.Contain("code_challenge_method=S256");
        }

        // ---------- StartAuthenticationFlowAsync: flow=signup ----------

        private static HttpRequest IamRequest()
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("iam.example.com");
            return context.Request;
        }

        private void SignupEnabled(bool email = true, bool sso = false)
        {
            _iamRepo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration
            {
                IsEmailPasswordSignUpEnabled = email,
                IsSSoSignUpEnabled = sso
            });
        }

        [Theory]
        [InlineData("signup")]
        [InlineData("SIGNUP")]
        public async Task StartAuthenticationFlow_ReturnsSignupUrl_WhenFlowIsSignup(string flow)
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            SignupEnabled();

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, flow, IamRequest());

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            var redirect = Prop(ok.Value, "redirect_uri") as string;
            redirect.Should().StartWith($"https://iam.example.com/oidc/signup/{TenantId}");
            Prop(ok.Value, "flow").Should().Be("signup");
        }

        [Theory]
        [InlineData("https://iam.example.com", "http", "iam.example.com", "https://iam.example.com")] // behind the ingress
        [InlineData("https://iam.example.com/", "https", "attacker.example", "https://iam.example.com")] // forged Host
        [InlineData(null, "http", "localhost:5000", "http://localhost:5000")] // local development
        public async Task StartAuthenticationFlow_SignupUrl_UsesTheConfiguredAddress_ElseTheRequests(
            string? configured, string scheme, string host, string expectedBase)
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            SignupEnabled();
            var request = IamRequest();
            request.Scheme = scheme;
            request.Host = new HostString(host);

            var result = await Create(configured).StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", request);

            var redirect = Prop(result.Should().BeOfType<OkObjectResult>().Subject.Value, "redirect_uri") as string;
            redirect.Should().StartWith($"{expectedBase}/oidc/signup/{TenantId}?clientId=client-1&");
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupUrl_CarriesTheSpellingsTheSpaReads()
        {
            // extractOIDCParams reads redirect_uri in snake case only, and the activation-email
            // builder emits the same clientId + redirect_uri pair. Diverging here fails silently.
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            SignupEnabled();

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", IamRequest());

            var redirect = Prop((result as OkObjectResult)!.Value, "redirect_uri") as string;
            redirect.Should().Contain("clientId=client-1");
            redirect.Should().Contain($"redirect_uri={Uri.EscapeDataString("https://app.example.com/callback")}");
            redirect.Should().Contain($"tenant_id={TenantId}");
            redirect.Should().Contain("scope=").And.Contain("state=").And.Contain("nonce=");
            redirect.Should().NotContain("redirectUri=");
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupCachesTheFlowContext()
        {
            // The signup page links back to /oidc/login, which replays this state. Without a
            // cached context the user would sign in successfully and then be turned away at
            // /api/idp/callback with invalid_state.
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
            SignupEnabled();

            await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", IamRequest());

            _cache.Verify(c => c.AddStringValueAsync(
                It.Is<string>(k => k.StartsWith("idp_flow:")), It.IsAny<string>(), It.IsAny<long>()), Times.Once);
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupCachesTheSameStateItReturns()
        {
            // The state in the URL and the state in the cache key have to be the same value,
            // or the round trip through /oidc/login cannot resolve.
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            string? cacheKey = null;
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((k, _, _) => cacheKey = k)
                .ReturnsAsync(true);
            SignupEnabled();

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", IamRequest());

            var redirect = Prop((result as OkObjectResult)!.Value, "redirect_uri") as string;
            var state = cacheKey!.Replace("idp_flow:", string.Empty);
            redirect.Should().Contain($"state={Uri.EscapeDataString(state)}");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("login")]
        public async Task StartAuthenticationFlow_KeepsLoginBehaviour_WhenFlowIsNotSignup(string? flow)
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", "next", flow, IamRequest());

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            (Prop(ok.Value, "redirect_uri") as string).Should().StartWith("https://idp.example.com/authorize");
            _cache.Verify(c => c.AddStringValueAsync(It.Is<string>(k => k.StartsWith("idp_flow:")), It.IsAny<string>(), It.IsAny<long>()), Times.Once);
        }

        [Theory]
        [InlineData("signup")]
        [InlineData(null)]
        public async Task StartAuthenticationFlow_ValidatesClientOnBothFlows(string? flow)
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>()))
                .ReturnsAsync((IdentityProvider)null!);
            SignupEnabled();

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, flow, IamRequest());

            Prop(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value, "error").Should().Be("invalid_client");
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupRejectsUnregisteredRedirectUri()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            SignupEnabled();

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://evil.example.com/callback", null, "signup", IamRequest());

            Prop(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value, "error").Should().Be("invalid_redirect_uri");
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupDisabled_WhenTenantHasNoSignupMethod()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            SignupEnabled(email: false, sso: false);

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", IamRequest());

            Prop(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value, "error").Should().Be("signup_disabled");
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupDisabled_WhenSsoOnlyAndNoProviderConfigured()
        {
            // The tenant flag alone is not enough: SSO-only signup with no social provider
            // renders an empty card, and the caller cannot see that from outside.
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            _authRepo.Setup(r => r.GetIdentityProvidersAsync()).ReturnsAsync(new List<IdentityProvider>());
            SignupEnabled(email: false, sso: true);

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", IamRequest());

            Prop(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value, "error").Should().Be("signup_disabled");
        }

        [Fact]
        public async Task StartAuthenticationFlow_SignupAllowed_WhenSsoOnlyWithAnActiveSocialProvider()
        {
            var social = ActiveProvider();
            social.ProviderType = "social";
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>())).ReturnsAsync(ActiveProvider());
            _authRepo.Setup(r => r.GetIdentityProvidersAsync()).ReturnsAsync(new List<IdentityProvider> { social });
            SignupEnabled(email: false, sso: true);

            var result = await Create().StartAuthenticationFlowAsync(
                "client-1", "https://app.example.com/callback", null, "signup", IamRequest());

            result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task StartAuthenticationFlow_Returns500_OnException()
        {
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync(It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("boom"));

            var result = await Create().StartAuthenticationFlowAsync("client-1", "https://app.example.com/callback", null);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(500);
            Prop(obj.Value, "error").Should().Be("server_error");
        }

        // ---------- HandleCallbackAsync : validation ----------

        private static (HttpRequest req, HttpResponse res) HttpPair()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("idp.example.com");
            return (ctx.Request, ctx.Response);
        }

        [Fact]
        public async Task HandleCallback_ReturnsProviderError_WhenErrorPresent()
        {
            var (req, res) = HttpPair();

            var result = await Create().HandleCallbackAsync(null, "st", "access_denied", "user said no", req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("access_denied");
            Prop(bad.Value, "error_description").Should().Be("user said no");
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidRequest_WhenCodeMissing()
        {
            var (req, res) = HttpPair();

            var result = await Create().HandleCallbackAsync(null, "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidRequest_WhenStateMissing()
        {
            var (req, res) = HttpPair();

            var result = await Create().HandleCallbackAsync("code-1", "  ", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_request");
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidState_WhenFlowContextMissing()
        {
            var (req, res) = HttpPair();
            SetupFlowContext("st", null);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_state");
        }

        [Fact]
        public async Task HandleCallback_ReturnsServerError_WhenFlowContextDeserializesNull()
        {
            var (req, res) = HttpPair();
            _cache.Setup(c => c.GetStringValueAsync("idp_flow:st")).ReturnsAsync("null");

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("server_error");
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidProvider_WhenProviderMissingInContext()
        {
            var (req, res) = HttpPair();
            SetupFlowContext("st", new { tenantId = TenantId, redirectUri = "https://app.example.com/callback" });

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_provider");
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidProvider_WhenProviderNotConfigured()
        {
            var (req, res) = HttpPair();
            SetupFlowContext("st", new { provider = "google", tenantId = TenantId, redirectUri = "https://app.example.com/callback" });
            _authRepo.Setup(r => r.GetIdentityProviderAsync("google")).ReturnsAsync((IdentityProvider)null!);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_provider");
        }

        // ---------- HandleCallbackAsync : token exchange ----------

        private void SetupValidCallbackPrerequisites()
        {
            SetupFlowContext("st", new { provider = "google", tenantId = TenantId, redirectUri = "https://app.example.com/callback", codeVerifier = (string?)null });
            _authRepo.Setup(r => r.GetIdentityProviderAsync("google")).ReturnsAsync(ActiveProvider());
        }

        // ---------- #649: OIDC federation client secret through Blocks Secrets ----------

        private Func<Dictionary<string, string>?> CaptureTokenForm()
        {
            Dictionary<string, string>? form = null;
            _httpService.Setup(h => h.SendFormUrlEncoded<OidcTokenEndpointResponse>(
                    It.IsAny<HttpMethod>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(),
                    It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
                .Callback<HttpMethod, Dictionary<string, string>, string, Dictionary<string, string>, CancellationToken, int?>((_, f, _, _, _, _) => form = f)
                .ReturnsAsync(((OidcTokenEndpointResponse)null!, "stop"));
            return () => form;
        }

        [Fact]
        public async Task HandleCallback_FindsTheEntryByTheFlowsClientId_NotByItsSharedName()
        {
            // Two entries are named "google"; the code is exchanged with the one the flow started with.
            var (req, res) = HttpPair();
            SetupFlowContext("st", new { provider = "google", clientId = "client-2", tenantId = TenantId, redirectUri = "https://app.example.com/callback", codeVerifier = (string?)null });
            _authRepo.Setup(r => r.GetIdentityProviderAsync("google")).ReturnsAsync(ActiveProvider());
            var second = ActiveProvider();
            second.ClientId = "client-2";
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync("client-2")).ReturnsAsync(second);
            var form = CaptureTokenForm();

            await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            form()!["client_id"].Should().Be("client-2");
            _authRepo.Verify(r => r.GetIdentityProviderAsync(It.IsAny<string>()), Times.Never);
        }

        private void SetupReferencedProvider()
        {
            SetupFlowContext("st", new { provider = "google", tenantId = TenantId, redirectUri = "https://app.example.com/callback", codeVerifier = (string?)null });
            var provider = ActiveProvider();
            provider.ClientSecret = "stale-plaintext";
            provider.ClientSecretReference = "cs-ref";
            _authRepo.Setup(r => r.GetIdentityProviderAsync("google")).ReturnsAsync(provider);
        }

        [Fact]
        public async Task HandleCallback_ReferencedProvider_SendsTheResolvedSecret_WithOneRead()
        {
            // H5, C4, C13
            var (req, res) = HttpPair();
            SetupReferencedProvider();
            _secrets.Setup(s => s.GetValueAsync("cs-ref", It.IsAny<CancellationToken>())).ReturnsAsync("vault-s");
            var form = CaptureTokenForm();

            await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            form()!["client_secret"].Should().Be("vault-s");
            _secrets.Verify(s => s.GetValueAsync("cs-ref", It.IsAny<CancellationToken>()), Times.Once);
            _secrets.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task HandleCallback_LegacyProvider_SendsThePlaintext_WithNoSecretCall()
        {
            // H7, C13
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            var form = CaptureTokenForm();

            await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            form()!["client_secret"].Should().Be("secret-1");
            _secrets.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task HandleCallback_ReferencedSecretUnavailable_ReturnsInvalidGrant_WithoutCallingTheIdp()
        {
            // C2, C3, C4
            var (req, res) = HttpPair();
            SetupReferencedProvider();
            _secrets.Setup(s => s.GetValueAsync("cs-ref", It.IsAny<CancellationToken>())).ThrowsAsync(new SecretNotFoundException("cs-ref"));

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_grant");
            _httpService.VerifyNoOtherCalls();
            // Exactly one read: a failed read is not retried.
            _secrets.Verify(s => s.GetValueAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            _secrets.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidGrant_WhenTokenExchangeErrors()
        {
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(null, "invalid_client");

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_grant");
        }

        [Fact]
        public async Task HandleCallback_ReturnsInvalidGrant_WhenAccessTokenEmpty()
        {
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(new OidcTokenEndpointResponse { AccessToken = "" });

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            Prop(bad.Value, "error").Should().Be("invalid_grant");
        }

        [Fact]
        public async Task HandleCallback_ReturnsImpersonated_WhenAuthCodeImpersonated()
        {
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(new OidcTokenEndpointResponse { AccessToken = "at", RefreshToken = "rt" });
            _authCodeRepo.Setup(c => c.GetByCodeAsync("code-1")).ReturnsAsync(new AuthorizationCodeModel
            {
                Impersonated = true,
                TargetedTenantId = "target-tenant",
                ImpersonatedUserId = "imp-user",
                OrganizationId = "org-1"
            });
            _flowService.Setup(f => f.ExecuteImpersonateAsync(It.IsAny<ImpersonateRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(new OkObjectResult("done"));
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            Prop(ok.Value, "Impersonated").Should().Be(true);
            _flowService.Verify(f => f.ExecuteImpersonateAsync(It.IsAny<ImpersonateRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()), Times.Once);
            _cache.Verify(c => c.RemoveKeyAsync("idp_flow:st"), Times.Once);
        }

        [Theory]
        [InlineData(StatusCodes.Status403Forbidden)]
        [InlineData(StatusCodes.Status400BadRequest)]
        [InlineData(StatusCodes.Status500InternalServerError)]
        public async Task HandleCallback_ImpersonationFails_SurfacesTheFailure(int statusCode)
        {
            // The result used to be awaited and then thrown away behind a flat { Impersonated = true },
            // so a callback that never entered the project still read as success to the caller.
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(new OidcTokenEndpointResponse { AccessToken = "at", RefreshToken = "rt" });
            _authCodeRepo.Setup(c => c.GetByCodeAsync("code-1")).ReturnsAsync(new AuthorizationCodeModel
            {
                Impersonated = true,
                TargetedTenantId = "target-tenant",
                ImpersonatedUserId = "imp-user",
                OrganizationId = "org-1"
            });
            _flowService.Setup(f => f.ExecuteImpersonateAsync(It.IsAny<ImpersonateRequest>(), It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(new ObjectResult(new { error = "forbidden" }) { StatusCode = statusCode });
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(statusCode);
        }

        [Fact]
        public async Task HandleCallback_UsedCodeMissing_KeyExpiredOrNotAnIamCode_ReturnsTodays500Body()
        {
            // iam SPEC2 C10: the code store returns nothing (Redis key gone, no old Mongo row); the
            // callback keeps today's path: exception -> catch -> the same 500 body.
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(new OidcTokenEndpointResponse { AccessToken = "at", RefreshToken = "rt" });
            _authCodeRepo.Setup(c => c.GetByCodeAsync("code-1")).ReturnsAsync((AuthorizationCodeModel)null!);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(500);
            Prop(obj.Value, "error").Should().Be("server_error");
            Prop(obj.Value, "error_description").Should().Be("Authentication failed");
        }

        [Fact]
        public async Task HandleCallback_ReturnsTokens_OnHappyPath_WhenDomainNotResolved()
        {
            var (req, res) = HttpPair();
            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(new OidcTokenEndpointResponse { AccessToken = "at", RefreshToken = "rt", IdToken = "id", TokenType = "Bearer", ExpiresIn = 3600, Scope = "openid" });
            _authCodeRepo.Setup(c => c.GetByCodeAsync("code-1")).ReturnsAsync(new AuthorizationCodeModel { Impersonated = false });
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _tenants.Setup(t => t.GetTenantByID(It.IsAny<string>())).Returns(BuildTenant(new List<Applications>()));
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            Prop(ok.Value, "access_token").Should().Be("at");
            Prop(ok.Value, "refresh_token").Should().Be("rt");
            Prop(ok.Value, "id_token").Should().Be("id");
            _cache.Verify(c => c.RemoveKeyAsync("idp_flow:st"), Times.Once);
        }

        [Fact]
        public async Task SignIn_PublicClientProviderWithoutASecret_InitiateThenCallback_ReturnsTokens()
        {
            // #752: what `blocks new web` creates. The proof is the PKCE verifier; no secret exists.
            var provider = ActiveProvider();
            provider.ProviderType = Iam.DomainService.Utilities.IdpConstants.BlocksOidcProviderType;
            provider.ClientSecret = null!;
            provider.ClientSecretReference = null;
            provider.TokenEndpointAuthMethod = "none";
            provider.RequirePkce = true;
            _authRepo.Setup(r => r.GetIdentityProviderByClientIdAsync("client-1")).ReturnsAsync(provider);
            var cached = new Dictionary<string, string>();
            _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>()))
                .Callback<string, string, long>((key, value, _) => cached[key] = value)
                .ReturnsAsync(true);
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ReturnsAsync((string key) => cached.GetValueOrDefault(key)!);
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);
            Dictionary<string, string>? form = null;
            _httpService.Setup(h => h.SendFormUrlEncoded<OidcTokenEndpointResponse>(
                    It.IsAny<HttpMethod>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(),
                    It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
                .Callback<HttpMethod, Dictionary<string, string>, string, Dictionary<string, string>, CancellationToken, int?>((_, f, _, _, _, _) => form = f)
                .ReturnsAsync((new OidcTokenEndpointResponse { AccessToken = "at", RefreshToken = "rt", IdToken = "id", TokenType = "Bearer", ExpiresIn = 3600 }, ""));
            _authCodeRepo.Setup(c => c.GetByCodeAsync("code-1")).ReturnsAsync(new AuthorizationCodeModel { Impersonated = false });
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _tenants.Setup(t => t.GetTenantByID(It.IsAny<string>())).Returns(BuildTenant(new List<Applications>()));

            var started = (OkObjectResult)await Create().StartAuthenticationFlowAsync("client-1", "https://app.example.com/callback", null);
            var authorize = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri((string)Prop(started.Value, "redirect_uri")!).Query);
            var (req, res) = HttpPair();
            var result = await Create().HandleCallbackAsync("code-1", authorize["state"]!, null, null, req, res);

            Prop(result.Should().BeOfType<OkObjectResult>().Subject.Value, "access_token").Should().Be("at");
            form!["client_id"].Should().Be("client-1");
            form["client_secret"].Should().BeEmpty();
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(form["code_verifier"])))
                .Should().Be(authorize["code_challenge"].ToString());
            _secrets.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task HandleCallback_ReturnsIdTokenOnly_WhenDomainResolved()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("app.example.com");
            ctx.Request.Headers["Origin"] = "https://app.example.com";
            var req = ctx.Request;
            var res = ctx.Response;

            SetupValidCallbackPrerequisites();
            SetupHttpTokenResponse(new OidcTokenEndpointResponse { AccessToken = "at", RefreshToken = "rt", IdToken = "id", TokenType = "Bearer", ExpiresIn = 3600, Scope = "openid" });
            _authCodeRepo.Setup(c => c.GetByCodeAsync("code-1")).ReturnsAsync(new AuthorizationCodeModel { Impersonated = false });
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _tenants.Setup(t => t.GetTenantByID(It.IsAny<string>())).Returns(BuildTenant(new List<Applications>
            {
                new() { Domain = "app.example.com", CookieDomain = "example.com" }
            }));
            _cache.Setup(c => c.RemoveKeyAsync(It.IsAny<string>())).ReturnsAsync(true);

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            Prop(ok.Value, "id_token").Should().Be("id");
            Prop(ok.Value, "access_token").Should().BeNull();
        }

        [Fact]
        public async Task HandleCallback_Returns500_OnUnexpectedException()
        {
            var (req, res) = HttpPair();
            _cache.Setup(c => c.GetStringValueAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("cache down"));

            var result = await Create().HandleCallbackAsync("code-1", "st", null, null, req, res);

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(500);
            Prop(obj.Value, "error").Should().Be("server_error");
        }
    
        // ================= #782: GET /api/idp/return-target (H6, H7, C8-C11) =================

        private const string Registered = "https://app.example.com/callback";

        private void PortalWeb(bool isActive = true) =>
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync("portal-web")).ReturnsAsync(new OidcClientRegistration
            {
                ClientId = "portal-web",
                IsActive = isActive,
                RedirectUris = [Registered, "com.example.app://callback"]
            });

        private static ReturnTargetResponse Body(IActionResult result) =>
            (ReturnTargetResponse)result.Should().BeOfType<OkObjectResult>().Subject.Value!;

        [Fact]
        public async Task ReturnTarget_RegisteredWebAddress_AnswersTheEntryAndItsOrigin()
        {
            PortalWeb();

            var body = Body(await Create().GetReturnTargetAsync("portal-web", Registered));

            body.RedirectUri.Should().Be(Registered);
            body.ApplicationOrigin.Should().Be("https://app.example.com");
            JsonSerializer.Serialize(body).Should().Be("{\"redirectUri\":\"https://app.example.com/callback\",\"applicationOrigin\":\"https://app.example.com\"}");
            _authRepo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Once);
        }

        // Spec §7 example 8.
        [Theory]
        [InlineData("https://app.example.com/other", null, "https://app.example.com")]
        [InlineData("HTTPS://APP.EXAMPLE.COM/callback", null, "https://app.example.com")]
        [InlineData("com.example.app://callback", "com.example.app://callback", null)]
        [InlineData("https://elsewhere.example.net/cb", null, null)]
        [InlineData("https://app.example.com.elsewhere.example.net/cb", null, null)]
        [InlineData("https://x@app.example.com/callback", null, null)]
        [InlineData("https://app.example.com:8443/callback", null, null)]
        [InlineData("http://app.example.com/callback", null, null)]
        [InlineData("https://app.example.com:443/x", null, "https://app.example.com")]
        public async Task ReturnTarget_Example8(string requested, string? redirectUri, string? origin)
        {
            PortalWeb();

            var body = Body(await Create().GetReturnTargetAsync("portal-web", requested));

            body.RedirectUri.Should().Be(redirectUri);
            body.ApplicationOrigin.Should().Be(origin);
            if (redirectUri == null)
            {
                // C11: a requested value is never echoed unless it is a registered entry.
                body.ApplicationOrigin.Should().NotBe(requested);
                JsonSerializer.Serialize(body, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
                    .Should().NotContain(requested);
            }
        }

        [Fact]
        public async Task ReturnTarget_UnknownAndInactiveClients_AnswerLikeAnUnregisteredAddress()
        {
            PortalWeb(isActive: false);
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync("nobody")).ReturnsAsync((OidcClientRegistration)null!);
            var service = Create();

            var unknown = JsonSerializer.Serialize(Body(await service.GetReturnTargetAsync("nobody", Registered)));
            var inactive = JsonSerializer.Serialize(Body(await service.GetReturnTargetAsync("portal-web", Registered)));

            unknown.Should().Be("{\"redirectUri\":null,\"applicationOrigin\":null}");
            inactive.Should().Be(unknown);
        }

        [Theory]
        [InlineData(null, Registered)]
        [InlineData("", Registered)]
        [InlineData("  ", Registered)]
        [InlineData("portal-web", null)]
        [InlineData("portal-web", "")]
        [InlineData("portal-web", " ")]
        public async Task ReturnTarget_MissingInput_AnswersNulls_WithoutARead(string? clientId, string? redirectUri)
        {
            var body = Body(await Create().GetReturnTargetAsync(clientId, redirectUri));

            body.RedirectUri.Should().BeNull();
            body.ApplicationOrigin.Should().BeNull();
            _authRepo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ReturnTarget_OversizeInput_AnswersNulls_WithoutARead()
        {
            var service = Create();

            Body(await service.GetReturnTargetAsync(new string('c', 201), Registered)).ApplicationOrigin.Should().BeNull();
            Body(await service.GetReturnTargetAsync("portal-web", Registered + "?" + new string('x', 2048))).ApplicationOrigin.Should().BeNull();
            _authRepo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ReturnTarget_AtTheLengthLimits_StillReads()
        {
            var clientId = new string('c', 200);
            var address = "https://app.example.com/" + new string('p', 2048 - "https://app.example.com/".Length);
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(clientId)).ReturnsAsync(new OidcClientRegistration
            {
                ClientId = clientId,
                IsActive = true,
                RedirectUris = [address]
            });

            var body = Body(await Create().GetReturnTargetAsync(clientId, address));

            body.RedirectUri.Should().Be(address);
            _authRepo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task ReturnTarget_RepositoryFailure_IsLeftToThePipeline()
        {
            _authRepo.Setup(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("db"));

            var act = () => Create().GetReturnTargetAsync("portal-web", Registered);

            await act.Should().ThrowAsync<InvalidOperationException>();
        }
    }
}
