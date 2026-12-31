using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Batch;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Utilities;
using Mfa.DomainService.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.TestDoubles;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>Spec #822 §6 "Mail" (H4) and "Audit and logs" (C17).</summary>
public sealed class EmailOtpMailerAndAuditTests : IDisposable
{
    private readonly Mock<IMessageClient> _messages = new();
    private readonly Mock<IBatchMailTemplateRepository> _templates = new();
    private readonly Mock<IMfaConfigurationService> _mfa = new();
    private readonly List<ConsumerMessage<SendMail>> _sent = new();

    public EmailOtpMailerAndAuditTests()
    {
        BlocksContext.IsTestMode = true;
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: "T1", roles: null, userId: null, impersonated: false, isAuthenticated: false,
            requestUri: "https://iam.test", organizationId: null, permissions: null, expireOn: DateTime.UtcNow.AddHours(1),
            email: null, userName: null, phoneNumber: null, displayName: null, oauthToken: null,
            originalTenantId: "T1", impersonationSessionId: null, applicationDomain: "iam.test"));
        _messages.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<SendMail>>()))
            .Callback<ConsumerMessage<SendMail>>(_sent.Add)
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        BlocksContext.SetContext(null);
        BlocksContext.IsTestMode = false;
    }

    private EmailOtpMailer Mailer() => new(_messages.Object, _templates.Object, _mfa.Object, NullLogger<EmailOtpMailer>.Instance);

    private void Templates(params BatchMailTemplate[] templates) =>
        _templates.Setup(t => t.GetAsync("T1", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(templates.ToList());

    [Fact]
    public async Task H4_OneMail_OnTheMailQueue_WithOnlyTheCode_InTheAccountVerificationTemplate()
    {
        Templates(new BatchMailTemplate("AccountVerification", "en-US", "default"));

        await Mailer().QueueAsync("new@example.com", "042917", "en-US");

        var mail = _sent.Should().ContainSingle().Subject;
        mail.ConsumerName.Should().Be("blocks_email_listener");
        mail.Payload.To.Should().Equal("new@example.com");
        mail.Payload.Purpose.Should().Be("AccountVerification");
        mail.Payload.Language.Should().Be("en-US");
        mail.Payload.BodyDataContext.Should().Equal(new Dictionary<string, string> { { "TwoFactorCode", "042917" } });
        mail.Payload.Cc.Should().BeEmpty();
        mail.Payload.Bcc.Should().BeEmpty();
    }

    [Fact]
    public async Task TemplateOnlyInTheFallbackLanguage_StillCounts()
    {
        Templates(new BatchMailTemplate("AccountVerification", "en-US", "default"));

        await Mailer().QueueAsync("new@example.com", "042917", "en-GB");

        _sent.Single().Payload.Purpose.Should().Be("AccountVerification");
        _sent.Single().Payload.Language.Should().Be("en-GB");
    }

    [Fact]
    public async Task NoAccountVerificationTemplate_FallsBackToTheProjectsMfaTemplate()
    {
        Templates();
        _mfa.Setup(m => m.GetAsync()).ReturnsAsync(new global::Mfa.DomainService.Configuration.Configuration { MfaTemplate = new MfaTemplate { TemplateName = "ProjectMfa" } });

        await Mailer().QueueAsync("new@example.com", "042917", "en-US");

        _sent.Single().Payload.Purpose.Should().Be("ProjectMfa");
    }

    [Fact]
    public async Task NoTemplateAtAll_UsesTheDefaultMfaTemplate_AndAReadFailureCountsAsNoTemplate()
    {
        _templates.Setup(t => t.GetAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        _mfa.Setup(m => m.GetAsync()).ReturnsAsync((global::Mfa.DomainService.Configuration.Configuration?)null);

        await Mailer().QueueAsync("new@example.com", "042917", "en-US");

        _sent.Single().Payload.Purpose.Should().Be("MfaViaEmail");
    }

    [Fact]
    public async Task NoTenantInContext_UsesTheMfaTemplate()
    {
        BlocksContext.SetContext(null);
        _mfa.Setup(m => m.GetAsync()).ReturnsAsync(new global::Mfa.DomainService.Configuration.Configuration());

        await Mailer().QueueAsync("new@example.com", "042917", "en-US");

        _sent.Single().Payload.Purpose.Should().Be("MfaViaEmail");
        _templates.Verify(t => t.GetAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
    }

    [Fact]
    public async Task QueueFailure_IsThrown()
    {
        Templates();
        _messages.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<SendMail>>())).ThrowsAsync(new InvalidOperationException("down"));

        await FluentActions.Awaiting(() => Mailer().QueueAsync("new@example.com", "042917", "en-US")).Should().ThrowAsync<InvalidOperationException>();
    }

    // ---------- audit ----------

    [Fact]
    public async Task C17_AuditAndLog_CarryTheEventAndTheFingerprint_NeverTheEmail()
    {
        var dispatcher = new Mock<IUserActivityDispatcher>();
        UserActivityEvent? captured = null;
        dispatcher.Setup(d => d.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).Callback<UserActivityEvent>(e => captured = e).Returns(Task.CompletedTask);
        var logger = new CapturingLogger<EmailOtpAudit>();
        var request = new DefaultHttpContext().Request;
        request.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.5");

        await new EmailOtpAudit(dispatcher.Object, logger).WriteAsync(LoginAuditEvents.EmailOtpWrongCode, "u1", "new@example.com", request, isFailure: true);

        captured!.Event.Should().Be("email_otp_wrong_code");
        captured.UserId.Should().Be("u1");
        captured.TenantId.Should().Be("T1");
        captured.Outcome.Should().Be(IdpConstants.StatusFailure);
        captured.Context!.IpAddress.Should().Be("203.0.113.5");
        captured.Metadata.Should().Equal(new Dictionary<string, string> { { "emailFingerprint", LogText.Fingerprint("new@example.com") } });
        System.Text.Json.JsonSerializer.Serialize(captured).Should().NotContain("new@example.com");
        string.Join("\n", logger.Entries.Select(e => e.AllText)).Should().NotContain("new@example.com").And.Contain(LogText.Fingerprint("new@example.com"));
    }

    [Fact]
    public async Task Audit_Success_WithoutUser_AndADispatchFailureIsOnlyLogged()
    {
        var dispatcher = new Mock<IUserActivityDispatcher>();
        UserActivityEvent? captured = null;
        dispatcher.Setup(d => d.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).Callback<UserActivityEvent>(e => captured = e).Returns(Task.CompletedTask);

        await new EmailOtpAudit(dispatcher.Object, NullLogger<EmailOtpAudit>.Instance).WriteAsync(LoginAuditEvents.EmailOtpStarted, null, "new@example.com", new DefaultHttpContext().Request);

        captured!.UserId.Should().BeEmpty();
        captured.Outcome.Should().Be(IdpConstants.StatusSuccess);
        captured.ReasonCode.Should().BeNull();

        dispatcher.Setup(d => d.SendUserActivityAsync(It.IsAny<UserActivityEvent>())).ThrowsAsync(new InvalidOperationException("queue down"));
        await FluentActions.Awaiting(() => new EmailOtpAudit(dispatcher.Object, NullLogger<EmailOtpAudit>.Instance)
            .WriteAsync(LoginAuditEvents.EmailOtpStarted, null, "new@example.com", new DefaultHttpContext().Request)).Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(LoginAuditEvents.EmailOtpStarted, "email_otp_started")]
    [InlineData(LoginAuditEvents.EmailOtpResent, "email_otp_resent")]
    [InlineData(LoginAuditEvents.EmailOtpVerified, "email_otp_verified")]
    [InlineData(LoginAuditEvents.EmailOtpWrongCode, "email_otp_wrong_code")]
    [InlineData(LoginAuditEvents.EmailOtpBrowserMismatch, "email_otp_browser_mismatch")]
    [InlineData(LoginAuditEvents.EmailOtpLimited, "email_otp_limited")]
    [InlineData(LoginAuditEvents.EmailOtpSignUpCompleted, "email_otp_sign_up_completed")]
    public void AuditEvents_HaveTheirNames(string actual, string expected) => actual.Should().Be(expected);
}
