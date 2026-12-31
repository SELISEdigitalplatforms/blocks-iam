using System.Net;
using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using XUnitTest.TestDoubles;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>
/// Spec #822 §6-§9: <c>POST auth/otp/start</c>, <c>resend</c> and <c>verify</c> with the real Redis challenge store
/// and limiter (local throwaway test Redis) and fakes for the policy, captcha, mail and account decision.
/// A "browser" is a cookie jar: the Set-Cookie of one answer is sent back on the next request.
/// </summary>
public sealed class EmailOtpFlowServiceTests : IDisposable
{
    private static readonly string Salt = Guid.NewGuid().ToString("n");
    private const string Email = "new@example.com";

    private readonly RealRedis _redis = new();
    private readonly string _tenant;
    private readonly Mock<IEmailOtpPolicy> _policy = new();
    private readonly Mock<ICaptchaEvaluator> _captcha = new();
    private readonly Mock<IEmailOtpSignIn> _signIn = new();
    private readonly Mock<IEmailOtpTokenIssuer> _tokens = new();
    private readonly Mock<IEmailOtpAudit> _audit = new();
    private readonly Mock<IEmailOtpMailer> _mailer = new();
    private readonly CapturingLogger<EmailOtpFlowService> _logger = new();
    private readonly List<(string Email, string Code, string Language)> _mails = new();
    private readonly Dictionary<string, string?> _settings = new();
    private IamTenantConfiguration _configuration = new() { IsEmailOtpSignUpEnabled = true, IsEmailOtpSignInEnabled = true };

