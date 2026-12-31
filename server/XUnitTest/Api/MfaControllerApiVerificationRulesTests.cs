using Api.Controllers;
using Authentication.DomainService.ApiVerification;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using FluentValidation;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Mfa.DomainService.Configuration;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Mfa.DomainService.TOTP;
using Moq;
using MfaConfiguration = Mfa.DomainService.Configuration.Configuration;

namespace XUnitTest.ApiTests;

/// <summary>
/// #819 §6.8 (H11, H12, C13, P4): <c>POST mfa/config</c> refuses a save that would leave the environment without a
/// usable MFA method while rules of the shared check require MFA, and saves everything else as before.
/// </summary>
public sealed class MfaControllerApiVerificationRulesTests : IDisposable
{
    private readonly Mock<IMfaManagementService> _mfaManagement = new();
    private readonly Mock<IMfaConfigurationService> _mfaConfig = new();
    private readonly Mock<IMfaAuditService> _audit = new();
    private readonly Mock<IAuthenticationRepository> _authRepo = new();
    private readonly Mock<IApiVerificationMfaRuleCounter> _rules = new();
    private MfaConfiguration _saved = Usable();

    public MfaControllerApiVerificationRulesTests()
    {
        BlocksContext.IsTestMode = true;
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
            isAuthenticated: true, requestUri: "https://test/mfa", organizationId: "default",
            permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null,
            userName: null, phoneNumber: null, displayName: null, oauthToken: null,
            originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        _mfaConfig.Setup(c => c.GetAsync()).ReturnsAsync(() => Copy(_saved));
        _rules.Setup(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(3);
    }

    public void Dispose()
    {
        BlocksContext.SetContext(null);
    }

    private static MfaConfiguration Usable() => new()
    {
        EnableMfa = true,
        UserMfaType = [UserMfaType.Email, UserMfaType.TOTP],
        MfaTemplate = new MfaTemplate(),
        MfaRequiredRoles = [],
        MfaExemptRoles = []
    };

    private static MfaConfiguration Copy(MfaConfiguration c) => new()
    {
        EnableMfa = c.EnableMfa,
        UserMfaType = c.UserMfaType == null ? null! : [.. c.UserMfaType],
        MfaTemplate = c.MfaTemplate,
        MfaRequiredRoles = c.MfaRequiredRoles,
        MfaExemptRoles = c.MfaExemptRoles
    };

    private MfaController CreateController()
    {
        var totp = new TotpService(
            new Mock<IMfaManagementRepository>().Object,
            NullLogger<TotpService>.Instance,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new ConfigurationBuilder().Build(),
            new Mock<ICacheClient>().Object,
            new Mock<IValidator<VerifyOtpRequest>>().Object,
            new Mock<ITenants>().Object,
            new Mock<ITotpSecretResolver>().Object);
        return new MfaController(
            _mfaManagement.Object,
            _mfaConfig.Object,
            _audit.Object,
            _authRepo.Object,
            totp,
            new Mock<IUserActivityDispatcher>().Object,
            new Mock<IMfaDisableService>().Object,
            new MfaAttemptGate(_authRepo.Object))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private Task<IActionResult> Save(UpdateMfaPolicyRequest request, bool withCounter = true) =>
        CreateController().UpdateMfaConfig(request, CancellationToken.None, withCounter ? _rules.Object : null);

    private void NothingSaved()
    {
        _mfaConfig.Verify(c => c.SaveAsync(It.IsAny<MfaConfiguration>()), Times.Never);
        _audit.VerifyNoOtherCalls();
    }

    [Fact] // C13, example 5
    public async Task Switching_mfa_off_while_rules_require_it_is_409_with_the_count_and_saves_nothing()
    {
        var result = await Save(new UpdateMfaPolicyRequest { EnableMfa = false });

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        System.Text.Json.JsonSerializer.Serialize(conflict.Value).Should().Be("{\"error\":\"mfa_required_by_api_rules\",\"count\":3}");
        NothingSaved();
        _rules.Verify(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory] // C13: the last usable method is removed
    [InlineData(new[] { UserMfaType.None })]
    [InlineData(new UserMfaType[0])]
    public async Task Removing_the_last_usable_method_while_rules_require_mfa_is_409(UserMfaType[] methods)
    {
        var result = await Save(new UpdateMfaPolicyRequest { UserMfaType = [.. methods] });

        result.Should().BeOfType<ConflictObjectResult>();
        NothingSaved();
    }

    [Fact] // H11, P4: one of two usable methods is removed; no count is needed
    public async Task Removing_one_of_two_usable_methods_saves_as_before_without_counting()
    {
        var result = await Save(new UpdateMfaPolicyRequest { UserMfaType = [UserMfaType.TOTP] });

        result.Should().BeOfType<OkObjectResult>();
        _mfaConfig.Verify(c => c.SaveAsync(It.Is<MfaConfiguration>(m => m.EnableMfa && m.UserMfaType.SequenceEqual(new[] { UserMfaType.TOTP }))), Times.Once);
        _rules.Verify(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] // H11, P4: other settings change while rules exist
    public async Task Changing_roles_or_the_template_while_rules_exist_saves_as_before()
    {
        var result = await Save(new UpdateMfaPolicyRequest { RequireMfaForAllUsers = true, MfaTemplate = new MfaTemplate() });

        result.Should().BeOfType<OkObjectResult>();
        _mfaConfig.Verify(c => c.SaveAsync(It.IsAny<MfaConfiguration>()), Times.Once);
        _rules.Verify(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] // H12
    public async Task Without_rules_mfa_can_be_switched_off_as_before()
    {
        _rules.Setup(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);

        var result = await Save(new UpdateMfaPolicyRequest { EnableMfa = false });

        result.Should().BeOfType<OkObjectResult>();
        _mfaConfig.Verify(c => c.SaveAsync(It.Is<MfaConfiguration>(m => !m.EnableMfa)), Times.Once);
    }

    [Fact] // A3, P4: an environment already without MFA saves its other settings without counting
    public async Task Any_save_while_mfa_is_already_off_works_without_counting()
    {
        _saved.EnableMfa = false;

        var result = await Save(new UpdateMfaPolicyRequest { UserMfaType = [UserMfaType.None], RequireMfaForAllUsers = false });

        result.Should().BeOfType<OkObjectResult>();
        _rules.Verify(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] // A3: saved state had only methods that do not count
    public async Task A_saved_state_without_email_or_authenticator_is_not_usable_so_nothing_is_counted()
    {
        _saved.UserMfaType = [UserMfaType.None];

        var result = await Save(new UpdateMfaPolicyRequest { EnableMfa = false });

        result.Should().BeOfType<OkObjectResult>();
        _rules.Verify(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] // §6.8: a failed read saves nothing and goes through the existing error handling
    public async Task An_unreadable_rule_count_saves_nothing_and_throws()
    {
        _rules.Setup(r => r.CountMfaRulesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await FluentActions.Awaiting(() => Save(new UpdateMfaPolicyRequest { EnableMfa = false })).Should().ThrowAsync<TimeoutException>();
        NothingSaved();
    }

    [Fact] // existing callers that pass no counter keep working
    public async Task Without_a_counter_the_save_works_as_before()
    {
        var result = await Save(new UpdateMfaPolicyRequest { EnableMfa = false }, withCounter: false);

        result.Should().BeOfType<OkObjectResult>();
    }
}
