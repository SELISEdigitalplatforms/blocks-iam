using Authentication.DomainService.OAuth;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Entities;
using Iam.DomainService.Resources;
using Iam.DomainService.Users;
using Iam.DomainService.Shared.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.Auth.Shared
{
    /// <summary>
    /// Microsoft sign-ins find accounts by the linked identity (provider + tenant-specific issuer + object id), never
    /// by the email alone. An unlinked account with the same email is linked without asking only when today's SSO
    /// sign-up created it from this very identity (rule b); otherwise it must be proven first.
    /// </summary>
    public class ExternalIdentityLinkProvisioningTests
    {
        private const string Issuer = "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0";
        private const string ObjectId = "oid-1";
        private const string Email = "jane@acme.com";

        private readonly Mock<IUserRepository> _userRepository = new();
        private readonly Mock<IResourceMutationService> _resourceMutation = new();
        private readonly Mock<IResourceRepository> _resourceRepository = new();
        private readonly Mock<IExternalIdentityLinkRepository> _links = new();
        private User? _createdUser;

        private SsoUserProvisioningService Create() => new(
            NullLogger<SsoUserProvisioningService>.Instance,
            _userRepository.Object,
            _resourceMutation.Object,
            _resourceRepository.Object,
            new SignupOrganizationResolver(_resourceRepository.Object),
            _links.Object);

        private static BYOSsoUserData Microsoft(string? issuer = Issuer, string objectId = ObjectId, string email = Email) => new()
        {
            Email = email,
            FirstName = "Jane",
            LastName = "Doe",
            ExternalProviderUserId = objectId,
            ExternalIssuer = issuer,
            Roles = ["idp-role"],
            Permissions = []
        };

        private void LinkedTo(User? user) =>
            _links.Setup(l => l.FindUserAsync("microsoft", Issuer, ObjectId)).ReturnsAsync(user);

        private void EmailBelongsTo(User? user) =>
            _userRepository.Setup(r => r.GetUserByEmailAsync(Email)).ReturnsAsync(user!);

        private void SignupOn()
        {
            _resourceRepository.Setup(r => r.GetTenantConfigurationAsync())
                .ReturnsAsync(new IamTenantConfiguration { IsSSoSignUpEnabled = true });
            _userRepository.Setup(r => r.CreateUserAsync(It.IsAny<User>()))
                .Callback<User>(u => _createdUser = u)
                .ReturnsAsync(true);
        }

        private static User CreatedBySsoFrom(string objectId) => new()
        {
            ItemId = "u-sso",
            Email = Email,
            Active = true,
            Platform = "microsoft",
            ProvisioningSource = UserProvisioningSource.Social,
            Attributes = new Dictionary<string, object> { { "ExternalProviderUserId", objectId } }
        };

        // ---------- the link wins ----------

        [Fact]
        public async Task LinkedIdentity_SignsInItsAccount_WithoutLookingAtTheEmail()
        {
            var linked = new User { ItemId = "u-linked", Email = "renamed@acme.com", Active = true };
            LinkedTo(linked);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(linked);
            _userRepository.Verify(r => r.GetUserByEmailAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task LinkedIdentity_BeatsAnotherAccountHoldingTheEmail()
        {
            var linked = new User { ItemId = "u-linked", Active = true };
            LinkedTo(linked);
            EmailBelongsTo(new User { ItemId = "u-email-owner", Email = Email, Active = true });

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.User!.ItemId.Should().Be("u-linked");
        }

        // ---------- an unlinked account with the email ----------

        [Fact]
        public async Task UnlinkedAccountForTheEmail_IsNotSignedIn_ItMustBeProven()
        {
            LinkedTo(null);
            var owner = new User { ItemId = "u-owner", Email = Email, Active = true, Password = "hash" };
            EmailBelongsTo(owner);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
            _userRepository.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
        }

        [Fact]
        public async Task RuleB_AccountCreatedFromThisIdentity_IsLinkedAndSignedIn()
        {
            LinkedTo(null);
            var created = CreatedBySsoFrom(ObjectId);
            EmailBelongsTo(created);
            _links.Setup(l => l.AddAsync("u-sso", It.IsAny<ExternalIdentity>())).ReturnsAsync(true);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(created);
            _links.Verify(l => l.AddAsync("u-sso", It.Is<ExternalIdentity>(e =>
                e.Provider == "microsoft" && e.Issuer == Issuer && e.ProviderUserId == ObjectId)), Times.Once);
        }

        [Fact]
        public async Task RuleB_DifferentObjectId_MustBeProven()
        {
            LinkedTo(null);
            EmailBelongsTo(CreatedBySsoFrom("someone-else"));

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task RuleB_LegacyExternalIdentityEntry_IsNoProof()
        {
            LinkedTo(null);
            var legacy = new User
            {
                ItemId = "u-legacy",
                Email = Email,
                Active = true,
                ExternalIdentities = [new ExternalIdentity { Provider = "microsoft", Issuer = "microsoft", ProviderUserId = ObjectId }]
            };
            EmailBelongsTo(legacy);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
        }

        [Fact]
        public async Task RuleB_AccountNotMadeBySocialSignup_MustBeProven()
        {
            LinkedTo(null);
            var manual = CreatedBySsoFrom(ObjectId);
            manual.ProvisioningSource = UserProvisioningSource.Manual;
            EmailBelongsTo(manual);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
        }

        [Fact]
        public async Task RuleB_LinkWriteFails_TheSignInFails()
        {
            LinkedTo(null);
            EmailBelongsTo(CreatedBySsoFrom(ObjectId));
            _links.Setup(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>())).ReturnsAsync(false);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.Failed);
        }

        [Fact]
        public async Task InactiveAccountForTheEmail_IsHandedBack_ForTheCallerToRefuseAsBefore()
        {
            LinkedTo(null);
            var inactive = new User { ItemId = "u-off", Email = Email, Active = false };
            EmailBelongsTo(inactive);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User!.Active.Should().BeFalse();
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task UnverifiedMicrosoftIdentity_IsRefused()
        {
            var result = await Create().ResolveOrProvisionAsync(Microsoft(issuer: null), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.Failed);
            _userRepository.Verify(r => r.GetUserByEmailAsync(It.IsAny<string>()), Times.Never);
        }

        // ---------- preview writes nothing ----------

        [Fact]
        public async Task Preview_UnlinkedAccount_AnswersLinkRequired()
        {
            LinkedTo(null);
            var owner = new User { ItemId = "u-owner", Email = Email, Active = true };
            EmailBelongsTo(owner);

            var preview = await Create().PreviewAsync(Microsoft(), "microsoft");

            preview.Outcome.Should().Be(SsoSignupPreviewOutcome.LinkRequired);
            preview.ExistingUser.Should().BeSameAs(owner);
        }

        [Fact]
        public async Task Preview_RuleB_AnswersExistingUser_WithoutLinking()
        {
            LinkedTo(null);
            EmailBelongsTo(CreatedBySsoFrom(ObjectId));

            var preview = await Create().PreviewAsync(Microsoft(), "microsoft");

            preview.Outcome.Should().Be(SsoSignupPreviewOutcome.ExistingUser);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Preview_UsesThePlatform_WhenNoProviderIsGiven()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            var user = Microsoft();
            user.Platform = "microsoft";

            var preview = await Create().PreviewAsync(user);

            preview.Outcome.Should().Be(SsoSignupPreviewOutcome.LinkRequired);
        }

        // ---------- a new account is linked from its first moment ----------

        [Fact]
        public async Task NewAccount_IsCreatedWithTheLink()
        {
            LinkedTo(null);
            EmailBelongsTo(null);
            SignupOn();

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.Provisioned);
            _createdUser!.ExternalIdentities.Should().ContainSingle(e =>
                e.Provider == "microsoft" && e.Issuer == Issuer && e.ProviderUserId == ObjectId);
            _createdUser.Attributes["ExternalProviderUserId"].Should().Be(ObjectId);
        }

        [Fact]
        public async Task AccountAppearingWhileCreating_IsNotSignedIn_UnlessLinked()
        {
            LinkedTo(null);
            SignupOn();
            var appeared = new User { ItemId = "u-raced", Email = Email, Active = true };
            // Empty for the first lookup, then the account another request just made.
            _userRepository.SetupSequence(r => r.GetUserByEmailAsync(Email))
                .ReturnsAsync((User?)null!)
                .ReturnsAsync(appeared);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.User.Should().BeSameAs(appeared);
            _userRepository.Verify(r => r.CreateUserAsync(It.IsAny<User>()), Times.Never);
        }

        // ---------- Google keeps matching by email ----------

        [Fact]
        public async Task Google_StillMatchesByEmail_AndNeverTouchesLinks()
        {
            var existing = new User { ItemId = "u-google", Email = Email, Active = true };
            EmailBelongsTo(existing);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(issuer: null), "google");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(existing);
            _links.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task Google_NewAccount_GetsNoLink()
        {
            EmailBelongsTo(null);
            SignupOn();

            await Create().ResolveOrProvisionAsync(Microsoft(issuer: Issuer), "google");

            _createdUser!.ExternalIdentities.Should().BeEmpty();
        }
    }

    public class ExternalIdentityLinkPolicyTests
    {
        [Theory]
        [InlineData("microsoft", true)]
        [InlineData(" Microsoft ", true)]
        [InlineData("google", false)]
        [InlineData(null, false)]
        public void OnlyMicrosoftUsesLinkedIdentity(string? provider, bool expected) =>
            ExternalIdentityLinkPolicy.UsesLinkedIdentity(provider).Should().Be(expected);

        [Fact]
        public void IdentityOf_NeedsAVerifiedIssuerAndAnObjectId()
        {
            ExternalIdentityLinkPolicy.IdentityOf(new BYOSsoUserData { ExternalProviderUserId = "o", ExternalIssuer = null }, "microsoft").Should().BeNull();
            ExternalIdentityLinkPolicy.IdentityOf(new BYOSsoUserData { ExternalProviderUserId = "", ExternalIssuer = "iss" }, "microsoft").Should().BeNull();

            var identity = ExternalIdentityLinkPolicy.IdentityOf(new BYOSsoUserData { ExternalProviderUserId = "o", ExternalIssuer = "iss" }, "Microsoft");

            identity!.Provider.Should().Be("microsoft");
            identity.Issuer.Should().Be("iss");
            identity.ProviderUserId.Should().Be("o");
        }

        [Fact]
        public void TheGoogleDataClass_CarriesNoIssuer()
        {
            IExternalUserData google = new GoogleUserData();
            google.ExternalIssuer = "set-attempt";

            google.ExternalIssuer.Should().BeNull("only providers verified by IAM carry an issuer");
        }
    }
}