    public EmailOtpFlowServiceTests()
    {
        _tenant = _redis.NewTenant();
        SetTenant(_tenant);

        _policy.Setup(p => p.OpenAsync()).ReturnsAsync(() => new EmailOtpGate(new EmailOtpTenant
        {
            TenantId = _tenant,
            TenantSalt = Salt,
            Configuration = _configuration
        }, null));
        _captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync((CaptchaConfiguration?)null);
        _signIn.Setup(s => s.PlanMailAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>()))
            .ReturnsAsync(new EmailOtpMailPlan(true, null, "en-US"));
        _signIn.Setup(s => s.CompleteAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()))
            .ReturnsAsync(new OkObjectResult("signed-in"));
        _tokens.Setup(t => t.GetConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
        _tokens.Setup(t => t.CompleteMfaAsync(It.IsAny<VerifyEmailOtpRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()))
            .ReturnsAsync(new OkObjectResult("mfa-done"));
        _mailer.Setup(m => m.QueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((e, c, l) => _mails.Add((e, c, l)))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        _redis.Dispose();
        BlocksContext.SetContext(null);
        BlocksContext.IsTestMode = false;
    }

    private static void SetTenant(string tenantId)
    {
        BlocksContext.IsTestMode = true;
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: null, impersonated: false, isAuthenticated: false,
            requestUri: "https://iam.test", organizationId: null, permissions: null, expireOn: DateTime.UtcNow.AddHours(1),
            email: null, userName: null, phoneNumber: null, displayName: null, oauthToken: null,
            originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "iam.test"));
    }

    private EmailOtpFlowService Sut(ICacheClient? cache = null)
    {
        var cacheClient = cache ?? _redis.CacheClient();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();
        var infrastructure = new EmailOtpInfrastructure(new EmailOtpChallengeStore(cacheClient), new EmailOtpLimiter(cacheClient), _mailer.Object, configuration);
        return new EmailOtpFlowService(infrastructure, _policy.Object, _captcha.Object, _signIn.Object, _tokens.Object, _audit.Object, _logger);
    }

    /// <summary>One browser: keeps the cookies the answers set, and sends them back.</summary>
    private sealed class Browser
    {
        private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

        public string Ip { get; init; } = "203.0.113.10";

        public List<string> LastSetCookies { get; } = new();

        public HttpContext NewRequest()
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(Ip);
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("iam.test");
            if (_cookies.Count > 0)
            {
                context.Request.Headers.Cookie = string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}"));
            }

            return context;
        }

        public void Take(HttpContext context)
        {
            LastSetCookies.Clear();
            foreach (var header in context.Response.Headers.SetCookie)
            {
                LastSetCookies.Add(header!);
                var pair = header!.Split(';')[0];
                var name = pair[..pair.IndexOf('=')];
                var value = pair[(pair.IndexOf('=') + 1)..];
                if (header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(value)
                    || header.Contains("max-age=0", StringComparison.OrdinalIgnoreCase))
                {
                    _cookies.Remove(name);
                }
                else
                {
                    _cookies[name] = value;
                }
            }
        }

        public void CopyCookiesTo(Browser other)
        {
            foreach (var c in _cookies) other._cookies[c.Key] = c.Value;
        }

        public bool HasCookie(string name) => _cookies.ContainsKey(name);
    }

    private async Task<(int Status, JsonElement Body, HttpContext Context)> CallAsync(Browser browser, Func<HttpContext, Task<IActionResult>> call)
    {
        var context = browser.NewRequest();
        var result = (ObjectResult)await call(context);
        browser.Take(context);
        var json = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return (result.StatusCode ?? 200, json, context);
    }

    private Task<(int Status, JsonElement Body, HttpContext Context)> StartAsync(Browser browser, string? email = " New@Example.com ", string? captcha = null) =>
        CallAsync(browser, c => Sut().StartAsync(new StartEmailOtpRequest { Email = email, CaptchaCode = captcha }, c));

    private Task<(int Status, JsonElement Body, HttpContext Context)> VerifyAsync(Browser browser, string challengeId, string code, string? email = null) =>
        CallAsync(browser, c => Sut().VerifyAsync(new VerifyEmailOtpRequest { ChallengeId = challengeId, Code = code, Email = email }, c));

    private Task<(int Status, JsonElement Body, HttpContext Context)> ResendAsync(Browser browser, string challengeId) =>
        CallAsync(browser, c => Sut().ResendAsync(new ResendEmailOtpRequest { ChallengeId = challengeId }, c));

    private string CookieName => $"blocks-email-otp-{_tenant}";

    private static string Error(JsonElement body) => body.GetProperty("error").GetString()!;

    private static string WrongCode(string code) => code == "000000" ? "000001" : "000000";

    private async Task<int> WrongCountAsync(string challengeId) =>
        (await new EmailOtpChallengeStore(_redis.CacheClient()).GetAsync(_tenant, challengeId))!.WrongCodes;

    private async Task<(string ChallengeId, string Code)> StartedAsync(Browser browser)
    {
        var (status, body, _) = await StartAsync(browser);
        status.Should().Be(200);
        return (body.GetProperty("challengeId").GetString()!, _mails[^1].Code);
    }

    // ---------- start ----------

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task H3_H4_Start_Accepted_ReturnsTheChallenge_SetsTheHttpOnlyCookie_AndQueuesOneMail()
    {
        var browser = new Browser();

        var (status, body, context) = await StartAsync(browser);

        status.Should().Be(200);
        body.GetProperty("isSuccess").GetBoolean().Should().BeTrue();
        var challengeId = body.GetProperty("challengeId").GetString()!;
        EmailOtpSecrets.IsWellFormedChallengeId(challengeId).Should().BeTrue();
        body.GetProperty("expiresInSeconds").GetInt32().Should().Be(300);
        body.GetProperty("resendAfterSeconds").GetInt32().Should().Be(60);
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("isSuccess", "challengeId", "expiresInSeconds", "resendAfterSeconds");

        var cookie = browser.LastSetCookies.Single(c => c.StartsWith(CookieName + "=", StringComparison.Ordinal));
        cookie.Should().Contain("httponly").And.Contain("secure").And.Contain("samesite=lax").And.Contain("path=/");
        var secret = cookie.Split(';')[0].Split('=')[1];
        body.GetRawText().Should().NotContain(secret);

        _mails.Should().ContainSingle();
        _mails[0].Email.Should().Be(Email);
        EmailOtpSecrets.IsWellFormedCode(_mails[0].Code).Should().BeTrue();
        body.GetRawText().Should().NotContain(_mails[0].Code);

        // Example 1: Redis holds the normalized email.
        var stored = await new EmailOtpChallengeStore(_redis.CacheClient()).GetAsync(_tenant, challengeId);
        stored!.Email.Should().Be(Email);
        context.Response.Headers.RetryAfter.Should().BeEmpty();
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpStarted, null, Email, It.IsAny<HttpRequest>(), false), Times.Once);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C6_Start_NoMailCase_AnswersWithTheSameStatusFieldsAndHeaders()
    {
        var sendingBrowser = new Browser();
        var (sendStatus, sendBody, sendContext) = await StartAsync(sendingBrowser);

        _signIn.Setup(s => s.PlanMailAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>()))
            .ReturnsAsync(new EmailOtpMailPlan(false, "user-1", "en-US"));
        var silentBrowser = new Browser();
        var (silentStatus, silentBody, silentContext) = await StartAsync(silentBrowser);

        // Example 4: same 200 shape, no mail.
        _mails.Should().ContainSingle();
        silentStatus.Should().Be(sendStatus);
        silentBody.EnumerateObject().Select(p => p.Name).Should().Equal(sendBody.EnumerateObject().Select(p => p.Name));
        silentBody.GetProperty("expiresInSeconds").GetInt32().Should().Be(sendBody.GetProperty("expiresInSeconds").GetInt32());
        silentBody.GetProperty("resendAfterSeconds").GetInt32().Should().Be(sendBody.GetProperty("resendAfterSeconds").GetInt32());
        silentContext.Response.Headers.Keys.Should().BeEquivalentTo(sendContext.Response.Headers.Keys);
        silentBrowser.LastSetCookies.Select(c => c.Split('=')[0]).Should().Equal(sendingBrowser.LastSetCookies.Select(c => c.Split('=')[0]));
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Start_InvalidEmail_IsInvalidRequest_AndTouchesNothing()
    {
        var (status, body, _) = await StartAsync(new Browser(), email: "not-an-email");

        status.Should().Be(400);
        Error(body).Should().Be("invalid_request");
        _policy.Verify(p => p.OpenAsync(), Times.Never);
        _mails.Should().BeEmpty();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Start_NullBody_IsInvalidRequest()
    {
        var result = (ObjectResult)await Sut().StartAsync(null, new Browser().NewRequest());

        result.StatusCode.Should().Be(400);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C11_Start_PolicyRefusal_IsPassedThrough_BeforeCaptchaAndLimits()
    {
        _policy.Setup(p => p.OpenAsync()).ReturnsAsync(new EmailOtpGate(null, EmailOtpPolicy.LoginNotAllowed()));

        var (status, body, _) = await StartAsync(new Browser());

        status.Should().Be(403);
        Error(body).Should().Be("login_method_not_allowed");
        _captcha.Verify(c => c.GetEnforcedConfigurationAsync(), Times.Never);
        _signIn.Verify(s => s.PlanMailAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>()), Times.Never);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C18_Start_EnforcedCaptchaMissingOrInvalid_RefusesBeforeReadingTheAccountOrQueuingMail()
    {
        _captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync(new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key", Provider = "recaptcha" });
        _captcha.Setup(c => c.VerifyAsync("wrong", "recaptcha")).ReturnsAsync((object)new { Verified = false });

        var (missingStatus, missing, _) = await StartAsync(new Browser());
        var (invalidStatus, invalid, _) = await StartAsync(new Browser(), captcha: "wrong");

        missingStatus.Should().Be(400);
        Error(missing).Should().Be("captcha_enabled");
        missing.GetProperty("captcha_required").GetBoolean().Should().BeTrue();
        missing.GetProperty("captcha_site_key").GetString().Should().Be("site-key");
        invalidStatus.Should().Be(400);
        Error(invalid).Should().Be("captcha_invalid");
        _signIn.Verify(s => s.PlanMailAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>()), Times.Never);
        _mails.Should().BeEmpty();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Start_ValidCaptcha_GoesOn()
    {
        _captcha.Setup(c => c.GetEnforcedConfigurationAsync()).ReturnsAsync(new CaptchaConfiguration { IsEnable = true, CaptchaKey = "site-key", Provider = "recaptcha" });
        _captcha.Setup(c => c.VerifyAsync("good", "recaptcha")).ReturnsAsync((object)new { Verified = true });

        var (status, _, _) = await StartAsync(new Browser(), captcha: "good");

        status.Should().Be(200);
        _mails.Should().ContainSingle();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C8_Example7_SixthStartForOneEmail_Is429WithRetryAfter_AndQueuesNoMail()
    {
        for (var i = 0; i < 5; i++)
        {
            (await StartAsync(new Browser { Ip = $"198.51.100.{i + 1}" })).Status.Should().Be(200);
        }

        var (status, body, context) = await StartAsync(new Browser { Ip = "198.51.100.99" });

        status.Should().Be(429);
        Error(body).Should().Be("otp_rate_limited");
        int.Parse(context.Response.Headers.RetryAfter.ToString(), System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(1, 3600);
        _mails.Should().HaveCount(5);
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpLimited, null, Email, It.IsAny<HttpRequest>(), true), Times.Once);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C8_Example7_EmailLimit_CountsEvenWhenNoMailIsSent()
    {
        _signIn.Setup(s => s.PlanMailAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>()))
            .ReturnsAsync(new EmailOtpMailPlan(false, null, "en-US"));
        for (var i = 0; i < 5; i++)
        {
            (await StartAsync(new Browser())).Status.Should().Be(200);
        }

        (await StartAsync(new Browser())).Status.Should().Be(429);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C8_IpLimit_FromConfiguration_Is429_AndTheEmailIsNotCounted()
    {
        _settings[EmailOtpLimits.MaxSendsPerIpPerHourKey] = "2";

        (await StartAsync(new Browser(), email: "a@example.com")).Status.Should().Be(200);
        (await StartAsync(new Browser(), email: "b@example.com")).Status.Should().Be(200);
        var (status, body, context) = await StartAsync(new Browser(), email: "c@example.com");

        status.Should().Be(429);
        Error(body).Should().Be("otp_rate_limited");
        context.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        (await new EmailOtpLimiter(_redis.CacheClient()).HitEmailAsync(_tenant, "c@example.com", 1)).IsAllowed.Should().BeTrue();
        (await StartAsync(new Browser { Ip = "192.0.2.7" }, email: "c@example.com")).Status.Should().Be(200);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Start_InvalidIpLimitConfiguration_FallsBackTo50()
    {
        _settings[EmailOtpLimits.MaxSendsPerIpPerHourKey] = "zero";

        (await StartAsync(new Browser())).Status.Should().Be(200);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Start_MailQueueUnavailable_Is503_AndTheChallengeIsGone()
    {
        _mailer.Setup(m => m.QueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("queue down"));
        var browser = new Browser();

        var (status, body, _) = await StartAsync(browser);

        status.Should().Be(503);
        Error(body).Should().Be("otp_unavailable");
        browser.HasCookie(CookieName).Should().BeFalse();
        var server = _redis.Database.Multiplexer.GetServers()[0];
        server.Keys(pattern: $"iam:{_tenant}:email-otp:challenge:*").Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "RedisIntegration")]
    public async Task C10_RedisUnavailable_EveryStepIs503_AndNoCodeIsIssued()
    {
        var down = RealRedis.CacheClientFor(RealRedis.Unreachable());
        var browser = new Browser();
        var id = EmailOtpSecrets.NewChallengeId();

        var start = (ObjectResult)await Sut(down).StartAsync(new StartEmailOtpRequest { Email = Email }, browser.NewRequest());
        var resend = (ObjectResult)await Sut(down).ResendAsync(new ResendEmailOtpRequest { ChallengeId = id }, browser.NewRequest());
        var verify = (ObjectResult)await Sut(down).VerifyAsync(new VerifyEmailOtpRequest { ChallengeId = id, Code = "123456" }, browser.NewRequest());

        start.StatusCode.Should().Be(503);
        resend.StatusCode.Should().Be(503);
        verify.StatusCode.Should().Be(503);
        _mails.Should().BeEmpty();
        _signIn.Verify(s => s.CompleteAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
    }

    // ---------- verify ----------

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Example1_H14_RightCode_InTheSameBrowser_CompletesWithTheStoredEmail_AndClearsTheCookie()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);

        // A refresh or a new tab sends the same cookie: a fresh request from the same jar.
        var (status, _, _) = await VerifyAsync(browser, challengeId, code);

        status.Should().Be(200);
        _signIn.Verify(s => s.CompleteAsync(It.Is<EmailOtpTenant>(t => t.TenantId == _tenant), Email, It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Once);
        browser.HasCookie(CookieName).Should().BeFalse();
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpVerified, null, Email, It.IsAny<HttpRequest>(), false), Times.Once);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C1_Example2_AnotherBrowser_IsRefusedEvenWithTheRightCode_CountUnchanged_FirstBrowserStillSucceeds()
    {
        var first = new Browser();
        var (challengeId, code) = await StartedAsync(first);

        var (noCookieStatus, noCookie, _) = await VerifyAsync(new Browser(), challengeId, code);
        var other = new Browser();
        await StartAsync(other, email: "someone@example.com");
        var (wrongCookieStatus, wrongCookie, _) = await VerifyAsync(other, challengeId, code);

        noCookieStatus.Should().Be(403);
        Error(noCookie).Should().Be("otp_browser_mismatch");
        noCookie.GetProperty("error_description").GetString().Should().Be("Continue in the browser where you started, or request a new code.");
        wrongCookieStatus.Should().Be(403);
        Error(wrongCookie).Should().Be("otp_browser_mismatch");
        (await WrongCountAsync(challengeId)).Should().Be(0);
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpBrowserMismatch, null, Email, It.IsAny<HttpRequest>(), true), Times.Exactly(2));

        (await VerifyAsync(first, challengeId, code)).Status.Should().Be(200);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C2_AnotherTenantsChallenge_IsInvalid_AndUnchanged()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);
        var otherTenant = _redis.NewTenant();
        SetTenant(otherTenant);

        var (status, body, _) = await VerifyAsync(browser, challengeId, code);

        status.Should().Be(400);
        Error(body).Should().Be("otp_challenge_invalid");
        SetTenant(_tenant);
        (await WrongCountAsync(challengeId)).Should().Be(0);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C2_AChallengeRecordOfAnotherTenantUnderThisKey_IsInvalid()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);
        await _redis.Database.HashSetAsync(EmailOtpChallengeStore.Key(_tenant, challengeId), "tenant", "OTHER");

        var (status, body, _) = await VerifyAsync(browser, challengeId, code);

        status.Should().Be(400);
        Error(body).Should().Be("otp_challenge_invalid");
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C3_Example3_FourWrongCodes_ThenTheFifthSpendsIt_AndTheRightCodeAlsoFails()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);

        for (var i = 0; i < 4; i++)
        {
            var (status, body, _) = await VerifyAsync(browser, challengeId, WrongCode(code));
            status.Should().Be(400);
            Error(body).Should().Be("otp_invalid_code");
        }

        var (fifthStatus, fifth, _) = await VerifyAsync(browser, challengeId, WrongCode(code));
        fifthStatus.Should().Be(400);
        Error(fifth).Should().Be("otp_challenge_invalid");
        browser.HasCookie(CookieName).Should().BeFalse();

        var (rightStatus, right, _) = await VerifyAsync(browser, challengeId, code);
        rightStatus.Should().BeOneOf(400, 403);
        new[] { "otp_challenge_invalid", "otp_browser_mismatch" }.Should().Contain(Error(right));
        _signIn.Verify(s => s.CompleteAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpWrongCode, null, Email, It.IsAny<HttpRequest>(), true), Times.Exactly(5));
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C3_TwentyParallelWrongCodes_ThroughTheEndpoint_CheckNoMoreThanFive()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);
        var sut = Sut();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
            (ObjectResult)await sut.VerifyAsync(new VerifyEmailOtpRequest { ChallengeId = challengeId, Code = WrongCode(code) }, browser.NewRequest()))));

        var errors = results.Select(r => JsonSerializer.SerializeToElement(r.Value).GetProperty("error").GetString()).ToList();
        errors.Count(e => e == "otp_invalid_code").Should().BeLessThanOrEqualTo(4);
        errors.Should().OnlyContain(e => e == "otp_invalid_code" || e == "otp_challenge_invalid");
        (await new EmailOtpChallengeStore(_redis.CacheClient()).GetAsync(_tenant, challengeId)).Should().BeNull();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C4_TwentyParallelRightCodes_ThroughTheEndpoint_ExactlyOneCompletes()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);
        var sut = Sut();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
            (ObjectResult)await sut.VerifyAsync(new VerifyEmailOtpRequest { ChallengeId = challengeId, Code = code }, browser.NewRequest()))));

        results.Count(r => r.StatusCode is null or 200).Should().Be(1);
        _signIn.Verify(s => s.CompleteAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Once);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Example5_MalformedCodeOrId_IsInvalidRequest_AndTheCountIsUnchanged()
    {
        var browser = new Browser();
        var (challengeId, _) = await StartedAsync(browser);

        var (status, body, _) = await VerifyAsync(browser, challengeId, "12ab");
        var (idStatus, _, _) = await VerifyAsync(browser, "not-hex", "123456");
        var nullBody = (ObjectResult)await Sut().VerifyAsync(null, browser.NewRequest());

        status.Should().Be(400);
        Error(body).Should().Be("invalid_request");
        idStatus.Should().Be(400);
        nullBody.StatusCode.Should().Be(400);
        (await WrongCountAsync(challengeId)).Should().Be(0);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Verify_UnknownChallenge_IsInvalid()
    {
        var (status, body, _) = await VerifyAsync(new Browser(), EmailOtpSecrets.NewChallengeId(), "123456");

        status.Should().Be(400);
        Error(body).Should().Be("otp_challenge_invalid");
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C15_AnEmailInTheVerifyRequest_IsIgnored()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);

        await VerifyAsync(browser, challengeId, code, email: "victim@example.com");

        _signIn.Verify(s => s.CompleteAsync(It.IsAny<EmailOtpTenant>(), Email, It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Once);
        _signIn.Verify(s => s.CompleteAsync(It.IsAny<EmailOtpTenant>(), "victim@example.com", It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C12_SwitchesTurnedOffAfterStart_VerifyIsRefused_AndTheCodeIsNotChecked()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);
        _policy.Setup(p => p.OpenAsync()).ReturnsAsync(new EmailOtpGate(null, EmailOtpPolicy.LoginNotAllowed()));

        var (status, body, _) = await VerifyAsync(browser, challengeId, code);

        status.Should().Be(403);
        Error(body).Should().Be("login_method_not_allowed");
        (await new EmailOtpChallengeStore(_redis.CacheClient()).GetAsync(_tenant, challengeId)).Should().NotBeNull();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Verify_AuthConfigurationMissing_AnswersAsLogin()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);
        _tokens.Setup(t => t.GetConfigurationAsync()).ReturnsAsync((IdentityConfiguration?)null);

        var (status, body, _) = await VerifyAsync(browser, challengeId, code);

        status.Should().Be(400);
        Error(body).Should().Be("auth_config_missing");
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task H12_MfaCompletion_GoesToTheMfaStep_WhenOtpIsAvailable()
    {
        var request = new VerifyEmailOtpRequest { MfaId = "mfa-1", MfaCode = "123456", MfaType = UserMfaType.TOTP };

        var result = (ObjectResult)await Sut().VerifyAsync(request, new Browser().NewRequest());

        result.Value.Should().Be("mfa-done");
        _tokens.Verify(t => t.CompleteMfaAsync(request, It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Once);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task MfaCompletion_RefusedWhenOtpIsOff_OrTheConfigurationIsMissing()
    {
        var request = new VerifyEmailOtpRequest { MfaId = "mfa-1", MfaCode = "123456", MfaType = UserMfaType.TOTP };
        _tokens.Setup(t => t.GetConfigurationAsync()).ReturnsAsync((IdentityConfiguration?)null);
        var missing = (ObjectResult)await Sut().VerifyAsync(request, new Browser().NewRequest());

        _policy.Setup(p => p.OpenAsync()).ReturnsAsync(new EmailOtpGate(null, EmailOtpPolicy.LoginNotAllowed()));
        var off = (ObjectResult)await Sut().VerifyAsync(request, new Browser().NewRequest());

        missing.StatusCode.Should().Be(400);
        off.StatusCode.Should().Be(403);
        _tokens.Verify(t => t.CompleteMfaAsync(It.IsAny<VerifyEmailOtpRequest>(), It.IsAny<IdentityConfiguration>(), It.IsAny<HttpContext>()), Times.Never);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Verify_WithoutTenant_IsInvalid()
    {
        BlocksContext.SetContext(null);

        var (status, body, _) = await VerifyAsync(new Browser(), EmailOtpSecrets.NewChallengeId(), "123456");

        status.Should().Be(400);
        Error(body).Should().Be("otp_challenge_invalid");
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task ANewStart_ReplacesTheCookie_SoTheOlderChallengeStopsWorkingInThisBrowser()
    {
        var browser = new Browser();
        var (firstId, firstCode) = await StartedAsync(browser);
        await StartedAsync(browser);

        var (status, body, _) = await VerifyAsync(browser, firstId, firstCode);

        status.Should().Be(403);
        Error(body).Should().Be("otp_browser_mismatch");
    }

    // ---------- resend ----------

    private async Task BackdateLastSendAsync(string challengeId, int seconds)
    {
        var key = EmailOtpChallengeStore.Key(_tenant, challengeId);
        await _redis.Database.HashSetAsync(key, "sent", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C9_ResendAtOnce_Is429WithRetryAfter_AndTheCurrentCodeStaysValid()
    {
        var browser = new Browser();
        var (challengeId, code) = await StartedAsync(browser);

        var (status, body, context) = await ResendAsync(browser, challengeId);

        status.Should().Be(429);
        Error(body).Should().Be("otp_resend_too_soon");
        int.Parse(context.Response.Headers.RetryAfter.ToString(), System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(1, 60);
        _mails.Should().ContainSingle();
        (await VerifyAsync(browser, challengeId, code)).Status.Should().Be(200);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task H13_ResendAfter60s_MailsANewCode_OnlyTheNewCodeWorks_TheExpiryIsKept()
    {
        var browser = new Browser();
        var (challengeId, oldCode) = await StartedAsync(browser);
        await BackdateLastSendAsync(challengeId, 61);

        var (status, body, _) = await ResendAsync(browser, challengeId);

        status.Should().Be(200);
        body.GetProperty("challengeId").GetString().Should().Be(challengeId);
        body.GetProperty("expiresInSeconds").GetInt32().Should().BeInRange(1, 300);
        body.GetProperty("resendAfterSeconds").GetInt32().Should().Be(60);
        _mails.Should().HaveCount(2);
        var newCode = _mails[1].Code;
        _audit.Verify(a => a.WriteAsync(LoginAuditEvents.EmailOtpResent, null, Email, It.IsAny<HttpRequest>(), false), Times.Once);

        if (newCode != oldCode)
        {
            var (oldStatus, old, _) = await VerifyAsync(browser, challengeId, oldCode);
            oldStatus.Should().Be(400);
            Error(old).Should().Be("otp_invalid_code");
        }

        (await VerifyAsync(browser, challengeId, newCode)).Status.Should().Be(200);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Resend_FromAnotherBrowser_IsRefused()
    {
        var browser = new Browser();
        var (challengeId, _) = await StartedAsync(browser);
        await BackdateLastSendAsync(challengeId, 61);

        var (status, body, _) = await ResendAsync(new Browser(), challengeId);

        status.Should().Be(403);
        Error(body).Should().Be("otp_browser_mismatch");
        _mails.Should().ContainSingle();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Resend_IsCountedAgainstTheEmailLimit()
    {
        var browser = new Browser();
        var (challengeId, _) = await StartedAsync(browser);
        for (var i = 0; i < 4; i++)
        {
            await BackdateLastSendAsync(challengeId, 61);
            (await ResendAsync(browser, challengeId)).Status.Should().Be(200);
        }

        await BackdateLastSendAsync(challengeId, 61);
        var (status, body, _) = await ResendAsync(browser, challengeId);

        status.Should().Be(429);
        Error(body).Should().Be("otp_rate_limited");
        _mails.Should().HaveCount(5);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Resend_InvalidOrUnknown_AndPolicyOff()
    {
        var browser = new Browser();
        (await ResendAsync(browser, "nope")).Status.Should().Be(400);
        (await ResendAsync(browser, EmailOtpSecrets.NewChallengeId())).Status.Should().Be(400);
        ((ObjectResult)await Sut().ResendAsync(null, browser.NewRequest())).StatusCode.Should().Be(400);

        var (challengeId, _) = await StartedAsync(browser);
        await BackdateLastSendAsync(challengeId, 61);
        _policy.Setup(p => p.OpenAsync()).ReturnsAsync(new EmailOtpGate(null, EmailOtpPolicy.LoginNotAllowed()));
        (await ResendAsync(browser, challengeId)).Status.Should().Be(403);
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Resend_NoMailCase_StillAnswers200_WithoutMail()
    {
        var browser = new Browser();
        var (challengeId, _) = await StartedAsync(browser);
        await BackdateLastSendAsync(challengeId, 61);
        _signIn.Setup(s => s.PlanMailAsync(It.IsAny<EmailOtpTenant>(), It.IsAny<string>()))
            .ReturnsAsync(new EmailOtpMailPlan(false, "u1", "en-US"));

        (await ResendAsync(browser, challengeId)).Status.Should().Be(200);
        _mails.Should().ContainSingle();
    }

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task Resend_MailQueueUnavailable_Is503()
    {
        var browser = new Browser();
        var (challengeId, _) = await StartedAsync(browser);
        await BackdateLastSendAsync(challengeId, 61);
        _mailer.Setup(m => m.QueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("down"));

        (await ResendAsync(browser, challengeId)).Status.Should().Be(503);
    }

    // ---------- C17 ----------

    [RealRedisFact]
    [Trait("Category", "RedisIntegration")]
    public async Task C17_LogsNeverHoldTheCodeTheSecretOrTheFullEmail()
    {
        _mailer.Setup(m => m.QueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((e, c, l) => _mails.Add((e, c, l)))
            .ThrowsAsync(new InvalidOperationException("queue down"));
        var browser = new Browser();
        await StartAsync(browser);

        _logger.Entries.Should().NotBeEmpty();
        var text = string.Join("\n", _logger.Entries.Select(e => e.AllText));
        text.Should().NotContain(Email).And.NotContain(_mails[0].Code);
    }
}
