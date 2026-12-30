using Authentication.DomainService.Authentication.EmailDomainRouting;
using FluentAssertions;

namespace XUnitTest.Auth.EmailDomainRouting
{
    /// <summary>blocks-iam#753 spec §6.9: typed emails and hints are logged as ***@domain (H16, C21).</summary>
    public sealed class EmailLogMaskTests
    {
        [Theory]
        [InlineData(null, "")]
        [InlineData("", "")]
        [InlineData("jdoe", "***")]
        [InlineData(" ", "***")]
        [InlineData("jdoe@selisegroup.com", "***@selisegroup.com")]
        [InlineData("jdoe+x@selisegroup.com", "***@selisegroup.com")]
        [InlineData("a@b@x.com", "***@x.com")]
        [InlineData("@x.com", "***@x.com")]
        [InlineData("jdoe@", "***@")]
        public void H16_Mask_HidesTheWholeLocalPart(string? value, string expected)
        {
            EmailLogMask.Mask(value).Should().Be(expected);
        }

        [Fact]
        public void H16_Mask_NeverContainsTheLocalPart()
        {
            EmailLogMask.Mask("someone.private@example.com").Should().NotContain("someone").And.NotContain("private");
        }
    }
}
