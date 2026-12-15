using System.Net.Http;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.Shared.RequestModel;
using FluentAssertions;
using FluentValidation.TestHelper;
using Moq;

namespace XUnitTest.Auth.OAuth
{
    /// <summary>
    /// blocks-iam#753 spec §6.2: the <c>domains</c> rules of the identity-provider create and update validators
    /// (C1, C2, C3). The service-side stored-type check of an update is covered in IdentityProviderDomainsTests.
    /// </summary>
    public sealed class IdentityProviderDomainsValidatorTests
    {
        private const string InvalidSuffix = " is not a valid domain. Use a name such as example.com, without @, scheme, path, port or wildcard.";
        private const string TooMany = "An identity provider can have at most 50 domains.";
        private const string NotSocial = "Only social identity providers can have domains.";

        private static SaveIdentityProviderRequestValidator CreateSaveValidator()
        {
            // WellKnownUrl is left empty, so the async discovery rule never fetches anything.
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());
            return new SaveIdentityProviderRequestValidator(factory.Object);
        }

        private static SaveIdentityProviderRequest SaveRequest(List<string>? domains, string providerType = "social") => new()
        {
            Provider = "microsoft",
            ProviderType = providerType,
            Protocol = "oidc",
            ClientId = "client-1",
            Domains = domains
        };

        private static UpdateIdentityProviderRequest UpdateRequest(List<string>? domains) => new() { Domains = domains };

        private static List<string> Distinct(int count) =>
            Enumerable.Range(1, count).Select(i => $"d{i}.example.com").ToList();

        // ---------- C2: one Domains[i] error per invalid entry ----------

        [Fact]
        public async Task C2_Save_SpecExample2_ReportsEveryInvalidEntryUnderItsIndex()
        {
            var result = await CreateSaveValidator().TestValidateAsync(
                SaveRequest(["@x.com", "x.com:443", "localhost", "10.0.0.1", ""]));

            result.Errors.Should().HaveCount(5);
            result.ShouldHaveValidationErrorFor("Domains[0]").WithErrorMessage("'@x.com'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[1]").WithErrorMessage("'x.com:443'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[2]").WithErrorMessage("'localhost'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[3]").WithErrorMessage("'10.0.0.1'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[4]").WithErrorMessage("''" + InvalidSuffix);
            result.ShouldNotHaveValidationErrorFor("Domains");
        }

        [Fact]
        public async Task C2_Update_SpecExample2_ReportsEveryInvalidEntryUnderItsIndex()
        {
            var result = await new UpdateIdentityProviderRequestValidator().TestValidateAsync(
                UpdateRequest(["@x.com", "x.com:443", "localhost", "10.0.0.1", ""]));

            result.Errors.Should().HaveCount(5);
            result.ShouldHaveValidationErrorFor("Domains[0]").WithErrorMessage("'@x.com'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[1]").WithErrorMessage("'x.com:443'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[2]").WithErrorMessage("'localhost'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[3]").WithErrorMessage("'10.0.0.1'" + InvalidSuffix);
            result.ShouldHaveValidationErrorFor("Domains[4]").WithErrorMessage("''" + InvalidSuffix);
        }

