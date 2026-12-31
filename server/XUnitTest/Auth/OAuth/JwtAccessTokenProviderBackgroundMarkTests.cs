using System.Reflection;
using System.Security.Claims;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Entities;
using Iam.DomainService.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace XUnitTest.Auth.OAuth
{
    /// <summary>
    /// The background mark (#819 §6.2): <see cref="JwtAccessTokenProvider.AddClaims"/> writes the signed boolean
    /// <see cref="BlocksContext.BACKGROUND_CLAIM"/> for the token exchange grant, which only the server sets, and for
    /// no other grant type. Nothing a caller sends can add it.
    /// </summary>
    public class JwtAccessTokenProviderBackgroundMarkTests
    {
        private static Tenant BuildTenant() => new()
        {
            TenantId = "tenant-1",
            DbConnectionString = string.Empty,
            JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
            Applications = new List<Applications>()
        };

        private static ResolvedAuthorizationClaims NoClaims() => new() { Roles = [], Permissions = [] };

        private static OrganizationScope TenantWide() => new(OrganizationScopeKind.TenantWide, IdpConstants.DefaultOrganizationId);

        /// <summary>Every constant of <see cref="GrantTypes"/>, found by reflection, plus an empty and a missing grant type.</summary>
        public static TheoryData<string?> AllGrantTypes()
        {
            var data = new TheoryData<string?>();
            foreach (var field in typeof(GrantTypes).GetFields(BindingFlags.Public | BindingFlags.Static)
                         .Where(f => f.IsLiteral && f.FieldType == typeof(string)))
            {
                data.Add((string?)field.GetValue(null));
            }

            data.Add(string.Empty);
            data.Add(null);
            return data;
        }

        private static List<Claim> MarksFor(TokenRequest request)
        {
            var identity = new ClaimsIdentity("t");
            JwtAccessTokenProvider.AddClaims(identity, BuildTenant(), new User { ItemId = "u1" }, NoClaims(), request, TenantWide());
            return identity.FindAll(BlocksContext.BACKGROUND_CLAIM).ToList();
        }

        [Fact]
        public void The_grant_type_list_is_found_by_reflection()
        {
            AllGrantTypes().Should().HaveCountGreaterThan(10);
        }

        [Theory] // H2, C1
        [MemberData(nameof(AllGrantTypes))]
        public void Only_the_token_exchange_gets_exactly_one_boolean_mark(string? grantType)
        {
            var marks = MarksFor(new TokenRequest { GrantType = grantType });

            if (string.Equals(grantType, GrantTypes.TokenExchange, StringComparison.Ordinal))
            {
                marks.Should().ContainSingle();
                marks[0].Value.Should().Be("true");
                marks[0].ValueType.Should().Be(ClaimValueTypes.Boolean);
            }
            else
            {
                marks.Should().BeEmpty("the mark is absent, not false, on every other token");
            }
        }

        [Fact] // C1: impersonation start, switch, stop and refresh are not the token exchange
        public void An_impersonation_token_of_another_grant_gets_no_mark()
        {
            MarksFor(new TokenRequest
            {
                GrantType = GrantTypes.ImpersonationCloud,
                IsImpersonation = true,
                OriginalTenantId = "root",
                TargetTenantId = "tenant-1",
                ImpersonationSessionId = "s1"
            }).Should().BeEmpty();
        }

        [Theory] // the comparison is ordinal
        [InlineData("URN:IETF:PARAMS:OAUTH:GRANT-TYPE:TOKEN-EXCHANGE")]
        [InlineData(" urn:ietf:params:oauth:grant-type:token-exchange")]
        public void A_grant_type_that_only_looks_like_the_token_exchange_gets_no_mark(string grantType)
        {
            MarksFor(new TokenRequest { GrantType = grantType }).Should().BeEmpty();
        }

        [Theory] // C2
        [InlineData(GrantTypes.Password)]
        [InlineData(GrantTypes.RefreshToken)]
        [InlineData(GrantTypes.AuthCode)]
        [InlineData(GrantTypes.DeviceCode)]
        [InlineData(GrantTypes.ClientCredential)]
        public void The_marks_name_or_value_in_the_form_a_header_or_the_scope_is_ignored(string grantType)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers[BlocksContext.BACKGROUND_CLAIM] = "true";
            http.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                [BlocksContext.BACKGROUND_CLAIM] = "true",
                ["grant_type"] = GrantTypes.TokenExchange
            });

            MarksFor(new TokenRequest
            {
                GrantType = grantType,
                Scope = $"openid {BlocksContext.BACKGROUND_CLAIM} true",
                Request = http.Request,
                Amr = [BlocksContext.BACKGROUND_CLAIM]
            }).Should().BeEmpty();
        }

        [Fact] // §6.2: no public switch on the request model
        public void TokenRequest_has_no_property_for_the_mark()
        {
            typeof(TokenRequest).GetProperties()
                .Select(p => p.Name)
                .Should().NotContain(n => n.Contains("Background", StringComparison.OrdinalIgnoreCase));
        }
    }
}
