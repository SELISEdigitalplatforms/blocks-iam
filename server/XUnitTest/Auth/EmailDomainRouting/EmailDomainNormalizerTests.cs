using Authentication.DomainService.Authentication.EmailDomainRouting;
using FluentAssertions;

namespace XUnitTest.Auth.EmailDomainRouting
{
    /// <summary>
    /// blocks-iam#753 spec §6.2: the one stored and matched form of an email domain (H1, C2; story cc 3-6, 29).
    /// </summary>
    public sealed class EmailDomainNormalizerTests
    {
        // ---------- TryNormalize: normalisation (H1, cc 3, 4, 5) ----------

        [Theory]
        [InlineData("  SeliseGroup.COM ", "selisegroup.com")]   // trim + lower-case
        [InlineData("EXAMPLE.COM", "example.com")]
        [InlineData("example.com.", "example.com")]              // one trailing dot removed
        [InlineData("müller.de", "xn--mller-kva.de")]            // punycode
        [InlineData("MÜLLER.DE", "xn--mller-kva.de")]            // lower-cased before punycode
        [InlineData("xn--mller-kva.de", "xn--mller-kva.de")]     // already punycode: kept
        [InlineData("XN--MLLER-KVA.DE", "xn--mller-kva.de")]
        [InlineData("a.com", "a.com")]
        [InlineData("mail.selisegroup.com", "mail.selisegroup.com")]
        [InlineData("my-company.example.com", "my-company.example.com")]
        [InlineData("1example.com", "1example.com")]
        [InlineData("example.c0m", "example.c0m")]
        public void H1_TryNormalize_ValidEntry_ReturnsStoredForm(string raw, string expected)
        {
            EmailDomainNormalizer.TryNormalize(raw, out var domain).Should().BeTrue();
            domain.Should().Be(expected);
        }

        [Fact]
        public void H1_Cc29_Subdomain_NormalisesToItself_NotToItsParent()
        {
            // A typed jdoe@mail.selisegroup.com never matches a stored selisegroup.com: no subdomain matching.
            EmailDomainNormalizer.TryNormalize("Mail.SeliseGroup.com", out var sub).Should().BeTrue();
            EmailDomainNormalizer.TryNormalize("selisegroup.com", out var parent).Should().BeTrue();
            sub.Should().NotBe(parent);
        }

        [Fact]
        public void H1_TryNormalize_IsIdempotent()
        {
            EmailDomainNormalizer.TryNormalize(" Müller.DE. ", out var once).Should().BeTrue();
            EmailDomainNormalizer.TryNormalize(once, out var twice).Should().BeTrue();
            twice.Should().Be(once).And.Be("xn--mller-kva.de");
        }

        // ---------- TryNormalize: invalid entries (C2, cc 6) ----------

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t")]
        [InlineData(".")]
        [InlineData("example.com..")]        // only ONE trailing dot is removed
        [InlineData("localhost")]            // fewer than two labels
        [InlineData("com")]
        [InlineData("10.0.0.1")]             // IPv4: all-digit last label
        [InlineData("example.123")]
        [InlineData("@x.com")]
        [InlineData("jdoe@selisegroup.com")]
        [InlineData("a@b@x.com")]
        [InlineData("x.com/path")]
        [InlineData("x.com:443")]
        [InlineData("https://x.com")]
        [InlineData("http://example.com/")]
        [InlineData("*.x.com")]
        [InlineData("*")]
        [InlineData("exa mple.com")]         // whitespace inside
        [InlineData("exa\tmple.com")]
        [InlineData("-example.com")]
        [InlineData("example-.com")]
        [InlineData("example.-com")]
        [InlineData(".example.com")]
        [InlineData("example..com")]
        [InlineData("exa_mple.com")]
        public void C2_TryNormalize_InvalidEntry_ReturnsFalse_AndEmptyDomain(string? raw)
        {
            EmailDomainNormalizer.TryNormalize(raw, out var domain).Should().BeFalse();
            domain.Should().BeEmpty();
        }

        [Fact]
        public void C2_LabelOf63Characters_IsValid_64IsInvalid()
        {
            var label63 = new string('a', 63) + ".com";
            var label64 = new string('a', 64) + ".com";

            EmailDomainNormalizer.TryNormalize(label63, out var ok).Should().BeTrue();
            ok.Should().Be(label63);
            EmailDomainNormalizer.TryNormalize(label64, out _).Should().BeFalse();
        }

