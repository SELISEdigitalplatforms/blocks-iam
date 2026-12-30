using Authentication.DomainService.Authentication;
using Authentication.DomainService.Oidc.Contracts;
using FluentAssertions;

namespace XUnitTest.Auth.Oidc
{
    public class OidcRedirectUrlBuilderTests
    {
        [Fact]
        public void BuildVerificationUri_NoQuery_WhenNoTenant()
        {
            var url = OidcRedirectUrlBuilder.BuildVerificationUri("https://idp.example.com", null, null);
            url.Should().Be("https://idp.example.com/device");
        }

        [Fact]
        public void BuildVerificationUri_TrailingSlashTrimmed()
        {
            var url = OidcRedirectUrlBuilder.BuildVerificationUri("https://idp.example.com/", null, null);
            url.Should().Be("https://idp.example.com/device");
        }

        [Fact]
        public void BuildVerificationUri_IncludesTenantId()
        {
            var url = OidcRedirectUrlBuilder.BuildVerificationUri("https://idp.example.com", null, "tenant-a");
            url.Should().Be("https://idp.example.com/device/tenant-a");
        }

        [Fact]
        public void BuildVerificationUriComplete_EncodesUserCode()
        {
            var url = OidcRedirectUrlBuilder.BuildVerificationUriComplete("https://idp.example.com", "ABCD-EFGH", "t1");
            url.Should().Be("https://idp.example.com/device/t1?user_code=ABCD-EFGH");
        }

        // ---------- #753 §6.6: login_hint on the login page URL (H12, C17, C22) ----------

        private static string LoginUrl(string? loginHint, string? tenantId = "proj-1") =>
            OidcRedirectUrlBuilder.BuildLoginUrl(
                "app-1", "code", "https://app.example.com/cb", "openid profile", "st", "n-1", "ch", "S256", tenantId, loginHint);

        [Fact]
        public void H12_BuildLoginUrl_AppendsTheHint_AfterTenantId()
        {
            LoginUrl("jdoe@selisegroup.com").Should().Be(LoginUrl(null) + "&login_hint=jdoe%40selisegroup.com");
            LoginUrl("jdoe@selisegroup.com").Should().EndWith("&tenant_id=proj-1&login_hint=jdoe%40selisegroup.com");
        }

        [Fact]
        public void H12_BuildLoginUrl_WithoutATenant_StillAppendsTheHintLast()
        {
            LoginUrl("jdoe@selisegroup.com", tenantId: null).Should().EndWith("&code_challenge_method=S256&login_hint=jdoe%40selisegroup.com");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void H12_ABlankHint_AddsNothing(string? hint)
        {
            LoginUrl(hint).Should().Be(LoginUrl(null)).And.NotContain("login_hint");
        }

        [Fact]
        public void H12_C19_WithoutAHint_TheUrlIsTodays()
        {
            // The nine-argument call every other caller makes.
            OidcRedirectUrlBuilder.BuildLoginUrl(
                    "app-1", "code", "https://app.example.com/cb", "openid profile", "st", "n-1", "ch", "S256", "proj-1")
                .Should().Be(LoginUrl(null));
        }

        [Theory]
        [InlineData("a&client_id=evil@selisegroup.com")]
        [InlineData("a#frag@selisegroup.com")]
        [InlineData("a+b=c@selisegroup.com")]
        [InlineData("not an email & tenant_id=x")]
        public void C22_UrlSignificantCharacters_ArePercentEncoded_SoNoParameterIsAddedOrReplaced(string hint)
        {
            var url = LoginUrl(hint);

            url.Should().Be(LoginUrl(null) + "&login_hint=" + Uri.EscapeDataString(hint));
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url[url.IndexOf('?')..]);
            query["login_hint"].ToString().Should().Be(hint);
            query["client_id"].ToString().Should().Be("app-1");
            query["tenant_id"].ToString().Should().Be("proj-1");
            query.Values.Should().AllSatisfy(v => v.Count.Should().Be(1));
            url.Should().NotContain("#");
        }

        [Fact]
        public void C17_BuildLoginErrorUrl_NeverCarriesAHint()
        {
            var url = OidcRedirectUrlBuilder.BuildLoginErrorUrl(new OidcLoginUrlRequest
            {
                ClientId = "app-1",
                ResponseType = "code",
                RedirectUri = "https://app.example.com/cb",
                Scope = "openid",
                State = "st",
                TenantId = "proj-1"
            }, "invalid_request", "Invalid redirect_uri");

            url.Should().NotContain("login_hint");
        }
    }
}