        [Fact]
        public async Task C2_InvalidEntries_AmongValidOnes_AreReportedAtTheirOwnIndex_WithTheTrimmedEntry()
        {
            var domains = new List<string> { "example.com", "  https://x.com  ", "a.com", "*.x.com", "x.com/path", "exa mple.com" };

            foreach (var result in new[]
                     {
                         (await CreateSaveValidator().TestValidateAsync(SaveRequest(domains))).Errors,
                         (await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest(domains))).Errors
                     })
            {
                result.Select(e => e.PropertyName).Should().BeEquivalentTo("Domains[1]", "Domains[3]", "Domains[4]", "Domains[5]");
                result.Single(e => e.PropertyName == "Domains[1]").ErrorMessage.Should().Be("'https://x.com'" + InvalidSuffix);
            }
        }

        [Fact]
        public async Task C2_WhitespaceOnlyEntry_IsInvalid()
        {
            var result = await CreateSaveValidator().TestValidateAsync(SaveRequest(["example.com", "   "]));
            result.ShouldHaveValidationErrorFor("Domains[1]").WithErrorMessage("''" + InvalidSuffix);
        }

        [Fact]
        public async Task H1_ValidEntriesNeedingNormalisation_PassBothValidators()
        {
            var domains = new List<string> { "  SeliseGroup.COM ", "müller.de", "example.com.", "A.com", "a.com" };

            (await CreateSaveValidator().TestValidateAsync(SaveRequest(domains))).IsValid.Should().BeTrue();
            (await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest(domains))).IsValid.Should().BeTrue();
        }

        // ---------- C3: at most 50 distinct ----------

        [Fact]
        public async Task C3_Exactly50Distinct_IsValid()
        {
            (await CreateSaveValidator().TestValidateAsync(SaveRequest(Distinct(50)))).IsValid.Should().BeTrue();
            (await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest(Distinct(50)))).IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task C3_51Distinct_IsRefusedUnderDomains()
        {
            var save = await CreateSaveValidator().TestValidateAsync(SaveRequest(Distinct(51)));
            save.ShouldHaveValidationErrorFor("Domains").WithErrorMessage(TooMany);
            save.Errors.Should().ContainSingle();

            var update = await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest(Distinct(51)));
            update.ShouldHaveValidationErrorFor("Domains").WithErrorMessage(TooMany);
            update.Errors.Should().ContainSingle();
        }

        [Fact]
        public async Task C3_DuplicatesCountOnce()
        {
            // 50 distinct plus 50 entries that normalise to one of them: 100 entries, 50 domains.
            var fifty = Distinct(50);
            var domains = fifty.Concat(fifty.Select(d => " " + d.ToUpperInvariant() + ". ")).ToList();
            domains.Should().HaveCount(100);

            (await CreateSaveValidator().TestValidateAsync(SaveRequest(domains))).IsValid.Should().BeTrue();
            (await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest(domains))).IsValid.Should().BeTrue();
        }

        // ---------- C1: create on a non-social type ----------

        [Theory]
        [InlineData("byos")]
        [InlineData("blocks-oidc")]
        public async Task C1_Save_NonSocialWithDomains_IsRefusedUnderDomains(string providerType)
        {
            var result = await CreateSaveValidator().TestValidateAsync(SaveRequest(["example.com"], providerType));

            result.ShouldHaveValidationErrorFor("Domains").WithErrorMessage(NotSocial);
        }

        [Theory]
        [InlineData("social")]
        [InlineData("Social")]
        [InlineData("SOCIAL")]
        public async Task C1_Save_SocialType_IsCaseInsensitive(string providerType)
        {
            var result = await CreateSaveValidator().TestValidateAsync(SaveRequest(["example.com"], providerType));

            // Only the Domains rule is under test: the existing ProviderType rule stays case-sensitive (unchanged by #753).
            result.ShouldNotHaveValidationErrorFor("Domains");
        }

        [Theory]
        [InlineData("social")]
        [InlineData("byos")]
        [InlineData("blocks-oidc")]
        public async Task C1_Save_EmptyOrOmittedDomains_AreAcceptedForEveryType(string providerType)
        {
            (await CreateSaveValidator().TestValidateAsync(SaveRequest(null, providerType))).IsValid.Should().BeTrue();
            (await CreateSaveValidator().TestValidateAsync(SaveRequest([], providerType))).IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task C1_Update_Validator_EmptyOrOmittedDomains_AreAccepted()
        {
            (await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest(null))).IsValid.Should().BeTrue();
            (await new UpdateIdentityProviderRequestValidator().TestValidateAsync(UpdateRequest([]))).IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task C1_C2_Save_NonSocialWithInvalidEntries_ReportsAllFailuresAtOnce()
        {
            var result = await CreateSaveValidator().TestValidateAsync(SaveRequest(["@x.com", "example.com"], "byos"));

            result.ShouldHaveValidationErrorFor("Domains[0]");
            result.ShouldHaveValidationErrorFor("Domains").WithErrorMessage(NotSocial);
        }
    }
}
