using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// The pin check and "replace" on <c>User.ExternalIdentities</c>. A verified link (a real token issuer) is an
    /// account's pin; legacy entries (issuer = the provider name) are not. The pin of any record with the account's
    /// email counts, and replace clears every such pin but the proven identity. The real-Mongo facts run only when the
    /// local test Mongo answers; the query-shape facts always run.
    /// </summary>
    public sealed class ExternalIdentityLinkRepositoryTests : IDisposable
    {
        private const string Provider = "microsoft";
        private const string OwnerDirectory = "https://login.microsoftonline.com/owner-dir/v2.0";
        private const string AttackerDirectory = "https://login.microsoftonline.com/attacker-dir/v2.0";

        private readonly RealMongo _mongo = new();

        public ExternalIdentityLinkRepositoryTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: null,
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            _mongo.Dispose();
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private IMongoCollection<User> Users => _mongo.Database.GetCollection<User>("Users");

        private ExternalIdentityLinkRepository Sut()
        {
            var repository = new Mock<IIdentityAccessManagementRepository>();
            repository.Setup(r => r.GetCollection<User>()).Returns(Users);
            return new ExternalIdentityLinkRepository(
                repository.Object,
                new XUnitTest.TestDoubles.PassThroughIamDataAccess(),
                NullLogger<ExternalIdentityLinkRepository>.Instance);
        }

        private static ExternalIdentity Link(string issuer, string objectId, string provider = Provider) => new()
        {
            Provider = provider,
            Issuer = issuer,
            ProviderUserId = objectId,
            LinkedAtUtc = DateTime.UtcNow
        };

        private void Insert(string id, string email, params ExternalIdentity[] links) =>
            Users.InsertOne(new User { ItemId = id, Email = email, Active = true, ExternalIdentities = links.ToList() });

        private List<ExternalIdentity> LinksOf(string id) =>
            Users.Find(u => u.ItemId == id).First().ExternalIdentities?.ToList() ?? [];

        // ---------- the pin check ----------

        [RealMongoFact]
        public async Task HasVerifiedLink_TheAccountsOwnPin_Counts()
        {
            Insert("u-1", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            (await Sut().HasVerifiedLinkAsync("u-1", "jane@acme.com", Provider)).Should().BeTrue();
        }

        [RealMongoFact]
        public async Task HasVerifiedLink_APinOnADuplicateRecord_InAnotherCase_Counts()
        {
            Insert("u-1", "Jane@Acme.com");
            Insert("u-dup", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            (await Sut().HasVerifiedLinkAsync("u-1", "JANE@ACME.COM", Provider)).Should().BeTrue();
        }

        [RealMongoFact]
        public async Task HasVerifiedLink_LegacyOrBlankEntries_AreNoPin()
        {
            Insert("u-1", "jane@acme.com",
                Link("microsoft", "caller-id-1"),
                Link(" Microsoft ", "caller-id-2"),
                Link(string.Empty, "caller-id-3"),
                new ExternalIdentity { Provider = Provider, ProviderUserId = "no-issuer" });

            (await Sut().HasVerifiedLinkAsync("u-1", "jane@acme.com", Provider)).Should().BeFalse();
        }

        [RealMongoFact]
        public async Task HasVerifiedLink_AnotherProvidersLink_OrAnotherEmailsPin_IsNotThisAccountsPin()
        {
            Insert("u-1", "jane@acme.com", Link("https://accounts.google.com", "g-1", provider: "google"));
            Insert("u-other", "someone@acme.com", Link(OwnerDirectory, "oid-someone"));

            (await Sut().HasVerifiedLinkAsync("u-1", "jane@acme.com", Provider)).Should().BeFalse();
        }

        [RealMongoFact]
        public async Task HasVerifiedLink_WithoutAnEmail_LooksAtTheAccountOnly()
        {
            Insert("u-1", "jane@acme.com");
            Insert("u-dup", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            (await Sut().HasVerifiedLinkAsync("u-1", null, Provider)).Should().BeFalse();
            (await Sut().HasVerifiedLinkAsync("u-dup", null, Provider)).Should().BeTrue();
        }

        // ---------- replace ----------

        [RealMongoFact]
        public async Task Replace_TheProvenIdentityBecomesTheOnlyPin_OnTheAccountAndItsDuplicates()
        {
            var legacy = Link("microsoft", "caller-id");
            var google = Link("https://accounts.google.com", "g-1", provider: "google");
            Insert("u-1", "jane@acme.com", Link(AttackerDirectory, "oid-attacker"), legacy, google);
            Insert("u-dup", "JANE@acme.com", Link(AttackerDirectory, "oid-attacker-2"));
            Insert("u-other", "someone@acme.com", Link(AttackerDirectory, "oid-someone"));

            var (linked, accountsChanged) = await Sut().ReplaceAsync("u-1", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            linked.Should().BeTrue();
            accountsChanged.Should().Be(2);
            LinksOf("u-1").Select(l => (l.Provider, l.Issuer, l.ProviderUserId)).Should().BeEquivalentTo(new[]
            {
                (Provider, "microsoft", "caller-id"),
                ("google", "https://accounts.google.com", "g-1"),
                (Provider, OwnerDirectory, "oid-owner")
            });
            LinksOf("u-dup").Should().BeEmpty("the duplicate's pin is evicted too");
            LinksOf("u-other").Should().ContainSingle(l => l.ProviderUserId == "oid-someone", "another email's account is never touched");
        }

        [RealMongoFact]
        public async Task Replace_OnAnAccountWithoutAPin_JustLinks()
        {
            Insert("u-1", "jane@acme.com");

            var (linked, accountsChanged) = await Sut().ReplaceAsync("u-1", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            linked.Should().BeTrue();
            accountsChanged.Should().Be(0);
            LinksOf("u-1").Should().ContainSingle(l => l.Issuer == OwnerDirectory && l.ProviderUserId == "oid-owner");
        }

        [RealMongoFact]
        public async Task Replace_WhenTheProvenIdentityIsAlreadyThere_KeepsOneCopy_AndDropsTheOthers()
        {
            Insert("u-1", "jane@acme.com", Link(OwnerDirectory, "oid-owner"), Link(AttackerDirectory, "oid-attacker"));

            var (linked, _) = await Sut().ReplaceAsync("u-1", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            linked.Should().BeTrue();
            LinksOf("u-1").Should().ContainSingle()
                .Which.ProviderUserId.Should().Be("oid-owner");
        }

        [RealMongoFact]
        public async Task Replace_ThenThePinCheck_SeesOnlyTheNewPin()
        {
            Insert("u-1", "jane@acme.com", Link(AttackerDirectory, "oid-attacker"));
            var sut = Sut();

            await sut.ReplaceAsync("u-1", "jane@acme.com", Link(OwnerDirectory, "oid-owner"));

            (await sut.FindUserAsync(Provider, AttackerDirectory, "oid-attacker")).Should().BeNull("the attacker's link is gone");
            (await sut.FindUserAsync(Provider, OwnerDirectory, "oid-owner"))!.ItemId.Should().Be("u-1");
        }

    }

    /// <summary>The queries' shapes, checked without a database so they run everywhere.</summary>
    public sealed class ExternalIdentityLinkQueryShapeTests
    {
        private const string OwnerDirectory = "https://login.microsoftonline.com/owner-dir/v2.0";

        private static ExternalIdentity Link(string issuer, string objectId) => new()
        {
            Provider = "microsoft",
            Issuer = issuer,
            ProviderUserId = objectId,
            LinkedAtUtc = DateTime.UtcNow
        };

        private static BsonDocument Render(FilterDefinition<ExternalIdentity> filter) =>
            filter.Render(new RenderArgs<ExternalIdentity>(
                BsonSerializer.LookupSerializer<ExternalIdentity>(), BsonSerializer.SerializerRegistry));

        private static BsonDocument Render(FilterDefinition<User> filter) =>
            filter.Render(new RenderArgs<User>(BsonSerializer.LookupSerializer<User>(), BsonSerializer.SerializerRegistry));

        [Fact]
        public void VerifiedFor_ExcludesBlankAndLegacyIssuers_AndNormalizesTheProvider()
        {
            var rendered = Render(ExternalIdentityLinkRepository.VerifiedFor("  Microsoft "));

            rendered["Provider"].AsString.Should().Be("microsoft");
            var issuer = rendered["Issuer"].AsBsonDocument;
            issuer["$nin"].AsBsonArray.Should().BeEquivalentTo(new BsonArray { BsonNull.Value, string.Empty });
            var legacy = issuer["$not"].AsBsonRegularExpression;
            legacy.Pattern.Should().Be(@"^\s*microsoft\s*$");
            legacy.Options.Should().Contain("i");
        }

        [Fact]
        public void AccountOrEmail_WithoutAnEmail_IsTheAccountAlone()
        {
            Render(ExternalIdentityLinkRepository.AccountOrEmail("u-1", "  "))
                .Should().BeEquivalentTo(new BsonDocument("_id", "u-1"));
            Render(ExternalIdentityLinkRepository.AccountOrEmail("u-1", " jane@acme.com "))["$or"].AsBsonArray
                .Should().HaveCount(2).And.Contain(new BsonDocument("Email", "jane@acme.com"));
        }

        [Fact]
        public void RemoveOtherVerified_PullsOnlyTheProvidersOtherVerifiedLinks()
        {
            var update = ExternalIdentityLinkRepository.RemoveOtherVerified(Link(OwnerDirectory, "oid-owner"), DateTime.UtcNow)
                .Render(new RenderArgs<User>(BsonSerializer.LookupSerializer<User>(), BsonSerializer.SerializerRegistry))
                .AsBsonDocument;

            var pull = update["$pull"]["ExternalIdentities"].AsBsonDocument.ToString();
            pull.Should().Contain("microsoft").And.Contain("oid-owner").And.Contain(OwnerDirectory);
            update["$set"].AsBsonDocument.Names.Should().Contain("LastUpdatedDate");
        }
    }
}
