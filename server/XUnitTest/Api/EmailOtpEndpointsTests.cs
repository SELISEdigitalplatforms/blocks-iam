using System.Reflection;
using Api.Controllers;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.EmailOtp;
using Authentication.DomainService.Services;
using Authentication.DomainService.SignupLinks;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Users.RequestModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace XUnitTest.ApiTests;

/// <summary>Spec #822 §6: the three anonymous email code routes, and <c>Cache-Control: no-store</c> on every answer.</summary>
public sealed class EmailOtpEndpointsTests
{
    private readonly Mock<IEmailOtpFlowService> _flow = new();

    private static AuthenticationController Controller() =>
        new(new Mock<IAuthenticationService>().Object, new Mock<IAccountService>().Object, new Mock<IAuthenticationFlowService>().Object,
            new Mock<IAuthenticationConfigurationService>().Object, new Mock<IAuthenticationDomainService>().Object,
            new Mock<ISignupLinkRedemptionOrchestrator>().Object, new Mock<IClientCredentialGrantGuard>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    [Fact]
    public async Task Start_DelegatesAndSetsNoStore()
    {
        var controller = Controller();
        var request = new StartEmailOtpRequest { Email = "a@example.com" };
        _flow.Setup(f => f.StartAsync(request, controller.HttpContext)).ReturnsAsync(new ObjectResult("x") { StatusCode = 429 });

        var result = await controller.StartEmailOtp(request, _flow.Object);

        ((ObjectResult)result).StatusCode.Should().Be(429);
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task Resend_DelegatesAndSetsNoStore()
    {
        var controller = Controller();
        var request = new ResendEmailOtpRequest { ChallengeId = "c" };
        _flow.Setup(f => f.ResendAsync(request, controller.HttpContext)).ReturnsAsync(new OkObjectResult("x"));

        await controller.ResendEmailOtp(request, _flow.Object);

        _flow.Verify(f => f.ResendAsync(request, controller.HttpContext), Times.Once);
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task Verify_DelegatesAndSetsNoStore()
    {
        var controller = Controller();
        var request = new VerifyEmailOtpRequest { ChallengeId = "c", Code = "123456" };
        _flow.Setup(f => f.VerifyAsync(request, controller.HttpContext)).ReturnsAsync(new OkObjectResult("x"));

        await controller.VerifyEmailOtp(request, _flow.Object);

        _flow.Verify(f => f.VerifyAsync(request, controller.HttpContext), Times.Once);
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Theory]
    [InlineData(nameof(AuthenticationController.StartEmailOtp), "otp/start")]
    [InlineData(nameof(AuthenticationController.ResendEmailOtp), "otp/resend")]
    [InlineData(nameof(AuthenticationController.VerifyEmailOtp), "otp/verify")]
    public void Routes_AreAnonymousPosts(string action, string template)
    {
        var method = typeof(AuthenticationController).GetMethod(action)!;

        method.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be(template);
        method.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
    }

    [Fact]
    public void LoginPolicyController_TakesTheIamOwnedRequestModel()
    {
        var parameter = typeof(LoginPolicyController).GetMethod(nameof(LoginPolicyController.Save))!.GetParameters().Single();

        parameter.ParameterType.Should().Be(typeof(SaveLoginPolicyRequest));
    }

    [Fact]
    public async Task LoginPolicyController_Save_PassesTheSwitch()
    {
        var service = new Mock<ILoginPolicySettingsService>();
        service.Setup(s => s.SaveAsync(It.IsAny<SaveLoginPolicyRequest>())).ReturnsAsync(new Blocks.Genesis.BaseResponse { IsSuccess = true });
        var request = new SaveLoginPolicyRequest { AllowEmailOtp = true };

        var result = await new LoginPolicyController(service.Object).Save(request);

        result.Should().BeOfType<OkObjectResult>();
        service.Verify(s => s.SaveAsync(request), Times.Once);
    }
}
