using Authentication.DomainService.Authentication;
using Authentication.DomainService.OAuth;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.TestDoubles;

namespace XUnitTest.Auth
{
    /// <summary>
    /// SPEC36 C3/C4/H5: the captcha gate runs on every attempt when the tenant's captcha is enforced; an
    /// enabled but unusable configuration is not enforced and logs a throttled error; no provider call when
    /// it is not enforced.
    /// </summary>
    public sealed class OidcCaptchaEvaluatorTests : IDisposable
    {
        private readonly Mock<ICaptchaService> _service = new();
        private readonly Mock<ICaptchaConfigurationService> _configs = new();
        private readonly CapturingLogger<CaptchaEvaluator> _log = new();
        private readonly MutableTime _time = new();

        public OidcCaptchaEvaluatorTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-T", roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "tenant-T", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private sealed class MutableTime : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private CaptchaEvaluator Inner() => new(_service.Object, _configs.Object, _log, _time);

        private OidcCaptchaEvaluator Gate() => new(Inner());

        private void Config(CaptchaConfiguration? configuration) =>
            _configs.Setup(c => c.GetCaptchaConfigurationAsync()).ReturnsAsync(configuration);

        private void Provider(bool verified) =>
            _service.Setup(s => s.VerifyCaptchaAsync(It.IsAny<VerifyCaptchaRequest>()))
                .ReturnsAsync(new VerifyCaptchaRequestResponse { Verified = verified });

        private static CaptchaConfiguration Usable(string provider = "recaptcha") =>
            new() { IsEnable = true, Provider = provider, CaptchaKey = "site-key", CaptchaSecret = "secret-value" };

        [Theory]
        [InlineData("recaptcha")]
        [InlineData("hCaptcha")]
        [InlineData("RECAPTCHA")]
        public async Task Enforced_MissingCode_RequiresCaptcha_OnEveryAttempt(string provider)
        {
            Config(Usable(provider));

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var result = await Gate().EvaluateAsync(null);
                result.Required.Should().BeTrue();
                result.Outcome.Should().Be(OidcCaptchaEvaluator.CaptchaOutcome.Missing);
                result.Error.Should().Be(OAuthError.CaptchaEnabled);
                result.ErrorDescription.Should().Be("Captcha verification is required");
                result.SiteKey.Should().Be("site-key");
            }

            _service.Verify(s => s.VerifyCaptchaAsync(It.IsAny<VerifyCaptchaRequest>()), Times.Never);
        }

        [Fact]
        public async Task Enforced_RejectedCode_IsInvalid_AndWarnsWithoutTheCode()
        {
            Config(Usable());
            Provider(verified: false);

            var result = await Gate().EvaluateAsync("the-secret-code");

            result.Required.Should().BeTrue();
            result.Outcome.Should().Be(OidcCaptchaEvaluator.CaptchaOutcome.Invalid);
            result.Error.Should().Be(OAuthError.CaptchaInvalid);
            result.ErrorDescription.Should().Be("Captcha answer is invalid. Please try again.");
            var warning = _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
            warning.AllText.Should().Contain("tenant-T").And.NotContain("the-secret-code");
        }

        [Fact]
        public async Task Enforced_VerifiedCode_Passes()
        {
            Config(Usable("hcaptcha"));
            Provider(verified: true);

            var result = await Gate().EvaluateAsync("good");

            result.Required.Should().BeFalse();
            _service.Verify(s => s.VerifyCaptchaAsync(It.Is<VerifyCaptchaRequest>(r => r.VerificationCode == "good" && r.ConfigurationName == "hcaptcha")), Times.Once);
        }

        [Fact]
        public async Task SecretIdAlone_IsEnoughToEnforce()
        {
            Config(new CaptchaConfiguration { IsEnable = true, Provider = "recaptcha", CaptchaKey = "k", SecretId = "sid" });

            (await Gate().EvaluateAsync(null)).Required.Should().BeTrue();
        }

        [Fact]
        public async Task NoConfiguration_OrDisabled_Passes_AndIgnoresTheCode_WithoutAProviderCall()
        {
            Config(null);
            (await Gate().EvaluateAsync("any")).Required.Should().BeFalse();

            var disabled = Usable();
            disabled.IsEnable = false;
            Config(disabled);
            (await Gate().EvaluateAsync("any")).Required.Should().BeFalse();

            _service.Verify(s => s.VerifyCaptchaAsync(It.IsAny<VerifyCaptchaRequest>()), Times.Never);
            _log.Entries.Should().BeEmpty();
        }

        public static TheoryData<CaptchaConfiguration, string> Unusable => new()
        {
            { new CaptchaConfiguration { IsEnable = true, Provider = "bcaptcha", CaptchaKey = "k", CaptchaSecret = "s" }, "provider" },
            { new CaptchaConfiguration { IsEnable = true, Provider = "", CaptchaKey = "k", CaptchaSecret = "s" }, "provider" },
            { new CaptchaConfiguration { IsEnable = true, Provider = "recaptcha", CaptchaKey = " ", CaptchaSecret = "s" }, "site key" },
            { new CaptchaConfiguration { IsEnable = true, Provider = "hcaptcha", CaptchaKey = "k", CaptchaSecret = "", SecretId = null }, "secret" },
        };

        [Theory]
        [MemberData(nameof(Unusable))]
        public async Task EnabledButUnusable_IsNotEnforced_AndLogsAnErrorNamingTenantProviderAndField(CaptchaConfiguration configuration, string missing)
        {
            Config(configuration);

            var result = await Gate().EvaluateAsync("code");

            result.Required.Should().BeFalse();
            _service.Verify(s => s.VerifyCaptchaAsync(It.IsAny<VerifyCaptchaRequest>()), Times.Never);
            var error = _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Subject;
            error.State["TenantId"].Should().Be("tenant-T");
            error.State["Provider"].Should().Be(configuration.Provider);
            error.State["Missing"].Should().Be(missing);
            error.AllText.Should().NotContain("code\n").And.NotContain("=s\n");
        }

        [Fact]
        public async Task UnusableConfigurationError_IsLoggedAtMostOnceAMinutePerTenant()
        {
            Config(new CaptchaConfiguration { IsEnable = true, Provider = "bcaptcha", CaptchaKey = "k", CaptchaSecret = "s" });
            var inner = Inner();

            await inner.GetEnforcedConfigurationAsync();
            _time.Now = _time.Now.AddSeconds(59);
            await inner.GetEnforcedConfigurationAsync();
            _log.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1);

            _time.Now = _time.Now.AddSeconds(2);
            await inner.GetEnforcedConfigurationAsync();
            _log.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(2);
        }

        [Fact]
        public void BuildResult_IsTodaysBody()
        {
            var result = OidcCaptchaEvaluator.BuildResult(OidcCaptchaEvaluator.OidcCaptchaEvaluation.Require(
                OAuthError.CaptchaEnabled, "Captcha verification is required", "site-key", OidcCaptchaEvaluator.CaptchaOutcome.Missing));

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Be(
                "{\"error\":\"captcha_enabled\",\"error_description\":\"Captcha verification is required\",\"captcha_required\":true,\"captcha_site_key\":\"site-key\"}");
        }
    }
}
