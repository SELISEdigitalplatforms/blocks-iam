using Authentication.DomainService.EmailOtp;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace XUnitTest.Auth.EmailOtp;

/// <summary>Spec #822 C11, D10, D11 and the salt rule of §6 Errors: when email codes are available at all.</summary>
public sealed class EmailOtpPolicyTests : IDisposable
{
    private readonly Mock<IIdentityAccessManagementRepository> _repo = new();
    private readonly Mock<ITenants> _tenants = new();
    private static readonly string Salt = Guid.NewGuid().ToString("n");
    private Tenant? _tenant = Tenant(Salt, isRoot: false);

    public EmailOtpPolicyTests()
    {
        SetTenant("T1");
        _tenants.Setup(t => t.GetTenantByID("T1")).Returns(() => _tenant!);
    }

    private static Tenant Tenant(string salt, bool isRoot) => new()
    {
        TenantId = "T1",
        TenantSalt = salt,
        IsRootTenant = isRoot,
        DbConnectionString = string.Empty,
        JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow }
    };

    public void Dispose()
    {
        BlocksContext.SetContext(null);
        BlocksContext.IsTestMode = false;
    }

    private static void SetTenant(string? tenantId)
    {
        BlocksContext.IsTestMode = true;
        BlocksContext.SetContext(tenantId == null ? null : BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: null, impersonated: false, isAuthenticated: false,
            requestUri: "https://iam.test", organizationId: null, permissions: null, expireOn: DateTime.UtcNow.AddHours(1),
            email: null, userName: null, phoneNumber: null, displayName: null, oauthToken: null,
            originalTenantId: tenantId, impersonationSessionId: null, applicationDomain: "iam.test"));
    }

    private void Configure(bool signUp, bool signIn, bool embedded = true) =>
        _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration
        {
            IsEmailOtpSignUpEnabled = signUp,
            IsEmailOtpSignInEnabled = signIn,
            LoginPolicy = new TenantLoginPolicy { AllowEmbedded = embedded }
        });

    private Task<EmailOtpGate> OpenAsync() => new EmailOtpPolicy(_repo.Object, _tenants.Object).OpenAsync();

    private static void ShouldBeRefused(EmailOtpGate gate, int status, string error)
    {
        gate.Tenant.Should().BeNull();
        gate.Refusal!.StatusCode.Should().Be(status);
        System.Text.Json.JsonSerializer.SerializeToElement(gate.Refusal.Value).GetProperty("error").GetString().Should().Be(error);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EitherSwitchOn_EmbeddedOn_NotRoot_IsOpen(bool signUp, bool signIn)
    {
        Configure(signUp, signIn);

        var gate = await OpenAsync();

        gate.Refusal.Should().BeNull();
        gate.Tenant!.TenantId.Should().Be("T1");
        gate.Tenant.TenantSalt.Should().Be(Salt);
        gate.Tenant.SignUpOn.Should().Be(signUp);
        gate.Tenant.SignInOn.Should().Be(signIn);
        gate.Tenant.Tenant.Should().BeSameAs(_tenant);
    }

    [Fact]
    public async Task C11_Example8_BothSwitchesOff_IsLoginMethodNotAllowed()
    {
        Configure(false, false);

        ShouldBeRefused(await OpenAsync(), 403, "login_method_not_allowed");
    }

    [Fact]
    public async Task H1_Example8_AProjectSavedBeforeThisChange_ReadsBothOff()
    {
        _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync(new IamTenantConfiguration());

        ShouldBeRefused(await OpenAsync(), 403, "login_method_not_allowed");
    }

    [Fact]
    public async Task C11_D11_EmbeddedLoginOff_IsLoginMethodNotAllowed()
    {
        Configure(true, true, embedded: false);

        ShouldBeRefused(await OpenAsync(), 403, "login_method_not_allowed");
    }

    [Fact]
    public async Task C11_D10_RootTenant_IsLoginMethodNotAllowed_WithoutReadingTheConfiguration()
    {
        _tenant = Tenant(Salt, isRoot: true);
        Configure(true, true);

        ShouldBeRefused(await OpenAsync(), 403, "login_method_not_allowed");
        _repo.Verify(r => r.GetTenantConfigurationAsync(), Times.Never);
    }

    [Fact]
    public async Task NoTenantInContext_OrNoConfiguration_IsLoginMethodNotAllowed()
    {
        SetTenant(null);
        ShouldBeRefused(await OpenAsync(), 403, "login_method_not_allowed");

        SetTenant("T1");
        _repo.Setup(r => r.GetTenantConfigurationAsync()).ReturnsAsync((IamTenantConfiguration)null!);
        ShouldBeRefused(await OpenAsync(), 403, "login_method_not_allowed");
    }

    [Fact]
    public async Task TenantWithoutSalt_IsOtpUnavailable()
    {
        _tenant = Tenant(" ", isRoot: false);
        Configure(true, true);

        ShouldBeRefused(await OpenAsync(), 503, "otp_unavailable");
    }

    [Fact]
    public void LoginNotAllowed_HasTheLoginShape()
    {
        var result = EmailOtpPolicy.LoginNotAllowed();

        result.Should().BeOfType<ObjectResult>();
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
        json.EnumerateObject().Select(p => p.Name).Should().Contain(["error", "error_description"]);
    }
}
