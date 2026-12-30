using Authentication.DomainService.Authentication.EmailDomainRouting;
using FluentAssertions;

namespace XUnitTest.Auth.EmailDomainRouting
{
    /// <summary>blocks-iam#753 spec §6.4 / §6.5: login hint and provider prompt accepted by social starts (H9, C14).</summary>
    public sealed class LoginHintRulesTests
    {
        private const string Domain = "@selisegroup.com";

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void H10_IsValidHint_AbsentHint_IsAccepted(string? hint)
        {
            LoginHintRules.IsAbsent(hint).Should().BeTrue();
            LoginHintRules.IsValidHint(hint).Should().BeTrue();
        }

        [Theory]
        [InlineData("jdoe@selisegroup.com")]
        [InlineData("jdoe+x@selisegroup.com")]
        [InlineData("first.last@example.com")]
        [InlineData("JDOE@SELISEGROUP.COM")]
        public void H9_IsValidHint_ValidEmail_IsAccepted(string hint)
        {
            LoginHintRules.IsAbsent(hint).Should().BeFalse();
            LoginHintRules.IsValidHint(hint).Should().BeTrue();
        }

        [Theory]
        [InlineData("jdoe")]
        [InlineData("selisegroup.com")]
        [InlineData("@selisegroup.com")]
        [InlineData("jdoe@")]
        [InlineData("jdoe@@selisegroup.com")]
        [InlineData(" ")]
        [InlineData(" jdoe@selisegroup.com")]
        [InlineData("jdoe@selisegroup.com ")]
        [InlineData("ra fi@selisegroup.com")]
        [InlineData("jdoe@selisegroup.com&prompt=none")]
        public void C14_IsValidHint_NotAnEmail_IsRefused(string hint)
        {
            LoginHintRules.IsValidHint(hint).Should().BeFalse();
        }

        [Fact]
        public void C14_IsValidHint_254Characters_IsAccepted_255Refused()
        {
            var hint254 = new string('a', 254 - Domain.Length) + Domain;
            var hint255 = new string('a', 255 - Domain.Length) + Domain;
            hint254.Length.Should().Be(254);
            hint255.Length.Should().Be(255);

            LoginHintRules.IsValidHint(hint254).Should().BeTrue();
            LoginHintRules.IsValidHint(hint255).Should().BeFalse();
            LoginHintRules.MaxHintLength.Should().Be(254);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("select_account")]
        public void H9_IsValidPrompt_AbsentOrSelectAccount_IsAccepted(string? prompt)
        {
            LoginHintRules.IsValidPrompt(prompt).Should().BeTrue();
        }

        [Theory]
        [InlineData("consent")]
        [InlineData("none")]
        [InlineData("login")]
        [InlineData("SELECT_ACCOUNT")]
        [InlineData(" select_account")]
        [InlineData("select_account consent")]
        [InlineData(" ")]
        public void C14_IsValidPrompt_AnythingElse_IsRefused(string prompt)
        {
            LoginHintRules.IsValidPrompt(prompt).Should().BeFalse();
        }

        [Fact]
        public void C14_Messages_AreTheSpecTexts()
        {
            LoginHintRules.InvalidRequest.Should().Be("invalid_request");
            LoginHintRules.InvalidLoginHintMessage.Should().Be("loginHint must be a valid email address of at most 254 characters.");
            LoginHintRules.InvalidOidcLoginHintMessage.Should().Be("login_hint must be a valid email address of at most 254 characters.");
            LoginHintRules.InvalidPromptMessage.Should().Be("prompt supports only select_account.");
            LoginHintRules.SelectAccount.Should().Be("select_account");
        }
    }
}
