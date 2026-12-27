using FluentAssertions;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.IamTests.Users
{
    /// <summary>The order of the email check: tenant part first, global part last, hard blocks always win.</summary>
    public sealed class EmailSignupPolicyTests
    {
        private readonly Mock<IIdentityAccessManagementRepository> _tenant = new();
        private readonly Mock<IEmailBlockListRepository> _blockList = new();
        private readonly Mock<IMailServerLookup> _mailServers = new();
        private readonly Mock<IEmailWeakSignalMonitor> _weakSignals = new();
        private readonly List<BlackListInformation> _stored = [];
        private TenantEmailRules? _rules;

        public EmailSignupPolicyTests()
        {
            _tenant.Setup(t => t.GetTenantEmailRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _rules);
            _blockList.Setup(b => b.FindAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, IReadOnlyCollection<string> values, CancellationToken _) =>
                    _stored.Where(e => keys.Contains(e.Key) && values.Contains(e.Value)).ToList());
            _mailServers.Setup(m => m.LookupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string domain, CancellationToken _) => new MailServerLookupResult(MailServerStatus.Found, [$"mx.{domain}"]));
        }

        private EmailSignupPolicy Sut() => new(_tenant.Object, _blockList.Object, _mailServers.Object, _weakSignals.Object, NullLogger<EmailSignupPolicy>.Instance);

        private void Store(string key, string value) => _stored.Add(new BlackListInformation { Key = key, Value = value });

        private Task<EmailDecision> Check(string email, EmailCheckScope scope = EmailCheckScope.Full) => Sut().CheckAsync(email, scope);

        [Fact]
        public async Task ThrowawayDomain_OrAParentOfIt_IsRefused()
        {
            Store(EmailBlockKeys.Domain, "yopmail.com");
            (await Check("x@mail.YopMail.com")).Refusal.Should().Be(EmailRefusal.ThrowawayDomain);
        }

        [Fact]
        public async Task NormalEmail_IsAllowed_AndNotedForTheWeakSignLog()
        {
            (await Check("x@company.com")).IsAllowed.Should().BeTrue();
            _weakSignals.Verify(w => w.Record("company.com"), Times.Once);
        }

        [Fact]
        public async Task TenantAllowedDomain_UndoesTheSoftBlock()
        {
            Store(EmailBlockKeys.Domain, "yopmail.com");
            _rules = new TenantEmailRules { AllowedEmailDomains = ["yopmail.com"] };
            (await Check("qa@yopmail.com")).IsAllowed.Should().BeTrue();
            // Trusted emails skip the mail server check too.
            _mailServers.Verify(m => m.LookupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task HardBannedDomain_IsRefused_EvenWhenTheTenantAllowsIt()
        {
            Store(EmailBlockKeys.BannedDomain, "attacker.com");
            _rules = new TenantEmailRules { AllowedEmailDomains = ["attacker.com"], OnlyEmailDomains = ["attacker.com"] };
            (await Check("x@attacker.com")).Refusal.Should().Be(EmailRefusal.BannedDomain);
        }

        [Fact]
        public async Task BannedAddress_MatchesItsVariants()
        {
            Store(EmailBlockKeys.BannedAddress, "john@gmail.com");
            (await Check("J.o.h.n+test@googlemail.com")).Refusal.Should().Be(EmailRefusal.BannedAddress);
            (await Check("jane@gmail.com")).IsAllowed.Should().BeTrue();
        }

        [Fact]
        public async Task OnlyEmailDomains_RefusesOtherDomains_WithTheTenantRefusal()
        {
            _rules = new TenantEmailRules { OnlyEmailDomains = ["company.com"] };
            var decision = await Check("b@gmail.com");
            decision.Refusal.Should().Be(EmailRefusal.NotInTenantDomains);
            decision.Message.Should().Be(EmailDomainRules.TenantOnlyDomainsMessage);
        }

        [Fact]
        public async Task OnlyEmailDomains_TrustsItsOwnDomains_EvenWhenAPublicListFlagsThem()
        {
            Store(EmailBlockKeys.Domain, "company.com");
            _rules = new TenantEmailRules { OnlyEmailDomains = ["company.com"] };
            (await Check("a@mail.company.com")).IsAllowed.Should().BeTrue();
        }

        [Fact]
        public async Task AllowedEmail_PassesTheTenantsDomainLimit()
        {
            _rules = new TenantEmailRules { OnlyEmailDomains = ["company.com"], AllowedEmails = ["contractor@gmail.com"] };
            (await Check("Contractor+x@gmail.com")).IsAllowed.Should().BeTrue();
        }

        [Fact]
        public async Task TenantOnlyScope_SkipsTheGlobalPart_ButKeepsTheTenantLimit()
        {
            Store(EmailBlockKeys.Domain, "yopmail.com");
            (await Check("x@yopmail.com", EmailCheckScope.TenantOnly)).IsAllowed.Should().BeTrue();

            _rules = new TenantEmailRules { OnlyEmailDomains = ["company.com"] };
            (await Check("x@yopmail.com", EmailCheckScope.TenantOnly)).Refusal.Should().Be(EmailRefusal.NotInTenantDomains);
            _blockList.Verify(b => b.FindAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task MailServerOfAThrowawayService_IsRefused()
        {
            Store(EmailBlockKeys.MailServer, "mailinator.com");
            _mailServers.Setup(m => m.LookupAsync("fresh-temp.xyz", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MailServerLookupResult(MailServerStatus.Found, ["mail2.mailinator.com"]));
            (await Check("x@fresh-temp.xyz")).Refusal.Should().Be(EmailRefusal.ThrowawayMailServer);
        }

        [Fact]
        public async Task DomainWithoutAMailServer_IsRefused()
        {
            _mailServers.Setup(m => m.LookupAsync("nomail.example", It.IsAny<CancellationToken>())).ReturnsAsync(MailServerLookupResult.NoMailServer);
            (await Check("x@nomail.example")).Refusal.Should().Be(EmailRefusal.NoMailServer);
        }

        [Fact]
        public async Task FailedMailServerLookup_AllowsTheEmail()
        {
            // A slow or broken DNS must never block a real user.
            _mailServers.Setup(m => m.LookupAsync("slow.example", It.IsAny<CancellationToken>())).ReturnsAsync(MailServerLookupResult.Failed);
            (await Check("x@slow.example")).IsAllowed.Should().BeTrue();
        }

        [Fact]
        public async Task TenantRulesUnreadable_FailsTheCheck()
        {
            // Reading "no rules" on an outage would drop a tenant's only-these-domains limit.
            _tenant.Setup(t => t.GetTenantEmailRulesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
            var act = () => Check("x@company.com");
            await act.Should().ThrowAsync<TimeoutException>();
        }

        [Fact]
        public async Task ManyEmails_OneListQuery_AndOneLookupPerDistinctDomain()
        {
            Store(EmailBlockKeys.Domain, "yopmail.com");
            var decisions = await Sut().CheckAsync(["a@company.com", "b@company.com", "c@yopmail.com", "not-an-email"], EmailCheckScope.Full);

            decisions["a@company.com"].IsAllowed.Should().BeTrue();
            decisions["c@yopmail.com"].Refusal.Should().Be(EmailRefusal.ThrowawayDomain);
            decisions["not-an-email"].IsAllowed.Should().BeTrue("the email format rules reject it, not this check");
            _tenant.Verify(t => t.GetTenantEmailRulesAsync(It.IsAny<CancellationToken>()), Times.Once);
            _blockList.Verify(b => b.FindAsync(
                It.Is<IReadOnlyCollection<string>>(k => !k.Contains(EmailBlockKeys.MailServer)), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
            _mailServers.Verify(m => m.LookupAsync("company.com", It.IsAny<CancellationToken>()), Times.Once);
        }
    }
}
