using Authentication.DomainService.EmailOtp;
using FluentAssertions;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>Spec #822 §6 "Redis challenge": the random values and digests of an email code challenge.</summary>
public sealed class EmailOtpSecretsTests
{
    [Fact]
    public void NewCode_IsAlwaysSixDigits()
    {
        var codes = Enumerable.Range(0, 2000).Select(_ => EmailOtpSecrets.NewCode()).ToList();

        codes.Should().OnlyContain(c => c.Length == 6 && c.All(char.IsAsciiDigit));
        codes.Distinct().Count().Should().BeGreaterThan(1900);
    }

    [Fact]
    public void NewChallengeIdAndSecret_Are32RandomBytesInLowerCaseHex()
    {
        var id = EmailOtpSecrets.NewChallengeId();
        var secret = EmailOtpSecrets.NewBrowserSecret();

        EmailOtpSecrets.IsWellFormedChallengeId(id).Should().BeTrue();
        id.Should().HaveLength(64).And.Be(id.ToLowerInvariant());
        secret.Should().HaveLength(64).And.NotBe(id);
        EmailOtpSecrets.NewChallengeId().Should().NotBe(id);
    }

    [Fact]
    public void CodeHmac_IsKeyedWithTheSalt_AndBoundToTheChallenge()
    {
        var key = Guid.NewGuid().ToString("n");
        var other = Guid.NewGuid().ToString("n");
        var hmac = EmailOtpSecrets.CodeHmac(key, "c1", "123456");

        hmac.Should().HaveLength(64).And.NotContain("123456");
        EmailOtpSecrets.CodeHmac(key, "c1", "123456").Should().Be(hmac);
        EmailOtpSecrets.CodeHmac(other, "c1", "123456").Should().NotBe(hmac);
        EmailOtpSecrets.CodeHmac(key, "c2", "123456").Should().NotBe(hmac);
        EmailOtpSecrets.CodeHmac(key, "c1", "123457").Should().NotBe(hmac);
    }

    [Fact]
    public void CodeHmac_WithoutSalt_Throws()
    {
        var act = () => EmailOtpSecrets.CodeHmac(string.Empty, "c1", "123456");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void SecretMatches_OnlyTheSecretWhoseHashIsStored()
    {
        var secret = EmailOtpSecrets.NewBrowserSecret();
        var stored = EmailOtpSecrets.Sha256Hex(secret);

        stored.Should().NotBe(secret);
        EmailOtpSecrets.SecretMatches(secret, stored).Should().BeTrue();
        EmailOtpSecrets.SecretMatches(EmailOtpSecrets.NewBrowserSecret(), stored).Should().BeFalse();
        EmailOtpSecrets.SecretMatches(null, stored).Should().BeFalse();
        EmailOtpSecrets.SecretMatches(string.Empty, stored).Should().BeFalse();
        EmailOtpSecrets.SecretMatches(secret, null).Should().BeFalse();
    }

    [Theory]
    [InlineData("123456", true)]
    [InlineData("000000", true)]
    [InlineData("12ab", false)]
    [InlineData("12345", false)]
    [InlineData("1234567", false)]
    [InlineData("12345a", false)]
    [InlineData(" 12345", false)]
    [InlineData("１２３４５６", false)]
    [InlineData(null, false)]
    public void IsWellFormedCode_ExactlySixAsciiDigits(string? code, bool expected) =>
        EmailOtpSecrets.IsWellFormedCode(code).Should().Be(expected);

    [Theory]
    [InlineData("ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789", false)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef012345678", false)]
    [InlineData("zbcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", false)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", true)]
    [InlineData(null, false)]
    public void IsWellFormedChallengeId_ExactlyLowerHex64(string? id, bool expected) =>
        EmailOtpSecrets.IsWellFormedChallengeId(id).Should().Be(expected);

    [Theory]
    [InlineData(" New@Example.com ", true, "new@example.com")]
    [InlineData("user@example.com", true, "user@example.com")]
    [InlineData("not-an-email", false, "not-an-email")]
    [InlineData("", false, "")]
    [InlineData(null, false, "")]
    public void TryNormalizeEmail_TrimsLowerCasesAndValidates(string? email, bool valid, string normalized)
    {
        EmailOtpSecrets.TryNormalizeEmail(email, out var result).Should().Be(valid);
        result.Should().Be(normalized);
    }

    [Fact]
    public void TryNormalizeEmail_RefusesMoreThan254Characters()
    {
        var local = new string('a', 64);
        var domain = string.Join('.', Enumerable.Repeat(new string('b', 60), 4)) + ".com";
        var email = $"{local}@{domain}";
        email.Length.Should().BeGreaterThan(254);

        EmailOtpSecrets.TryNormalizeEmail(email, out _).Should().BeFalse();
    }
}
