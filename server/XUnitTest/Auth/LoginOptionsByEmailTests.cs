using System.Text.Json;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Authentication.LoginPolicies;
using Authentication.DomainService.Authentication.RequestModel;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.TestDoubles;

namespace XUnitTest.Auth
{
    /// <summary>
    /// <c>POST auth/login-options/by-email</c> (<see cref="AuthenticationService.GetLoginOptionsByEmailAsync"/>),
    /// spec #753 §6.3: H5-H8, C7-C12, C21, C24/P1. Every dependency is a strict mock, so any read the lookup
    /// is not allowed to make (a user read, a cache call, a second policy read) fails the test. The service
    /// has no user repository at all; the cache is asserted untouched on every path.
    /// </summary>
    public class LoginOptionsByEmailTests : IDisposable
    {
        private readonly Mock<IAuthenticationRepository> _repo = new(MockBehavior.Strict);
        private readonly Mock<ICacheClient> _cache = new(MockBehavior.Strict);
        private readonly Mock<ILoginPolicyService> _policy = new(MockBehavior.Strict);
        private readonly Mock<IAuthenticationDomainService> _domain = new(MockBehavior.Strict);
        private readonly Mock<IAuthSessionFacade> _session = new(MockBehavior.Strict);
        private readonly Mock<ITenants> _tenants = new(MockBehavior.Strict);
        private readonly Mock<IUserActivityDispatcher> _activity = new(MockBehavior.Strict);
        private readonly Mock<IRefreshTokenRepository> _refresh = new(MockBehavior.Strict);
        private readonly CapturingLogger<AuthenticationService> _logger = new();

        private const string Domain = "selisegroup.com";

        /// <summary>What ASP.NET writes on the wire (camelCase, nulls kept).</summary>
        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private const string InvalidRequestBody =
            "{\"error\":\"invalid_request\",\"error_description\":\"Send exactly one of email or domain with a valid domain, and at most one of client_id or oidcClientId.\"}";

        private const string InvalidClientBody =
            "{\"error\":\"invalid_client\",\"error_description\":\"The named OIDC client is unknown or inactive.\"}";

        private const string PasswordBody = "{\"method\":\"password\",\"providers\":[]}";

        public LoginOptionsByEmailTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: null, impersonated: false,
                isAuthenticated: false, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
                userName: null, phoneNumber: null, displayName: null, oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private AuthenticationService Create() =>
            new(_logger, _cache.Object, _repo.Object, _domain.Object, _session.Object, _tenants.Object,
                _activity.Object, _refresh.Object, _policy.Object, new Mock<IHttpClientFactory>().Object);

        private static IdentityProvider Entry(string itemId, string provider, string displayName, string clientId) => new()
        {
            ItemId = itemId,
            Provider = provider,
            ProviderType = "social",
            ClientId = clientId,
            ClientSecret = "s",
            TokenEndpointAuthMethod = "client_secret_post",
            DisplayName = displayName,
            IsActive = true,
            AuthorizationUrl = "https://provider.example.com/authorize",
            RedirectUris = new List<string> { "https://app.example.com/cb" }
        };

        private static readonly IdentityProvider MsA = Entry("ms-a-id", "microsoft", "Selise HQ", "ms-a");
        private static readonly IdentityProvider MsB = Entry("ms-b-id", "microsoft", "Selise CH", "ms-b");
        private static readonly IdentityProvider Google = Entry("google-id", "google", "Google", "google-c");

        private static LoginOptionsByPlace Places(IReadOnlyList<IdentityProvider> embedded, IReadOnlyList<IdentityProvider> oidc, bool password = true) =>
            new(Embedded: new LoginOptions(password, embedded.Count > 0, embedded), Oidc: new LoginOptions(password, oidc.Count > 0, oidc));

        private void PolicyAnswers(OidcClientRegistration? client, LoginOptionsByPlace places) =>
            _policy.Setup(p => p.GetOptionsByPlaceAsync(client)).ReturnsAsync(places);

