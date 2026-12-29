using FluentAssertions;
using Iam.DomainService.Utilities;

namespace XUnitTest.IamTests.Shared;

public class LogTextTests
{
    [Theory]
    [InlineData("client-1\r\n2026 INFO forged entry", "client-12026 INFO forged entry")]
    [InlineData("a\nb\rc", "abc")]
    [InlineData("client-1", "client-1")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void Clean_RemovesLineBreaksOnly(string? value, string? expected)
    {
        LogText.Clean(value).Should().Be(expected);
    }

    [Fact]
    public void EmailFingerprint_IsStable_AndHidesTheAddress()
    {
        var fingerprint = LogText.EmailFingerprint("jdoe@example.com");

        fingerprint.Should().MatchRegex("^[0-9a-f]{12}$");
        fingerprint.Should().Be(LogText.EmailFingerprint("jdoe@example.com"));
        fingerprint.Should().NotBe(LogText.EmailFingerprint("other@example.com"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void EmailFingerprint_OfNothing_IsEmpty(string? email)
    {
        LogText.EmailFingerprint(email).Should().BeEmpty();
    }
}
