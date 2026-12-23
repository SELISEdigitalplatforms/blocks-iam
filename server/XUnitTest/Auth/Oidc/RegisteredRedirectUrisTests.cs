using Authentication.DomainService.Authentication;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;

namespace XUnitTest.Auth.Oidc
{
    /// <summary>
    /// The shared "registered" and "trusted origin" rule (spec #782 §6, C8, C10, D9), with the spec's §7
    /// registration: portal-web with https://app.example.com/callback and com.example.app://callback.
    /// </summary>
    public class RegisteredRedirectUrisTests
    {
        private static OidcClientRegistration Portal(bool isActive = true) => new()
        {
            ClientId = "portal-web",
            IsActive = isActive,
            RedirectUris = ["https://app.example.com/callback", "com.example.app://callback"]
        };

        [Theory]
        [InlineData("https://app.example.com/callback", true)]
        [InlineData("com.example.app://callback", true)]
        [InlineData("https://app.example.com/callback/", false)]
        [InlineData("HTTPS://APP.EXAMPLE.COM/callback", false)]
        [InlineData("https://app.example.com:443/callback", false)]
        [InlineData("https://app.example.com/callback%2F", false)]
        [InlineData("https://app.example.com/Callback", false)]
        [InlineData("", false)]
        [InlineData(" ", false)]
        [InlineData(null, false)]
        public void IsRegistered_IsAnExactOrdinalMatch(string? requested, bool expected) =>
            RegisteredRedirectUris.IsRegistered(Portal(), requested).Should().Be(expected);

        [Fact]
        public void IsRegistered_IsFalse_WithoutAClientOrAddressList()
        {
            RegisteredRedirectUris.IsRegistered(null, "https://app.example.com/callback").Should().BeFalse();
            RegisteredRedirectUris.IsRegistered(new OidcClientRegistration { RedirectUris = null! }, "https://app.example.com/callback").Should().BeFalse();
        }

        [Fact]
        public void IsUsable_MeansFoundAndActive()
        {
            RegisteredRedirectUris.IsUsable(Portal()).Should().BeTrue();
            RegisteredRedirectUris.IsUsable(Portal(isActive: false)).Should().BeFalse();
            RegisteredRedirectUris.IsUsable(null).Should().BeFalse();
        }

        // Spec §7 example 8, applicationOrigin column, and the extra cases of §12.
        [Theory]
        [InlineData("https://app.example.com/callback", "https://app.example.com")]
        [InlineData("https://app.example.com/other", "https://app.example.com")]
        [InlineData("HTTPS://APP.EXAMPLE.COM/callback", "https://app.example.com")]
        [InlineData("https://app.example.com:443/x", "https://app.example.com")]
        [InlineData("com.example.app://callback", null)]
        [InlineData("https://elsewhere.example.net/cb", null)]
        [InlineData("https://app.example.com.elsewhere.example.net/cb", null)]
        [InlineData("https://x@app.example.com/callback", null)]
        [InlineData("https://x:y@app.example.com/callback", null)]
        [InlineData("https://app.example.com:8443/callback", null)]
        [InlineData("http://app.example.com/callback", null)]
        [InlineData("//app.example.com/callback", null)]
        [InlineData("/callback", null)]
        [InlineData("javascript:alert(1)", null)]
        [InlineData("https:/app.example.com/callback", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void TrustedOrigin_IsBuiltFromTheRegisteredEntry(string? requested, string? expected) =>
            RegisteredRedirectUris.TrustedOrigin(Portal(), requested).Should().Be(expected);

        [Fact]
        public void TrustedOrigin_KeepsANonDefaultPort_AndLowerCasesTheEntry()
        {
            var client = new OidcClientRegistration { RedirectUris = ["HTTP://Local.Example.COM:8080/Cb"] };

            RegisteredRedirectUris.TrustedOrigin(client, "http://local.example.com:8080/other").Should().Be("http://local.example.com:8080");
        }

        [Fact]
        public void TrustedOrigin_UsesTheFirstMatchingEntry_AndSkipsEntriesThatAreNotWebUrls()
        {
            var client = new OidcClientRegistration
            {
                RedirectUris = ["com.example.app://callback", "not a url", "https://x@app.example.com/cb", "https://app.example.com/a", "https://app.example.com:443/b"]
            };

            RegisteredRedirectUris.TrustedOrigin(client, "https://app.example.com/z").Should().Be("https://app.example.com");
        }

        [Fact]
        public void TrustedOrigin_ComparesInternationalHostsByTheirAsciiForm()
        {
            var client = new OidcClientRegistration { RedirectUris = ["https://xn--bcher-kva.example/cb"] };

            RegisteredRedirectUris.TrustedOrigin(client, "https://bücher.example/other").Should().Be("https://xn--bcher-kva.example");
        }

        [Fact]
        public void TrustedOrigin_BracketsAnIpv6Host()
        {
            var client = new OidcClientRegistration { RedirectUris = ["https://[::1]:8443/cb"] };

            RegisteredRedirectUris.TrustedOrigin(client, "https://[::1]:8443/x").Should().Be("https://[::1]:8443");
        }

        [Fact]
        public void TrustedOrigin_IsNull_WithoutAClient() =>
            RegisteredRedirectUris.TrustedOrigin(null, "https://app.example.com/callback").Should().BeNull();
    
        [Fact]
        public void ForLog_RemovesLineBreaks()
        {
            RegisteredRedirectUris.ForLog("client-1\r\nforged entry").Should().Be("client-1forged entry");
            RegisteredRedirectUris.ForLog(null).Should().BeEmpty();
        }
    }
}