        private void DomainsMatch(IEnumerable<string> expectedIds, string domain, params string[] matching) =>
            _repo.Setup(r => r.GetIdentityProviderIdsWithDomainAsync(
                    It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(expectedIds)), domain))
                .ReturnsAsync(new HashSet<string>(matching));

        private static string Web(IActionResult result) =>
            JsonSerializer.Serialize(result.Should().BeAssignableTo<ObjectResult>().Subject.Value, WebJson);

        private static string Plain(IActionResult result) =>
            JsonSerializer.Serialize(result.Should().BeAssignableTo<ObjectResult>().Subject.Value);

        private static int? Status(IActionResult result) => ((ObjectResult)result).StatusCode;

        private void NothingElseCalled()
        {
            _repo.VerifyNoOtherCalls();
            _cache.VerifyNoOtherCalls();
            _policy.VerifyNoOtherCalls();
            _domain.VerifyNoOtherCalls();
            _session.VerifyNoOtherCalls();
            _tenants.VerifyNoOtherCalls();
            _activity.VerifyNoOtherCalls();
            _refresh.VerifyNoOtherCalls();
        }

        // ---------- H5: one match ----------

        [Fact]
        public async Task H5_OneAllowedEntryCarriesTheDomain_ReturnsProviderWithItsSsoInfoItem()
        {
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            result.Should().BeOfType<OkObjectResult>();
            const string expected =
                "{\"method\":\"provider\",\"providers\":[{\"provider\":\"microsoft\",\"displayName\":\"Selise HQ\",\"icon\":\"microsoft\",\"clientId\":\"ms-a\"}]}";
            Web(result).Should().Be(expected);
            // Property names are lower-case by themselves, not only through the web naming policy.
            Plain(result).Should().Be(expected);
        }

