using FluentAssertions;
using Iam.DomainService.Users;

namespace XUnitTest.IamTests.Users
{
    public class EmailDomainRulesTests
    {
        [Fact]
        public void DomainCandidates_AreStoredFormAndIncludeEveryParent()
        {
            // Mixed case, spaces and a trailing dot must not let a listed domain slip past the exact match.
            EmailDomainRules.DomainCandidates(" x@A.Mail.Temp.COM. ")
                .Should().Equal("a.mail.temp.com", "mail.temp.com", "temp.com");
        }

        [Fact]
        public void DomainCandidates_NeverIncludeTheTopLevelLabelAlone()
        {
            // One entry such as "com" would otherwise block every user of that TLD.
            EmailDomainRules.DomainCandidates("x@temp.com").Should().Equal("temp.com");
        }

        [Fact]
        public void DomainCandidates_UnicodeDomainIsComparedAsPunycode()
        {
            EmailDomainRules.DomainCandidates("x@bücher.example").Should().Equal("xn--bcher-kva.example");
        }

        [Theory]
        [InlineData(" J.o.h.n+test@GoogleMail.com ", "john@gmail.com")]
        [InlineData("a.b+x@Example.COM.", "a.b@example.com")]
        [InlineData("x@bücher.example", "x@xn--bcher-kva.example")]
        [InlineData("+x@a.com", null)]
        [InlineData("x@com", null)]
        public void CanonicalAddress_MatchesTheMigrationToolsVectors(string email, string? expected)
        {
            // The tool stores bans in this form (test/normalize.test.mjs), so both sides must agree.
            EmailDomainRules.CanonicalAddress(email).Should().Be(expected);
        }

        [Theory]
        [InlineData("@Company.com", "company.com")]
        [InlineData("*.x.com", null)]
        [InlineData("com", null)]
        [InlineData("bad-.com", null)]
        [InlineData("a.com/path", null)]
        public void NormalizeDomain_StoresOrRefusesTheEntry(string entry, string? expected)
        {
            EmailDomainRules.NormalizeDomain(entry).Should().Be(expected);
        }

        [Fact]
        public void RealProviders_CoverTheirSubDomains()
        {
            RealEmailProviders.Contains("vip.sohu.com").Should().BeTrue();
            RealEmailProviders.Contains("sohu-temp.com").Should().BeFalse();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("no-at-sign")]
        [InlineData("x@")]
        [InlineData("x@ . ")]
        public void DomainCandidates_NoUsableDomain_IsEmpty(string? email)
        {
            EmailDomainRules.DomainCandidates(email).Should().BeEmpty();
        }
    }
}
