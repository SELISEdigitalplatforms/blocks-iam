using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.RequestModel;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.OAuth.Services;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Oidc.Services;
using Authentication.DomainService.Services;
using Authentication.DomainService.Shared;
using Authentication.DomainService.Shared.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Services;
using Iam.DomainService.Users;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.Auth.OAuth;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>
/// Spec #822 H7, H10-H12: tokens for a code-proven user come from the real <see cref="OAuthJwtAccessTokenManager"/>
/// (organization and MFA checkpoints) with fakes only at its edges; MFA completion runs the real
/// <see cref="MfaAuthorizationService"/>.
/// </summary>
public sealed class EmailOtpTokenIssuerTests : IDisposable
{
    private readonly Mock<IJwtAccessTokenProvider> _jwtProvider = new();
    private readonly Mock<IAuthenticationDomainService> _authDomain = new();
    private readonly Mock<IAuthenticationRepository> _authRepo = new();
    private readonly Mock<IMfaPolicyService> _mfaPolicy = new();
    private readonly Mock<ICacheClient> _cache = new();
    private readonly Mock<ITenants> _tenants = new();
    private readonly Mock<IOtpServiceFactory> _otpFactory = new();
    private readonly Mock<IOtpService> _otp = new();
    private readonly Mock<IRefreshTokenRepository> _refreshRepo = new();
    private readonly Mock<IUserActivityDispatcher> _dispatcher = new();
    private readonly Mock<IIdpSessionService> _idpSession = new();
    private readonly Mock<IHttpContextAccessor> _httpContextAccessor = new();
    private readonly Mock<IUserRepository> _userRepository = new();
    private readonly Mock<IAuthenticationService> _authenticationService = new();
    private readonly Mock<IMfaAuditService> _mfaAudit = new();
    private readonly Mock<IMfaManagementService> _mfaManagement = new();
    private readonly List<AuthenticationFlowResult> _built = new();
    private readonly List<TokenRequest> _minted = new();