        [Fact]
        public async Task H5_TheDomainFieldWorksLikeAnEmail()
        {
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id");

            var byDomain = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Domain = Domain });
            var byEmail = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            Web(byDomain).Should().Be(Web(byEmail));
            Web(byDomain).Should().StartWith("{\"method\":\"provider\"");
        }

        [Theory]
        [InlineData("Jdoe@SeliseGroup.COM")]
        [InlineData("  jdoe@selisegroup.com.  ")]
        [InlineData("a@b@selisegroup.com")]
        [InlineData("\"odd@local\"@selisegroup.com")]
        public async Task H5_TheDomainIsTakenAfterTheLastAt_AndNormalised(string email)
        {
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = email });

            Web(result).Should().StartWith("{\"method\":\"provider\"");
            _repo.Verify(r => r.GetIdentityProviderIdsWithDomainAsync(It.IsAny<IReadOnlyCollection<string>>(), Domain), Times.Once);
        }

        [Fact]
        public async Task H5_InternationalDomain_IsLookedUpInPunycode()
        {
            var entry = Entry("de-id", "google", "DE", "de-client");
            PolicyAnswers(null, Places([entry], []));
            DomainsMatch(["de-id"], "xn--mller-kva.de", "de-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@müller.de" });

            Web(result).Should().StartWith("{\"method\":\"provider\"");
        }

        // ---------- H6: several entries, ssoInfo order and items ----------

        [Fact]
        public async Task H6_SeveralEntriesIncludingTwoMicrosoft_ReturnsEachInAllowedOrder()
        {
            PolicyAnswers(null, Places([MsA, Google, MsB], []));
            // The set's own order must not matter: the allowed (oldest first) order wins.
            DomainsMatch(["ms-a-id", "google-id", "ms-b-id"], Domain, "ms-b-id", "google-id", "ms-a-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            Web(result).Should().Be(
                "{\"method\":\"provider\",\"providers\":[" +
                "{\"provider\":\"microsoft\",\"displayName\":\"Selise HQ\",\"icon\":\"microsoft\",\"clientId\":\"ms-a\"}," +
                "{\"provider\":\"google\",\"displayName\":\"Google\",\"icon\":\"google\",\"clientId\":\"google-c\"}," +
                "{\"provider\":\"microsoft\",\"displayName\":\"Selise CH\",\"icon\":\"microsoft\",\"clientId\":\"ms-b\"}]}");
        }

        public enum Target { None, ClientId, OidcClientId }

        /// <summary>
        /// H6/H7: for the same project and client, the lookup's items and order equal <c>login-options</c>' ssoInfo
        /// when every allowed entry carries the domain.
        /// </summary>
        [Theory]
        [InlineData(Target.None)]
        [InlineData(Target.ClientId)]
        [InlineData(Target.OidcClientId)]
        public async Task H6_H7_ItemsAndOrder_EqualLoginOptionsSsoInfo_ForTheSameTarget(Target target)
        {
            var client = new OidcClientRegistration { ItemId = "c-1", ClientId = "c-1", IsActive = true };
            if (target != Target.None)
                _repo.Setup(r => r.GetOidcClientRegistrationAsync("c-1")).ReturnsAsync(client);
            var places = Places(embedded: [Google, MsA], oidc: [MsB, MsA, Google]);
            PolicyAnswers(target == Target.None ? null : client, places);
            var expectedIds = (target == Target.ClientId ? places.Oidc : places.Embedded).Providers.Select(p => p.ItemId).ToList();
            DomainsMatch(expectedIds, Domain, "ms-a-id", "ms-b-id", "google-id");
            _repo.Setup(r => r.GetEmailFirstSignInStateAsync()).ReturnsAsync(new EmailFirstSignInState(false, false));
            var service = Create();

            var lookup = await service.GetLoginOptionsByEmailAsync(target switch
            {
                Target.ClientId => new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", ClientId = "c-1" },
                Target.OidcClientId => new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", OidcClientId = "c-1" },
                _ => new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" }
            });
            var options = target switch
            {
                Target.ClientId => await service.GetLoginOptionsAsync(oidcClientId: "c-1"),
                Target.OidcClientId => await service.GetLoginOptionsAsync(appClientId: "c-1"),
                _ => await service.GetLoginOptionsAsync()
            };

            var providers = JsonDocument.Parse(Web(lookup)).RootElement.GetProperty("providers").GetRawText();
            var ssoInfo = JsonDocument.Parse(Web(options)).RootElement.GetProperty("ssoInfo").GetRawText();
            providers.Should().Be(ssoInfo);
        }

        // ---------- H7: which place and client ----------

        [Fact]
        public async Task H7_ClientId_UsesTheIamLoginPagesOptionsForThatClient()
        {
            var hosted = new OidcClientRegistration { ItemId = "hosted-1", ClientId = "hosted-1", IsActive = true };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("hosted-1")).ReturnsAsync(hosted);
            PolicyAnswers(hosted, Places(embedded: [Google], oidc: [MsA]));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id", "google-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", ClientId = "hosted-1" });

            Web(result).Should().Contain("\"clientId\":\"ms-a\"").And.NotContain("google-c");
            _policy.Verify(p => p.GetOptionsByPlaceAsync(hosted), Times.Once);
            _repo.Verify(r => r.GetOidcClientRegistrationAsync("hosted-1"), Times.Once);
        }

        [Fact]
        public async Task H7_OidcClientId_UsesTheEmbeddedOptions_NarrowedByThatClient()
        {
            var app = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1", IsActive = true };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(app);
            PolicyAnswers(app, Places(embedded: [Google], oidc: [MsA]));
            DomainsMatch(["google-id"], Domain, "ms-a-id", "google-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", OidcClientId = "app-1" });

            Web(result).Should().Contain("\"clientId\":\"google-c\"").And.NotContain("ms-a");
            _policy.Verify(p => p.GetOptionsByPlaceAsync(app), Times.Once);
        }

        [Fact]
        public async Task H7_NeitherClient_UsesTheEmbeddedOptions_WithNoClient()
        {
            PolicyAnswers(null, Places(embedded: [Google], oidc: [MsA]));
            DomainsMatch(["google-id"], Domain, "ms-a-id", "google-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            Web(result).Should().Contain("\"clientId\":\"google-c\"").And.NotContain("ms-a");
            _policy.Verify(p => p.GetOptionsByPlaceAsync(null), Times.Once);
            _repo.Verify(r => r.GetOidcClientRegistrationAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task H7_ABlankSecondClientId_CountsAsAbsent()
        {
            var app = new OidcClientRegistration { ItemId = "app-1", ClientId = "app-1", IsActive = true };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("app-1")).ReturnsAsync(app);
            PolicyAnswers(app, Places(embedded: [Google], oidc: [MsA]));
            DomainsMatch(["google-id"], Domain, "google-id");

            var result = await Create().GetLoginOptionsByEmailAsync(
                new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", ClientId = "   ", OidcClientId = "app-1" });

            result.Should().BeOfType<OkObjectResult>();
            Web(result).Should().Contain("\"clientId\":\"google-c\"");
        }

        // ---------- H8: no match ----------

        [Fact]
        public async Task H8_NoAllowedEntryCarriesTheDomain_ReturnsPassword()
        {
            PolicyAnswers(null, Places([MsA, Google], []));
            DomainsMatch(["ms-a-id", "google-id"], Domain);

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            result.Should().BeOfType<OkObjectResult>();
            Web(result).Should().Be(PasswordBody);
            Plain(result).Should().Be(PasswordBody);
        }

        [Fact]
        public async Task H8_PasswordDisabled_AndNoMatch_StillAnswersPassword()
        {
            PolicyAnswers(null, Places([MsA], [], password: false));
            DomainsMatch(["ms-a-id"], Domain);

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Domain = Domain });

            Web(result).Should().Be(PasswordBody);
        }

        [Fact]
        public async Task H8_P1_NoAllowedProviders_AnswersPassword_WithoutADomainsQuery()
        {
            PolicyAnswers(null, Places([], [MsA]));

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            Web(result).Should().Be(PasswordBody);
            _policy.Verify(p => p.GetOptionsByPlaceAsync(null), Times.Once);
            NothingElseCalled();
        }

        [Fact]
        public async Task H8_ASubdomain_DoesNotMatchTheParentDomain()
        {
            PolicyAnswers(null, Places([MsA], []));
            // The query is for the exact normalised domain; a record holding only the parent does not answer it.
            DomainsMatch(["ms-a-id"], "mail.selisegroup.com");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@mail.selisegroup.com" });

            Web(result).Should().Be(PasswordBody);
            _repo.Verify(r => r.GetIdentityProviderIdsWithDomainAsync(It.IsAny<IReadOnlyCollection<string>>(), Domain), Times.Never);
        }

        // ---------- C7: only allowed entries ----------

        [Fact]
        public async Task C7_RecordsOfEntriesThatAreNotAllowed_AreNeverReturned()
        {
            // Inactive, policy-disallowed, deleted or leftover records may still match in the store.
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id", "inactive-google-id", "deleted-id", "other-client-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            var providers = JsonDocument.Parse(Web(result)).RootElement.GetProperty("providers");
            providers.GetArrayLength().Should().Be(1);
            providers[0].GetProperty("clientId").GetString().Should().Be("ms-a");
        }

        [Fact]
        public async Task C7_OnlyNotAllowedEntriesMatch_AnswersPassword()
        {
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "inactive-google-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            Web(result).Should().Be(PasswordBody);
        }

        // ---------- C8: every input failure, one generic 400, no I/O ----------

        public static TheoryData<string> InvalidRequests() => new(InvalidRequestCases.Keys);

        private static readonly Dictionary<string, LoginOptionsByEmailRequest?> InvalidRequestCases = new()
        {
            ["null body"] = null,
            ["empty object"] = new LoginOptionsByEmailRequest(),
            ["email and domain"] = new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", Domain = Domain },
            ["blank email and blank domain"] = new LoginOptionsByEmailRequest { Email = "  ", Domain = "" },
            ["only client ids"] = new LoginOptionsByEmailRequest { ClientId = "hosted-1" },
            ["email without @"] = new LoginOptionsByEmailRequest { Email = "jdoe" },
            ["email with empty domain"] = new LoginOptionsByEmailRequest { Email = "a@b@" },
            ["email ending in @"] = new LoginOptionsByEmailRequest { Email = "jdoe@" },
            ["wildcard domain"] = new LoginOptionsByEmailRequest { Domain = "*.x.com" },
            ["wildcard after @"] = new LoginOptionsByEmailRequest { Email = "jdoe@*.x.com" },
            ["single label domain"] = new LoginOptionsByEmailRequest { Email = "jdoe@localhost" },
            ["ip address"] = new LoginOptionsByEmailRequest { Domain = "10.0.0.1" },
            ["domain with port"] = new LoginOptionsByEmailRequest { Domain = "x.com:443" },
            ["domain with scheme"] = new LoginOptionsByEmailRequest { Domain = "https://x.com" },
            ["both client ids"] = new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", ClientId = "hosted-1", OidcClientId = "app-1" },
            ["both client ids with domain"] = new LoginOptionsByEmailRequest { Domain = Domain, ClientId = "x", OidcClientId = "y" },
        };

        [Theory]
        [MemberData(nameof(InvalidRequests))]
        public async Task C8_InvalidInput_ReturnsTheGenericInvalidRequest_WithoutAnyRead(string name)
        {
            var result = await Create().GetLoginOptionsByEmailAsync(InvalidRequestCases[name]);

            result.Should().BeOfType<BadRequestObjectResult>();
            Status(result).Should().Be(StatusCodes.Status400BadRequest);
            Web(result).Should().Be(InvalidRequestBody);
            NothingElseCalled();
        }

        [Fact]
        public async Task C8_ABlankEmail_CountsAsAbsent_SoTheDomainAloneIsValid()
        {
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "   ", Domain = Domain });

            result.Should().BeOfType<OkObjectResult>();
        }

        // ---------- C9: unknown or inactive client ----------

        public static TheoryData<bool, bool> UnknownClients() => new()
        {
            { true, false },  // client_id unknown
            { true, true },   // client_id inactive
            { false, false }, // oidcClientId unknown
            { false, true },  // oidcClientId inactive
        };

        [Theory]
        [MemberData(nameof(UnknownClients))]
        public async Task C9_UnknownOrInactiveClient_ReturnsInvalidClient_AndReadsNoProvider(bool clientIdField, bool exists)
        {
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("c-1")).ReturnsAsync(
                exists ? new OidcClientRegistration { ItemId = "c-1", ClientId = "c-1", IsActive = false } : null!);

            var result = await Create().GetLoginOptionsByEmailAsync(clientIdField
                ? new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", ClientId = "c-1" }
                : new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com", OidcClientId = "c-1" });

            result.Should().BeOfType<BadRequestObjectResult>();
            Web(result).Should().Be(InvalidClientBody);
            _repo.Verify(r => r.GetOidcClientRegistrationAsync("c-1"), Times.Once);
            NothingElseCalled();
        }

        // ---------- C10: byte-identical for every account of one domain ----------

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task C10_TwoEmailsOfOneDomain_GetByteIdenticalAnswers(bool match)
        {
            PolicyAnswers(null, Places([MsA, MsB], []));
            if (match)
                DomainsMatch(["ms-a-id", "ms-b-id"], Domain, "ms-a-id");
            else
                DomainsMatch(["ms-a-id", "ms-b-id"], Domain);

            var existing = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });
            var unknown = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "no.such.person@selisegroup.com" });

            existing.GetType().Should().Be(unknown.GetType());
            Status(existing).Should().Be(Status(unknown));
            Web(existing).Should().Be(Web(unknown));
            // No user read is possible: the service has no user repository, and every other call is accounted for.
            _policy.Verify(p => p.GetOptionsByPlaceAsync(null), Times.Exactly(2));
            _repo.Verify(r => r.GetIdentityProviderIdsWithDomainAsync(It.IsAny<IReadOnlyCollection<string>>(), Domain), Times.Exactly(2));
            NothingElseCalled();
        }

        // ---------- C11: never 429 ----------

        [Fact]
        public async Task C11_ManyQuickCalls_AreEachAnswered_NeverThrottled()
        {
            PolicyAnswers(null, Places([MsA], []));
            DomainsMatch(["ms-a-id"], Domain, "ms-a-id");
            var service = Create();

            var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
                service.GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = $"user{i}@selisegroup.com" })));

            results.Should().AllBeOfType<OkObjectResult>();
            results.Select(Status).Should().NotContain(StatusCodes.Status429TooManyRequests);
            results.Select(Web).Distinct().Should().ContainSingle();
            // Not governed by the email-first switch or the OIDC switch: neither is read.
            _repo.Verify(r => r.GetEmailFirstSignInStateAsync(), Times.Never);
        }

        // ---------- C12: only method and providers ----------

        [Fact]
        public async Task C12_TheAnswerHoldsOnlyMethodAndProviders_WithFourFieldsPerItem_AndNoDomains()
        {
            PolicyAnswers(null, Places([MsA, Google], []));
            DomainsMatch(["ms-a-id", "google-id"], Domain, "ms-a-id", "google-id");

            var result = await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe@selisegroup.com" });

            var json = Web(result);
            var root = JsonDocument.Parse(json).RootElement;
            root.EnumerateObject().Select(p => p.Name).Should().Equal("method", "providers");
            foreach (var item in root.GetProperty("providers").EnumerateArray())
                item.EnumerateObject().Select(p => p.Name).Should().Equal("provider", "displayName", "icon", "clientId");
            json.Should().NotContain("domain", "no domain list or domain field is ever returned");
            json.Should().NotContain("selisegroup");
            json.Should().NotContain("redirect");
        }

        // ---------- C24 / P1: work budget ----------

        [Fact]
        public async Task C24_P1_OnePolicyRead_OneDomainsQueryWithTheAllowedIdsAndNormalisedDomain_NoCache()
        {
            var hosted = new OidcClientRegistration { ItemId = "hosted-1", ClientId = "hosted-1", IsActive = true };
            _repo.Setup(r => r.GetOidcClientRegistrationAsync("hosted-1")).ReturnsAsync(hosted);
            PolicyAnswers(hosted, Places(embedded: [Google], oidc: [MsA, MsB]));
            DomainsMatch(["ms-a-id", "ms-b-id"], Domain, "ms-b-id");

            await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "Jdoe@SeliseGroup.com.", ClientId = "hosted-1" });

            _repo.Verify(r => r.GetOidcClientRegistrationAsync("hosted-1"), Times.Once);
            _policy.Verify(p => p.GetOptionsByPlaceAsync(hosted), Times.Once);
            _repo.Verify(r => r.GetIdentityProviderIdsWithDomainAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "ms-a-id", "ms-b-id" })), Domain), Times.Once);
            NothingElseCalled();
        }

        // ---------- C21: logging ----------

        [Fact]
        public async Task C21_TheDebugLine_HasTheDomainAndMatchCount_NeverTheEmailOrLocalPart()
        {
            PolicyAnswers(null, Places([MsA, MsB], []));
            DomainsMatch(["ms-a-id", "ms-b-id"], Domain, "ms-a-id", "ms-b-id");

            await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe.private+tag@selisegroup.com" });

            var line = _logger.Entries.Should().ContainSingle(e => e.Message.Contains("Login options by email")).Subject;
            line.Level.Should().Be(LogLevel.Debug);
            line.Message.Should().Be("Login options by email for domain selisegroup.com: 2 match(es)");
            _logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text =>
            {
                text.Should().NotContain("jdoe");
                text.Should().NotContain("private");
                text.Should().NotContain("jdoe.private+tag@selisegroup.com");
            });
        }

        [Fact]
        public async Task C21_ARefusedLookup_LogsNoEmail()
        {
            await Create().GetLoginOptionsByEmailAsync(new LoginOptionsByEmailRequest { Email = "jdoe.private@*.x.com" });

            _logger.Entries.Select(e => e.AllText).Should().AllSatisfy(text => text.Should().NotContain("jdoe.private"));
        }
    }
}
