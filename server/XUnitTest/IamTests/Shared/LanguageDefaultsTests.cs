using FluentAssertions;
using Iam.DomainService.Dtos;
using Iam.DomainService.Utilities;

namespace XUnitTest.IamTests.Shared
{
    public class LanguageDefaultsTests
    {
        [Theory]
        [InlineData("en-US", true)]
        [InlineData("de-CH", true)]
        [InlineData("zho-CN", true)]
        [InlineData("en-x-cave", true)]
        [InlineData("en", false)]
        [InlineData("EN-US", false)]
        [InlineData("en_US", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsValidCode_FollowsTheLocalizationFormat(string? code, bool expected) =>
            LanguageDefaults.IsValidCode(code).Should().Be(expected);

        [Theory]
        [InlineData("fr-FR", "de-CH", "fr-FR")]
        [InlineData(" fr-FR ", "de-CH", "fr-FR")]
        [InlineData(null, "de-CH", "de-CH")]
        [InlineData("", " de-CH ", "de-CH")]
        [InlineData(null, null, "en-US")]
        [InlineData(null, "  ", "en-US")]
        public void Resolve_RequestedThenProjectDefaultThenEnUs(string? requested, string? projectDefault, string expected) =>
            LanguageDefaults.Resolve(requested, new IamConfiguration { DefaultLanguage = projectDefault }).Should().Be(expected);

        [Fact]
        public void Resolve_NoConfiguration_FallsBackToEnUs() =>
            LanguageDefaults.Resolve(null, null).Should().Be("en-US");
    }
}