    public EmailOtpTokenIssuerTests()
    {
        BlocksContext.IsTestMode = true;
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: "tenant-1", roles: null, userId: null, impersonated: false,
            isAuthenticated: false, requestUri: "https://test", organizationId: null,
            permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
            userName: null, phoneNumber: null, displayName: null, oauthToken: null,
            originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));

        _tenants.Setup(t => t.GetTenantByID(It.IsAny<string>())).Returns(RefreshTokenAuthenticationServiceTests.MakeTenant());
        _jwtProvider.Setup(p => p.ResolveOrganizationAsync(It.IsAny<User>(), It.IsAny<TokenRequest>())).ReturnsAsync((TokenResponse?)null);
        _jwtProvider.Setup(p => p.GetJwtAccessToken(It.IsAny<IdentityConfiguration>(), It.IsAny<Tenant>(), It.IsAny<User>(), It.IsAny<TokenRequest>(), It.IsAny<StateInfo>()))
            .Callback<IdentityConfiguration, Tenant, User, TokenRequest, StateInfo>((_, _, _, r, _) => _minted.Add(r))
            .ReturnsAsync(RefreshTokenAuthenticationServiceTests.MakeJwtAccessToken());
        _authDomain.Setup(a => a.GetDeviceInfo(It.IsAny<string>())).Returns(new DeviceInformation());
        _authDomain.Setup(a => a.GetVisitorsIpAddresses(It.IsAny<HttpContext>())).Returns(new List<string> { "1.1.1.1" });
        _idpSession.Setup(s => s.ResolveOrCreateAsync(It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("session-1");
        _refreshRepo.Setup(r => r.CreateAsync(It.IsAny<RefreshTokenModel>())).ReturnsAsync("id");
        _cache.Setup(c => c.AddStringValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(true);
        _userRepository.Setup(r => r.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync(new User { ItemId = "u1" });
        _otpFactory.Setup(f => f.GetOTPService(It.IsAny<UserMfaType>())).Returns(_otp.Object);
        _mfaPolicy.Setup(p => p.EvaluateAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MfaPolicyDecision { Required = false });
        _authenticationService.Setup(s => s.BuildFlowResultAsync(It.IsAny<AuthenticationFlowResult>(), It.IsAny<HttpContext>()))
            .Callback<AuthenticationFlowResult, HttpContext>((r, _) => _built.Add(r))
            .ReturnsAsync(new OkObjectResult("built"));
        _mfaAudit.Setup(a => a.WriteAsync(It.IsAny<MfaAuditEvent>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        BlocksContext.SetContext(null);
        BlocksContext.IsTestMode = false;
    }

    private OAuthJwtAccessTokenManager TokenManager() =>
        new(_jwtProvider.Object, _authDomain.Object, _authRepo.Object, _mfaPolicy.Object, _cache.Object, _tenants.Object, _otpFactory.Object,
            new UnifiedTokenSessionService(_cache.Object, _authDomain.Object, _refreshRepo.Object, _dispatcher.Object, _idpSession.Object,
                _httpContextAccessor.Object, _userRepository.Object, NullLogger<UnifiedTokenSessionService>.Instance),
            _idpSession.Object);

    /// <summary>The MFA step of <c>POST auth/login</c>, the real one, behind the strategy interface.</summary>
    private sealed class MfaOnlyStrategy : IAuthStrategy
    {
        private readonly MfaAuthorizationService _mfa;

        public MfaOnlyStrategy(MfaAuthorizationService mfa) => _mfa = mfa;

        public Task<TokenResponse> AuthenticatePasswordAsync(TokenRequest tokenRequest, IdentityConfiguration authConfiguration) => throw new NotSupportedException();

        public Task<TokenResponse> AuthenticateMfaAsync(TokenRequest tokenRequest, IdentityConfiguration authConfiguration, User user) =>
            _mfa.AuthenticateAsync(tokenRequest, authConfiguration, user);

        public Task<TokenResponse> AuthenticateSocialAsync(TokenRequest tokenRequest, IdentityConfiguration authConfiguration) => throw new NotSupportedException();
    }

    private EmailOtpTokenIssuer Sut()
    {
        var manager = TokenManager();
        var mfa = new MfaAuthorizationService(NullLogger<MfaAuthorizationService>.Instance, manager, _otpFactory.Object, _authRepo.Object,
            _mfaAudit.Object, _mfaManagement.Object, new PassThroughMfaAttemptGate());
        return new EmailOtpTokenIssuer(_authRepo.Object, manager, new MfaOnlyStrategy(mfa), _authenticationService.Object);
    }

    private static User User(UserMfaType mfa = UserMfaType.None) => new()
    {
        ItemId = "u1",
        Email = "user@example.com",
        Active = true,
        IsVerified = true,
        IsMfaVerified = mfa != UserMfaType.None,
        MfaEnabled = mfa != UserMfaType.None,
        UserMfaType = mfa,
        OrganizationIds = ["default"]
    };

    private void MfaRequired(UserMfaType preferred) =>
        _mfaPolicy.Setup(p => p.EvaluateAsync(It.IsAny<User>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MfaPolicyDecision { Required = true, PreferredMethod = preferred, AllowedMethods = [preferred] });

    [Fact]
    public async Task H7_NoMfa_IssuesTokens_UnderTheInternalEmailOtpGrant_AndAnswersThroughBuildFlowResult()
    {
        var result = await Sut().IssueAsync(User(), new IdentityConfiguration { AccessTokenValidForNumberMinutes = 15 }, new DefaultHttpContext());

        ((ObjectResult)result).Value.Should().Be("built");
        var response = _built.Single().TokenResponse!;
        response.Error.Should().BeNullOrEmpty();
        response.AccessToken.Should().NotBeNullOrWhiteSpace();
        response.RefreshToken.Should().NotBeNullOrWhiteSpace();
        _minted.Single().GrantType.Should().Be("email_otp");
        _minted.Single().OrganizationId.Should().Be("default");
    }

    [Fact]
    public async Task H10_TotpUser_GetsTheMfaChallenge_AndNoTokens()
    {
        MfaRequired(UserMfaType.TOTP);
        _otp.Setup(o => o.GenerateAsync(It.IsAny<UserInfo>())).ReturnsAsync(new OtpGenerationResponse { MfaId = "mfa-1", IsSuccess = true });

        await Sut().IssueAsync(User(UserMfaType.TOTP), new IdentityConfiguration(), new DefaultHttpContext());

        var response = _built.Single().TokenResponse!;
        response.MfaRequired.Should().BeTrue();
        response.MfaId.Should().Be("mfa-1");
        response.UserMfa.Should().Be(UserMfaType.TOTP);
        response.AccessToken.Should().BeNullOrEmpty();
        response.RefreshToken.Should().BeNullOrEmpty();
        _minted.Should().BeEmpty();
        _otpFactory.Verify(f => f.GetOTPService(UserMfaType.TOTP), Times.Once);
    }

    [Fact]
    public async Task H11_EmailMfaUser_GetsASecondCode_ThroughTheExistingMfaStep()
    {
        MfaRequired(UserMfaType.Email);
        UserInfo? recipient = null;
        _otp.Setup(o => o.GenerateAsync(It.IsAny<UserInfo>())).Callback<UserInfo>(u => recipient = u)
            .ReturnsAsync(new OtpGenerationResponse { MfaId = "mfa-2", IsSuccess = true });

        await Sut().IssueAsync(User(UserMfaType.Email), new IdentityConfiguration(), new DefaultHttpContext());

        recipient!.Email.Should().Be("user@example.com");
        _built.Single().TokenResponse!.MfaRequired.Should().BeTrue();
        _built.Single().TokenResponse!.AccessToken.Should().BeNullOrEmpty();
        _minted.Should().BeEmpty();
    }

    [Fact]
    public async Task H12_MfaCompletion_IssuesTokens_ThroughTheRealMfaStep()
    {
        _mfaManagement.Setup(m => m.GetChallengeOwnerAsync("mfa-1")).ReturnsAsync("u1");
        _otp.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = true, IsSuccess = true, UserId = "u1" });
        _authRepo.Setup(r => r.GetUserByIdAsync("u1")).ReturnsAsync(User(UserMfaType.TOTP));
        var request = new VerifyEmailOtpRequest { MfaId = "mfa-1", MfaCode = "123456", MfaType = UserMfaType.TOTP };

        await Sut().CompleteMfaAsync(request, new IdentityConfiguration(), new DefaultHttpContext());

        var response = _built.Single().TokenResponse!;
        response.Error.Should().BeNullOrEmpty();
        response.AccessToken.Should().NotBeNullOrWhiteSpace();
        _minted.Single().GrantType.Should().Be(GrantTypes.MfaCode);
    }

    [Fact]
    public async Task MfaCompletion_WrongCode_IsRefused_WithoutTokens()
    {
        _mfaManagement.Setup(m => m.GetChallengeOwnerAsync("mfa-1")).ReturnsAsync("u1");
        _otp.Setup(o => o.VerifyAsync(It.IsAny<VerifyOtpRequest>())).ReturnsAsync(new OtpVerificationResponse { IsValid = false, UserId = "u1" });

        await Sut().CompleteMfaAsync(new VerifyEmailOtpRequest { MfaId = "mfa-1", MfaCode = "000000", MfaType = UserMfaType.TOTP },
            new IdentityConfiguration(), new DefaultHttpContext());

        _built.Single().TokenResponse!.Error.Should().Be(OAuthError.MfaInvalidCode);
        _minted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "123456", UserMfaType.TOTP)]
    [InlineData("mfa-1", null, UserMfaType.TOTP)]
    [InlineData("mfa-1", "123456", null)]
    [InlineData("mfa-1", "123456", UserMfaType.None)]
    public async Task MfaCompletion_MissingField_IsInvalidRequest(string? mfaId, string? mfaCode, UserMfaType? type)
    {
        var result = (ObjectResult)await Sut().CompleteMfaAsync(new VerifyEmailOtpRequest { MfaId = mfaId, MfaCode = mfaCode, MfaType = type },
            new IdentityConfiguration(), new DefaultHttpContext());

        result.StatusCode.Should().Be(400);
        _built.Should().BeEmpty();
    }

    [Fact]
    public async Task GetConfiguration_ReadsTheProjectsAuthenticationConfiguration()
    {
        var configuration = new IdentityConfiguration();
        _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(configuration);

        (await Sut().GetConfigurationAsync()).Should().BeSameAs(configuration);
    }

    [Fact]
    public void EmailOtpGrant_IsNotMfaExempt_AndIsNotAPublicGrant()
    {
        GrantTypes.EmailOtp.Should().Be("email_otp");
        new VerifyEmailOtpRequest().IsMfaCompletion.Should().BeFalse();
        new VerifyEmailOtpRequest { MfaType = UserMfaType.Email }.IsMfaCompletion.Should().BeTrue();
    }
}
