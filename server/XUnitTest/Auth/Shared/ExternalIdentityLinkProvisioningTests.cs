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
    /// by the email alone, and an account holds one identity per provider. An account already linked to a different
    /// identity refuses everyone else, even the identity it was created from. An unlinked account that SSO sign-up created
    /// is linked without asking only to the identity it was created from (rule b) and refuses any other. Otherwise, on
    /// IAM's hosted pages the account must be proven first; an app's own form cannot ask, so it links the first identity
    /// by email (trust on first use), and refuses a token whose xms_edov is false.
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
            new SsoSignupGates(new SignupOrganizationResolver(_resourceRepository.Object), XUnitTest.IamTests.Users.EmailPolicyStub.Blocking().Object),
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
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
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

        // ---------- "Confirm it's you" switched off for the hosted pages too (the setting's off position): first link by
        // email, the pin refuses others ----------

        private SsoUserProvisioningService CreateProofOff() => new(
            NullLogger<SsoUserProvisioningService>.Instance,
            _userRepository.Object,
            _resourceMutation.Object,
            _resourceRepository.Object,
            new SsoSignupGates(new SignupOrganizationResolver(_resourceRepository.Object), XUnitTest.IamTests.Users.EmailPolicyStub.Blocking().Object),
            _links.Object,
            new SsoAccountLinkSettings { RequireProof = false });

        [Fact]
        public async Task ProofOff_FirstLink_IsMadeByEmail_AndSignsIn()
        {
            LinkedTo(null);
            var owner = new User { ItemId = "u-owner", Email = Email, Active = true };
            EmailBelongsTo(owner);
            _links.Setup(l => l.AddAsync("u-owner", It.IsAny<ExternalIdentity>())).ReturnsAsync(true);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            _links.Verify(l => l.AddAsync("u-owner", It.Is<ExternalIdentity>(e => e.Issuer == Issuer && e.ProviderUserId == ObjectId)), Times.Once);
        }

        [Fact]
        public async Task ProofOff_AccountPinnedToADifferentIdentity_IsRefused_AndNothingIsLinked()
        {
            LinkedTo(null);
            var owner = new User
            {
                ItemId = "u-owner", Email = Email, Active = true,
                ExternalIdentities = [new ExternalIdentity { Provider = "microsoft", Issuer = "https://login.microsoftonline.com/other-dir/v2.0", ProviderUserId = "oid-owner" }]
            };
            EmailBelongsTo(owner);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task ProofOff_PinOnADuplicateRecordWithTheSameEmail_IsRefusedToo()
        {
            // The email lookup returned an unpinned duplicate; the pin sits on another record with the same email.
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-duplicate", Email = Email, Active = true });
            _links.Setup(l => l.HasVerifiedLinkAsync("u-duplicate", Email, "microsoft")).ReturnsAsync(true);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task ProofOff_LegacyEntry_IsNoPin_TheFirstRealLinkIsMade()
        {
            LinkedTo(null);
            EmailBelongsTo(new User
            {
                ItemId = "u-owner", Email = Email, Active = true,
                ExternalIdentities = [new ExternalIdentity { Provider = "microsoft", Issuer = "microsoft", ProviderUserId = "caller-id" }]
            });
            _links.Setup(l => l.AddAsync("u-owner", It.IsAny<ExternalIdentity>())).ReturnsAsync(true);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
        }

        [Fact]
        public async Task ProofOff_EmailDomainNotVerifiedByMicrosoft_IsRefused()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            var spoofed = new MicrosoftUserData
            {
                Email = Email, ExternalProviderUserId = ObjectId, ExternalIssuer = Issuer, EmailDomainVerified = false
            };

            var result = await CreateProofOff().ResolveOrProvisionAsync(spoofed, "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.EmailDomainNotVerified);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task ProofOff_Preview_UnlinkedAccount_IsALogIn_AndWritesNothing()
        {
            // The hosted callback previews first: with proof off an unlinked account is not paused, and the preview
            // itself never links (the resolve that follows does).
            LinkedTo(null);
            var owner = new User { ItemId = "u-owner", Email = Email, Active = true };
            EmailBelongsTo(owner);

            var preview = await CreateProofOff().PreviewAsync(Microsoft(), "microsoft");

            preview.Outcome.Should().Be(SsoSignupPreviewOutcome.ExistingUser);
            preview.ExistingUser.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task ProofOff_Preview_PinnedAccount_AnswersLinkRequired_SoTheHostedPageAsksForTheCode()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            _links.Setup(l => l.HasVerifiedLinkAsync("u-owner", Email, "microsoft")).ReturnsAsync(true);

            var preview = await CreateProofOff().PreviewAsync(Microsoft(), "microsoft");

            preview.Outcome.Should().Be(SsoSignupPreviewOutcome.LinkRequired);
        }

        [Fact]
        public async Task ProofOff_FirstLinkWriteFails_TheSignInFails()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            _links.Setup(l => l.AddAsync("u-owner", It.IsAny<ExternalIdentity>())).ReturnsAsync(false);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.Failed);
        }

        [Fact]
        public async Task ProofOn_FirstLink_StillAsksForProof()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            var service = new SsoUserProvisioningService(
                NullLogger<SsoUserProvisioningService>.Instance,
                _userRepository.Object,
                _resourceMutation.Object,
                _resourceRepository.Object,
                new SsoSignupGates(new SignupOrganizationResolver(_resourceRepository.Object), XUnitTest.IamTests.Users.EmailPolicyStub.Blocking().Object),
                _links.Object,
                new SsoAccountLinkSettings { RequireProof = true });

            var result = await service.ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.ProofRequired);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public void TheSettings_DefaultToProof_WhenNothingSwitchesItOff()
        {
            new SsoAccountLinkSettings().RequireProof.Should().BeTrue();
        }

        [Fact]
        public async Task ProofOff_PinnedAccountAppearingWhileCreating_IsRefused_WithTheReason()
        {
            LinkedTo(null);
            SignupOn();
            var appeared = new User { ItemId = "u-raced", Email = Email, Active = true };
            _userRepository.SetupSequence(r => r.GetUserByEmailAsync(Email))
                .ReturnsAsync((User?)null!)
                .ReturnsAsync(appeared);
            _links.Setup(l => l.HasVerifiedLinkAsync("u-raced", Email, "microsoft")).ReturnsAsync(true);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            result.User.Should().BeSameAs(appeared);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task ProofOff_InactiveAccount_IsHandedBack_NeverLinked()
        {
            LinkedTo(null);
            var inactive = new User { ItemId = "u-off", Email = Email, Active = false };
            EmailBelongsTo(inactive);

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(inactive);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        // ---------- an app's own form (embedded): never asked to prove, whatever the hosted pages do ----------

        private void FirstLinkWrites(string userId, bool succeeds = true) =>
            _links.Setup(l => l.AddAsync(userId, It.IsAny<ExternalIdentity>())).ReturnsAsync(succeeds);

        [Fact]
        public async Task Embedded_FirstLink_IsMadeByEmail_EvenWhileTheHostedPagesAskForProof()
        {
            LinkedTo(null);
            var owner = new User { ItemId = "u-owner", Email = Email, Active = true };
            EmailBelongsTo(owner);
            FirstLinkWrites("u-owner");

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync("u-owner", It.Is<ExternalIdentity>(e =>
                e.Provider == "microsoft" && e.Issuer == Issuer && e.ProviderUserId == ObjectId)), Times.Once);
        }

        [Fact]
        public async Task TheSameFirstSignIn_HostedAsksForTheCode_TheAppsOwnFormLinksByEmail()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            FirstLinkWrites("u-owner");
            var service = Create();

            var hosted = await service.ResolveOrProvisionAsync(Microsoft(), "microsoft");
            hosted.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            hosted.LinkBlock.Should().Be(SsoLinkBlock.ProofRequired);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);

            var embedded = await service.ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");
            embedded.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            _links.Verify(l => l.AddAsync("u-owner", It.IsAny<ExternalIdentity>()), Times.Once);
        }

        [Fact]
        public async Task Hosted_SignUpConfirmation_AsksForTheCodeToo()
        {
            // The "Ask first" page resolves with the organization name the person chose; it is a hosted page as well.
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft", "Acme Labs");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.ProofRequired);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_AccountPinnedToADifferentIdentity_IsStillRefused_WithTheReason()
        {
            LinkedTo(null);
            var owner = new User
            {
                ItemId = "u-owner", Email = Email, Active = true,
                ExternalIdentities = [new ExternalIdentity { Provider = "microsoft", Issuer = "https://login.microsoftonline.com/other-dir/v2.0", ProviderUserId = "oid-owner" }]
            };
            EmailBelongsTo(owner);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_PinOnADuplicateRecordWithTheSameEmail_IsStillRefused()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-duplicate", Email = Email, Active = true });
            _links.Setup(l => l.HasVerifiedLinkAsync("u-duplicate", Email, "microsoft")).ReturnsAsync(true);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_EmailDomainNotVerifiedByMicrosoft_IsStillRefused()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            var spoofed = new MicrosoftUserData
            {
                Email = Email, ExternalProviderUserId = ObjectId, ExternalIssuer = Issuer, EmailDomainVerified = false
            };

            var result = await Create().ResolveOrProvisionEmbeddedAsync(spoofed, "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.EmailDomainNotVerified);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_LinkedIdentity_SignsInItsAccount_WithoutLookingAtTheEmail()
        {
            var linked = new User { ItemId = "u-linked", Email = "renamed@acme.com", Active = true };
            LinkedTo(linked);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(linked);
            _userRepository.Verify(r => r.GetUserByEmailAsync(It.IsAny<string>()), Times.Never);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_FirstLinkWriteFails_TheSignInFails()
        {
            LinkedTo(null);
            EmailBelongsTo(new User { ItemId = "u-owner", Email = Email, Active = true });
            FirstLinkWrites("u-owner", succeeds: false);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.Failed);
        }

        [Fact]
        public async Task Embedded_InactiveAccount_IsHandedBack_NeverLinked()
        {
            LinkedTo(null);
            var inactive = new User { ItemId = "u-off", Email = Email, Active = false };
            EmailBelongsTo(inactive);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(inactive);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_UnpinnedAccountAppearingWhileCreating_IsLinkedByEmail()
        {
            LinkedTo(null);
            SignupOn();
            var appeared = new User { ItemId = "u-raced", Email = Email, Active = true };
            _userRepository.SetupSequence(r => r.GetUserByEmailAsync(Email))
                .ReturnsAsync((User?)null!)
                .ReturnsAsync(appeared);
            FirstLinkWrites("u-raced");

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(appeared);
            _links.Verify(l => l.AddAsync("u-raced", It.IsAny<ExternalIdentity>()), Times.Once);
        }

        [Fact]
        public async Task Hosted_UnpinnedAccountAppearingWhileCreating_AsksForTheCode()
        {
            LinkedTo(null);
            SignupOn();
            var appeared = new User { ItemId = "u-raced", Email = Email, Active = true };
            _userRepository.SetupSequence(r => r.GetUserByEmailAsync(Email))
                .ReturnsAsync((User?)null!)
                .ReturnsAsync(appeared);

            var result = await Create().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.ProofRequired);
            result.User.Should().BeSameAs(appeared);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_NewEmail_IsStillSignedUp_WhenTheTenantAllowsIt()
        {
            LinkedTo(null);
            EmailBelongsTo(null);
            SignupOn();

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.Provisioned);
            _createdUser!.Email.Should().Be(Email);
            _createdUser.ExternalIdentities.Should().ContainSingle(e =>
                e.Provider == "microsoft" && e.Issuer == Issuer && e.ProviderUserId == ObjectId);
        }

        [Fact]
        public async Task Embedded_ProviderWithoutLinkedIdentities_StillSignsInByEmail_AsBefore()
        {
            var owner = new User { ItemId = "u-owner", Email = Email, Active = true };
            EmailBelongsTo(owner);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(issuer: null), "google");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.FindUserAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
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

        // ---------- one identity per account: the identity sign-up saved counts until a link exists ----------

        private const string OwnerObjectId = "oid-owner";
        private const string AttackerIssuer = "https://login.microsoftonline.com/attacker-dir/v2.0";

        private static ExternalIdentity VerifiedLink(string issuer, string objectId) =>
            new() { Provider = "microsoft", Issuer = issuer, ProviderUserId = objectId, LinkedAtUtc = DateTime.UtcNow };

        [Fact]
        public async Task Embedded_AccountCreatedFromADifferentIdentity_IsRefused_EvenWithNoLinkYet()
        {
            // 2026-12-09 on dev: another directory set the owner's email as its user's mail and signed in on an app's own
            // form while the owner's account had no link. Sign-up had saved the owner's identity; it must keep others out.
            LinkedTo(null);
            var owner = CreatedBySsoFrom(OwnerObjectId);
            EmailBelongsTo(owner);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task ProofOff_AccountCreatedFromADifferentIdentity_IsRefused()
        {
            LinkedTo(null);
            EmailBelongsTo(CreatedBySsoFrom(OwnerObjectId));

            var result = await CreateProofOff().ResolveOrProvisionAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task Embedded_TheIdentityTheAccountWasCreatedFrom_IsStillLinkedWithoutAsking()
        {
            LinkedTo(null);
            var owner = CreatedBySsoFrom(ObjectId);
            EmailBelongsTo(owner);
            FirstLinkWrites("u-sso");

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            result.User.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync("u-sso", It.Is<ExternalIdentity>(e => e.Issuer == Issuer && e.ProviderUserId == ObjectId)), Times.Once);
        }

        [Fact]
        public async Task OwnersOwnIdentity_FindingAnotherIdentityLinked_IsRefused_NeverAddedAsASecond()
        {
            // An attacker's directory got linked first (here: a password-free SSO account linked by email before this
            // fix). The identity the account was created from comes back: it must not become a second link. Refusing
            // is how the owner finds out; on the hosted page their email code then replaces the attacker's link.
            LinkedTo(null);
            var owner = CreatedBySsoFrom(ObjectId);
            owner.ExternalIdentities = [VerifiedLink(AttackerIssuer, "oid-attacker")];
            EmailBelongsTo(owner);
            FirstLinkWrites("u-sso");
            var service = Create();

            var hosted = await service.ResolveOrProvisionAsync(Microsoft(), "microsoft");
            var embedded = await service.ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            hosted.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            hosted.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            hosted.User.Should().BeSameAs(owner);
            embedded.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            embedded.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task OwnersOwnIdentity_PinOnADuplicateRecordWithTheSameEmail_IsRefusedToo()
        {
            LinkedTo(null);
            EmailBelongsTo(CreatedBySsoFrom(ObjectId));
            _links.Setup(l => l.HasVerifiedLinkAsync("u-sso", Email, "microsoft")).ReturnsAsync(true);

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            result.LinkBlock.Should().Be(SsoLinkBlock.OtherIdentityConnected);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
        }

        [Fact]
        public async Task TodaysSequence_TheOtherDirectoryIsRefused_TheOwnerGetsTheOnlyLink()
        {
            LinkedTo(null);
            var owner = CreatedBySsoFrom(OwnerObjectId);
            EmailBelongsTo(owner);
            FirstLinkWrites("u-sso");
            var service = Create();

            var attacker = await service.ResolveOrProvisionEmbeddedAsync(Microsoft(issuer: AttackerIssuer, objectId: "oid-attacker"), "microsoft");
            var ownerSignIn = await service.ResolveOrProvisionAsync(Microsoft(objectId: OwnerObjectId), "microsoft");

            attacker.Outcome.Should().Be(SsoProvisioningOutcome.LinkRequired);
            ownerSignIn.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            _links.Verify(l => l.AddAsync("u-sso", It.Is<ExternalIdentity>(e => e.ProviderUserId == "oid-attacker")), Times.Never);
            _links.Verify(l => l.AddAsync("u-sso", It.Is<ExternalIdentity>(e => e.ProviderUserId == OwnerObjectId)), Times.Once);
        }

        [Fact]
        public async Task AccountCreatedThroughGoogle_ItsSavedGoogleId_IsNotComparedWithMicrosoft()
        {
            // The same attribute holds a Google id for Google-made accounts; it says nothing about Microsoft identities.
            LinkedTo(null);
            var googleMade = new User
            {
                ItemId = "u-google", Email = Email, Active = true, Platform = "google",
                ProvisioningSource = UserProvisioningSource.Social,
                Attributes = new Dictionary<string, object> { { "ExternalProviderUserId", "google-sub" } }
            };
            EmailBelongsTo(googleMade);
            FirstLinkWrites("u-google");

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            _links.Verify(l => l.AddAsync("u-google", It.IsAny<ExternalIdentity>()), Times.Once);
        }

        [Fact]
        public async Task BlankSavedIdentity_IsNoSavedIdentity()
        {
            LinkedTo(null);
            var owner = CreatedBySsoFrom("  ");
            EmailBelongsTo(owner);
            FirstLinkWrites("u-sso");

            var result = await Create().ResolveOrProvisionEmbeddedAsync(Microsoft(), "microsoft");

            result.Outcome.Should().Be(SsoProvisioningOutcome.ExistingUser);
            _links.Verify(l => l.AddAsync("u-sso", It.IsAny<ExternalIdentity>()), Times.Once);
        }

        [Fact]
        public async Task Preview_AccountCreatedFromADifferentIdentity_AnswersLinkRequired()
        {
            LinkedTo(null);
            var owner = CreatedBySsoFrom(OwnerObjectId);
            EmailBelongsTo(owner);

            var preview = await CreateProofOff().PreviewAsync(Microsoft(), "microsoft");

            preview.Outcome.Should().Be(SsoSignupPreviewOutcome.LinkRequired);
            preview.ExistingUser.Should().BeSameAs(owner);
            _links.Verify(l => l.AddAsync(It.IsAny<string>(), It.IsAny<ExternalIdentity>()), Times.Never);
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

        private static User SignedUpVia(string platform, UserProvisioningSource source, object? savedId) => new()
        {
            Platform = platform,
            ProvisioningSource = source,
            Attributes = savedId == null ? null! : new Dictionary<string, object> { { "ExternalProviderUserId", savedId } }
        };

        [Fact]
        public void SignUpIdentityOf_IsTheSavedId_OnlyForThisProvidersSocialSignUp()
        {
            ExternalIdentityLinkPolicy.SignUpIdentityOf(SignedUpVia("microsoft", UserProvisioningSource.Social, " oid-1 "), "microsoft")
                .Should().Be("oid-1");
            ExternalIdentityLinkPolicy.SignUpIdentityOf(SignedUpVia("Microsoft", UserProvisioningSource.Social, "oid-1"), "microsoft")
                .Should().Be("oid-1");

            ExternalIdentityLinkPolicy.SignUpIdentityOf(SignedUpVia("google", UserProvisioningSource.Social, "sub-1"), "microsoft").Should().BeNull();
            ExternalIdentityLinkPolicy.SignUpIdentityOf(SignedUpVia("microsoft", UserProvisioningSource.Manual, "oid-1"), "microsoft").Should().BeNull();
            ExternalIdentityLinkPolicy.SignUpIdentityOf(SignedUpVia("microsoft", UserProvisioningSource.Social, "  "), "microsoft").Should().BeNull();
            ExternalIdentityLinkPolicy.SignUpIdentityOf(SignedUpVia("microsoft", UserProvisioningSource.Social, null), "microsoft").Should().BeNull();
        }

        [Fact]
        public void WasCreatedFromThisIdentity_ComparesTheSavedId_IgnoringCaseAndSpaces()
        {
            var user = SignedUpVia("microsoft", UserProvisioningSource.Social, "OID-1");

            ExternalIdentityLinkPolicy.WasCreatedFromThisIdentity(user, "microsoft", " oid-1").Should().BeTrue();
            ExternalIdentityLinkPolicy.WasCreatedFromThisIdentity(user, "microsoft", "oid-2").Should().BeFalse();
            ExternalIdentityLinkPolicy.WasCreatedFromThisIdentity(user, "microsoft", "").Should().BeFalse();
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