        [Fact]
        public void C2_DomainOf253Characters_IsValid_254IsInvalid()
        {
            // 63 + 1 + 63 + 1 + 63 + 1 + 61 = 253
            var domain253 = $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 61)}";
            var domain254 = $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 62)}";
            domain253.Length.Should().Be(253);
            domain254.Length.Should().Be(254);

            EmailDomainNormalizer.TryNormalize(domain253, out var ok).Should().BeTrue();
            ok.Should().Be(domain253);
            EmailDomainNormalizer.TryNormalize(domain254, out _).Should().BeFalse();
        }

        [Fact]
        public void C2_DomainOf253Characters_WithTrailingDot_IsValid()
        {
            var domain253 = $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 61)}";

            EmailDomainNormalizer.TryNormalize(domain253 + ".", out var ok).Should().BeTrue();
            ok.Should().Be(domain253);
        }

        [Fact]
        public void C2_EmailDomainAfterLastAt_IsValid_WholeEmailIsNot()
        {
            // The lookup takes the part after the LAST '@' (a@b@x.com -> x.com); the whole value is never a domain.
            const string email = "a@b@x.com";
            EmailDomainNormalizer.TryNormalize(email, out _).Should().BeFalse();
            EmailDomainNormalizer.TryNormalize(email[(email.LastIndexOf('@') + 1)..], out var domain).Should().BeTrue();
            domain.Should().Be("x.com");
        }

        // ---------- NormalizeAll (H1, C3; spec §7 example 1) ----------

        [Fact]
        public void H1_NormalizeAll_SpecExample1_DeduplicatesKeepingFirstAppearanceOrder()
        {
            var result = EmailDomainNormalizer.NormalizeAll(new[] { "  SeliseGroup.COM ", "müller.de", "example.com.", "A.com", "a.com" });

            result.Should().Equal("selisegroup.com", "xn--mller-kva.de", "example.com", "a.com");
        }

        [Fact]
        public void H1_NormalizeAll_DuplicatesAfterNormalisation_CollapseToTheFirst()
        {
            var result = EmailDomainNormalizer.NormalizeAll(new[] { "b.com", "A.com", "B.COM.", " a.com ", "xn--mller-kva.de", "müller.de" });

            result.Should().Equal("b.com", "a.com", "xn--mller-kva.de");
        }

        [Fact]
        public void H1_NormalizeAll_LeavesInvalidEntriesOut()
        {
            var result = EmailDomainNormalizer.NormalizeAll(new string?[] { "@x.com", "x.com", null, "", "localhost", "y.com" });

            result.Should().Equal("x.com", "y.com");
        }

        [Fact]
        public void H1_NormalizeAll_EmptyInput_ReturnsEmpty()
        {
            EmailDomainNormalizer.NormalizeAll(Array.Empty<string>()).Should().BeEmpty();
        }

        [Fact]
        public void H1_NormalizeAll_NullInput_Throws()
        {
            var act = () => EmailDomainNormalizer.NormalizeAll(null!);
            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public void C3_NormalizeAll_CountsDistinctDomains()
        {
            var fifty = Enumerable.Range(1, 50).Select(i => $"d{i}.example.com").ToList();
            var withDuplicates = fifty.Concat(fifty.Select(d => d.ToUpperInvariant() + ".")).ToList();

            EmailDomainNormalizer.NormalizeAll(fifty).Should().HaveCount(50);
            EmailDomainNormalizer.NormalizeAll(withDuplicates).Should().HaveCount(50).And.Equal(fifty);
            EmailDomainNormalizer.NormalizeAll(fifty.Append("d51.example.com")).Should().HaveCount(51);
        }

        // ---------- Constants and message helpers (spec §6.2) ----------

        [Fact]
        public void Limits_AreTheSpecValues()
        {
            EmailDomainNormalizer.MaxLength.Should().Be(253);
            EmailDomainNormalizer.MaxLabelLength.Should().Be(63);
            EmailDomainNormalizer.MaxDomainsPerProvider.Should().Be(50);
        }

        [Theory]
        [InlineData("@x.com", "'@x.com' is not a valid domain. Use a name such as example.com, without @, scheme, path, port or wildcard.")]
        [InlineData("  x.com:443  ", "'x.com:443' is not a valid domain. Use a name such as example.com, without @, scheme, path, port or wildcard.")]
        [InlineData("", "'' is not a valid domain. Use a name such as example.com, without @, scheme, path, port or wildcard.")]
        [InlineData(null, "'' is not a valid domain. Use a name such as example.com, without @, scheme, path, port or wildcard.")]
        public void C2_InvalidDomainMessage_QuotesTheTrimmedEntry(string? entry, string expected)
        {
            EmailDomainNormalizer.InvalidDomainMessage(entry).Should().Be(expected);
        }

        [Fact]
        public void C3_C1_ListMessages_AreExact()
        {
            EmailDomainNormalizer.TooManyDomainsMessage.Should().Be("An identity provider can have at most 50 domains.");
            EmailDomainNormalizer.NotSocialMessage.Should().Be("Only social identity providers can have domains.");
        }
    }
}
