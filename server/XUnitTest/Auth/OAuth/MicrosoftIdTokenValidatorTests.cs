using Authentication.DomainService.OAuth;
using Authentication.DomainService.Services;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace XUnitTest.Auth.OAuth
{
    /// <summary>
    /// The Microsoft id_token is trusted only after the real validator accepts it: Microsoft's signature, this entry's
    /// audience, the token's own tenant-specific issuer, its lifetime, a tid and an oid, and the entry's directory rule.
    /// </summary>
    public class MicrosoftIdTokenValidatorTests
    {
        private const string ClientId = "client-1";
        private const string Org = MicrosoftTestTokens.OrgTenantId;
        private const string Other = MicrosoftTestTokens.OtherTenantId;
        private const string Consumer = MicrosoftTestTokens.ConsumerTenantId;

        private static IdentityProvider Entry(string? tenant = null) => new()
        {
            Provider = "microsoft",
            ProviderType = "social",
            ClientId = ClientId,
            ClientSecret = "s",
            TokenEndpointAuthMethod = "client_secret_post",
            WellKnownUrl = tenant == null ? null : SocialProviderEndpoints.MicrosoftDiscoveryUrl(tenant)
        };

        [Fact]
        public async Task ValidToken_IsAccepted_WithIdentityAndRolesFromIt()
        {
            var token = MicrosoftTestTokens.Issue(ClientId, new[] { ("roles", "reader"), ("roles", "writer") }, tenantId: Org, objectId: "oid-7");

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.IsValid.Should().BeTrue();
            result.TenantId.Should().Be(Org);
            result.ObjectId.Should().Be("oid-7");
            result.Issuer.Should().Be(MicrosoftTestTokens.IssuerFor(Org));
            result.Roles.Should().BeEquivalentTo(new[] { "reader", "writer" });
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task MissingToken_IsRefused(string? token)
        {
            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Missing);
            result.Roles.Should().BeEmpty();
        }

        [Fact]
        public async Task BadSignature_IsRefused_AndItsRolesAreNotUsed()
        {
            var token = MicrosoftTestTokens.Issue(ClientId, new[] { ("roles", "admin") }, signingKey: MicrosoftTestTokens.OtherKey);

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.IsValid.Should().BeFalse();
            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
            result.Roles.Should().BeEmpty();
            result.ObjectId.Should().BeNull();
        }

        [Fact]
        public async Task WrongAudience_IsRefused()
        {
            var token = MicrosoftTestTokens.Issue("another-app");

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
        }

        [Fact]
        public async Task IssuerOfAnotherDirectoryThanTheTokensTid_IsRefused()
        {
            // Issued "by" directory Other but claiming tid Org: the two must name the same directory.
            var token = MicrosoftTestTokens.Issue(ClientId, tenantId: Org, issuer: MicrosoftTestTokens.IssuerFor(Other));

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
        }

        [Theory]
        [InlineData("https://evil.example.com/11111111-2222-3333-4444-555555555555/v2.0")]
        [InlineData("https://login.microsoftonline.com/common/v2.0")]
        [InlineData("https://sts.windows.net/11111111-2222-3333-4444-555555555555/")]
        public async Task NonMicrosoftOrNonTenantIssuer_IsRefused(string issuer)
        {
            var token = MicrosoftTestTokens.Issue(ClientId, tenantId: Org, issuer: issuer);

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
        }

        [Fact]
        public async Task ExpiredToken_IsRefused()
        {
            var token = MicrosoftTestTokens.Issue(ClientId, expires: DateTime.UtcNow.AddHours(-1));

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
        }

        [Fact]
        public async Task TokenWithoutObjectId_IsRefused()
        {
            var token = MicrosoftTestTokens.Issue(ClientId, objectId: null);

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
        }

        [Fact]
        public async Task TokenWithoutTid_IsRefused()
        {
            var token = MicrosoftTestTokens.Issue(ClientId, includeTenantClaim: false);

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.Invalid);
        }

        [Fact]
        public async Task UnknownSigningKey_RefreshesTheKeysOnce_AndAcceptsAfterTheRollover()
        {
            var metadata = new Mock<IMicrosoftOpenIdMetadataProvider>();
            metadata.Setup(m => m.GetAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MicrosoftOpenIdMetadata(null, new[] { MicrosoftTestTokens.PublishedKey(MicrosoftTestTokens.OtherKey) }));
            metadata.Setup(m => m.GetAsync(It.IsAny<string>(), true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MicrosoftOpenIdMetadata(null, new[] { MicrosoftTestTokens.PublishedKey(MicrosoftTestTokens.SigningKey) }));

            var result = await MicrosoftTestTokens.Validator(metadata).ValidateAsync(MicrosoftTestTokens.Issue(ClientId), Entry());

            result.IsValid.Should().BeTrue();
            metadata.Verify(m => m.GetAsync(It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task UnreadableKeys_RefuseTheSignIn()
        {
            var metadata = new Mock<IMicrosoftOpenIdMetadataProvider>();
            metadata.Setup(m => m.GetAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((MicrosoftOpenIdMetadata?)null);

            var result = await MicrosoftTestTokens.Validator(metadata).ValidateAsync(MicrosoftTestTokens.Issue(ClientId), Entry());

            result.Failure.Should().Be(MicrosoftIdTokenFailure.MetadataUnavailable);
        }

        [Fact]
        public async Task KeysAreReadFromTheEntrysOwnTenant()
        {
            var metadata = MicrosoftTestTokens.Metadata();

            await MicrosoftTestTokens.Validator(metadata).ValidateAsync(MicrosoftTestTokens.Issue(ClientId, tenantId: Org), Entry(Org));

            metadata.Verify(m => m.GetAsync(Org, false, It.IsAny<CancellationToken>()), Times.Once);
        }

        // ---------- the entry's directory rule ----------

        [Fact]
        public async Task EntryPinnedToADirectory_RefusesAnotherDirectory()
        {
            var token = MicrosoftTestTokens.Issue(ClientId, tenantId: Other);

            var result = await MicrosoftTestTokens.Validator().ValidateAsync(token, Entry(Org));

            result.Failure.Should().Be(MicrosoftIdTokenFailure.DirectoryNotAllowed);
            result.ObjectId.Should().BeNull();
        }

        [Fact]
        public async Task EntryPinnedToADirectory_AcceptsThatDirectory()
        {
            var result = await MicrosoftTestTokens.Validator().ValidateAsync(MicrosoftTestTokens.Issue(ClientId, tenantId: Org), Entry(Org));

            result.IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task EntryPinnedToADomain_AcceptsOnlyTheDirectoryTheDomainBelongsTo()
        {
            var metadata = MicrosoftTestTokens.Metadata(discoveryIssuer: MicrosoftTestTokens.IssuerFor(Org));
            var validator = MicrosoftTestTokens.Validator(metadata);

            (await validator.ValidateAsync(MicrosoftTestTokens.Issue(ClientId, tenantId: Org), Entry("contoso.com"))).IsValid.Should().BeTrue();
            (await validator.ValidateAsync(MicrosoftTestTokens.Issue(ClientId, tenantId: Other), Entry("contoso.com"))).Failure
                .Should().Be(MicrosoftIdTokenFailure.DirectoryNotAllowed);
        }

        [Fact]
        public async Task CommonEntry_AcceptsAnyDirectory_EachWithItsOwnIssuer()
        {
            var validator = MicrosoftTestTokens.Validator();

            (await validator.ValidateAsync(MicrosoftTestTokens.Issue(ClientId, tenantId: Org), Entry())).Issuer.Should().Be(MicrosoftTestTokens.IssuerFor(Org));
            (await validator.ValidateAsync(MicrosoftTestTokens.Issue(ClientId, tenantId: Other), Entry("common"))).Issuer.Should().Be(MicrosoftTestTokens.IssuerFor(Other));
        }
    }

    public class MicrosoftDirectoryGateTests
    {
        private const string Org = MicrosoftTestTokens.OrgTenantId;
        private const string Other = MicrosoftTestTokens.OtherTenantId;
        private const string Consumer = MicrosoftTestTokens.ConsumerTenantId;

        [Theory]
        [InlineData("common", Org, true)]
        [InlineData("common", Consumer, true)]
        [InlineData("", Org, true)]
        [InlineData("organizations", Org, true)]
        [InlineData("organizations", Consumer, false)]
        [InlineData("consumers", Consumer, true)]
        [InlineData("consumers", Org, false)]
        [InlineData(Org, Org, true)]
        [InlineData(Org, Other, false)]
        public void Allows_ByTheEntrysTenant(string entryTenant, string tokenTenant, bool allowed)
        {
            MicrosoftDirectoryGate.Allows(entryTenant, tokenTenant, entryDiscoveryIssuer: null).Should().Be(allowed);
        }

        [Fact]
        public void DomainEntry_UsesTheDirectoryItsDiscoveryNames()
        {
            var issuer = MicrosoftTestTokens.IssuerFor(Org);

            MicrosoftDirectoryGate.Allows("contoso.com", Org, issuer).Should().BeTrue();
            MicrosoftDirectoryGate.Allows("contoso.com", Other, issuer).Should().BeFalse();
            MicrosoftDirectoryGate.Allows("contoso.com", Org, entryDiscoveryIssuer: null).Should().BeFalse("an unresolved domain lets nobody in");
        }

        [Theory]
        [InlineData("https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0", Org)]
        [InlineData("https://login.microsoftonline.com/common/v2.0", null)]
        [InlineData("https://login.microsoftonline.com/{tenantid}/v2.0", null)]
        [InlineData("https://evil.example.com/11111111-2222-3333-4444-555555555555/v2.0", null)]
        [InlineData(null, null)]
        public void TenantOfIssuer_ReadsOnlyMicrosoftV2TenantIssuers(string? issuer, string? tenant)
        {
            MicrosoftDirectoryGate.TenantOfIssuer(issuer).Should().Be(tenant);
        }
    }
}
