using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Iam.DomainService.Entities;
using Mfa.DomainService.Configuration;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Mfa.DomainService.TOTP;
using Mfa.DomainService.OTP.Services;
using Mfa.DomainService.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.ApiVerification;

/// <summary>
/// C5, C6 (#819): the new service and the real sign-in services share one cache. A challenge or authenticator code
/// used on one side fails on the other, in both directions, and parallel calls give at most one <c>valid</c>.
/// </summary>
public sealed class ApiVerificationSharedStateTests : IDisposable
{
    private readonly ApiVerificationMfaKit _kit = new();

    public void Dispose()
    {
        BlocksContext.SetContext(null);
    }

    private EmailOtpService SignInEmail() =>
        new(_kit.Cache.Client.Object, new Mock<IMfaConfigurationService>().Object, new Mock<IMessageClient>().Object);

    private TotpService SignInTotp()
    {
        var validator = new Mock<IValidator<VerifyOtpRequest>>();
        validator.Setup(v => v.ValidateAsync(It.IsAny<VerifyOtpRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ValidationResult());
        return new TotpService(
            _kit.MfaRepository.Object,
            NullLogger<TotpService>.Instance,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new ConfigurationBuilder().Build(),
            _kit.Cache.Client.Object,
            validator.Object,
            new Mock<ITenants>().Object,
            _kit.TotpSecrets.Object);
    }

    private async Task<(string MfaId, string Code)> GenerateEmailChallenge()
    {
        var generated = await SignInEmail().GenerateAsync(new UserInfo { ItemId = ApiVerificationMfaKit.UserId, Email = "ada@example.test" });
        var stored = MfaAuthenticationContext.Deserialize(_kit.Cache.Values[generated.MfaId!]);
        return (generated.MfaId!, stored.MfaCode!);
    }

    private async Task<string> GenerateTotpChallenge()
    {
        _kit.UseTotp();
        return (await SignInTotp().GenerateAsync(new UserInfo { ItemId = ApiVerificationMfaKit.UserId })).MfaId!;
    }

    private Task<ApiVerificationMfaResult> Verify(string mfaId, string code) =>
        _kit.Create().VerifyAsync(mfaId, code, CancellationToken.None);

    [Fact] // the challenge format of mfa/generate is accepted
    public async Task A_challenge_from_mfa_generate_passes_here()
    {
        var (mfaId, code) = await GenerateEmailChallenge();

        (await Verify(mfaId, code)).Should().Be(ApiVerificationMfaResult.Valid);
    }

    [Fact] // C5
    public async Task Email_challenge_used_at_sign_in_is_invalid_here()
    {
        var (mfaId, code) = await GenerateEmailChallenge();
        (await SignInEmail().VerifyAsync(new VerifyOtpRequest { MfaId = mfaId, VerificationCode = code })).IsValid.Should().BeTrue();

        (await Verify(mfaId, code)).Should().Be(ApiVerificationMfaResult.Invalid);
    }

    [Fact] // C5
    public async Task Email_challenge_used_here_is_refused_at_sign_in()
    {
        var (mfaId, code) = await GenerateEmailChallenge();
        (await Verify(mfaId, code)).Should().Be(ApiVerificationMfaResult.Valid);

        (await SignInEmail().VerifyAsync(new VerifyOtpRequest { MfaId = mfaId, VerificationCode = code })).IsValid.Should().BeFalse();
    }

    [Fact] // C5, example 3
    public async Task Authenticator_code_used_at_sign_in_is_invalid_here_under_a_new_challenge()
    {
        var signIn = await GenerateTotpChallenge();
        var code = ApiVerificationMfaKit.TotpCodeNow();
        (await SignInTotp().VerifyAsync(new VerifyOtpRequest { MfaId = signIn, VerificationCode = code })).IsValid.Should().BeTrue();

        var here = await GenerateTotpChallenge();
        (await Verify(here, code)).Should().Be(ApiVerificationMfaResult.Invalid);
    }

    [Fact] // C5
    public async Task Authenticator_code_used_here_is_refused_at_sign_in()
    {
        var here = await GenerateTotpChallenge();
        var code = ApiVerificationMfaKit.TotpCodeNow();
        (await Verify(here, code)).Should().Be(ApiVerificationMfaResult.Valid);

        var signIn = await GenerateTotpChallenge();
        (await SignInTotp().VerifyAsync(new VerifyOtpRequest { MfaId = signIn, VerificationCode = code })).IsValid.Should().BeFalse();
        (await SignInTotp().VerifyAsync(new VerifyOtpRequest { MfaId = here, VerificationCode = code })).IsValid.Should().BeFalse();
    }

    [Fact] // C6
    public async Task Parallel_calls_with_the_same_email_challenge_give_at_most_one_valid()
    {
        var (mfaId, code) = await GenerateEmailChallenge();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => Verify(mfaId, code))));

        results.Count(r => r == ApiVerificationMfaResult.Valid).Should().Be(1);
    }

    [Fact] // C6
    public async Task Parallel_calls_with_the_same_authenticator_challenge_give_at_most_one_valid()
    {
        var mfaId = await GenerateTotpChallenge();
        var code = ApiVerificationMfaKit.TotpCodeNow();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => Verify(mfaId, code))));

        results.Count(r => r == ApiVerificationMfaResult.Valid).Should().Be(1);
    }

    [Fact] // C6: the time step also guards two challenges sent at once
    public async Task Parallel_calls_with_one_authenticator_code_under_two_challenges_give_at_most_one_valid()
    {
        var first = await GenerateTotpChallenge();
        var second = await GenerateTotpChallenge();
        var code = ApiVerificationMfaKit.TotpCodeNow();

        var results = await Task.WhenAll(Task.Run(() => Verify(first, code)), Task.Run(() => Verify(second, code)));

        results.Count(r => r == ApiVerificationMfaResult.Valid).Should().Be(1);
    }
}
