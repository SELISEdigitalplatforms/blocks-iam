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
