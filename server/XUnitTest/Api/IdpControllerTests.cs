using Api.Controllers;
using Authentication.DomainService.Authentication;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace XUnitTest.ApiTests
{
    /// <summary>
    /// Unit tests for <see cref="IdpController"/>. The IDP service is mocked; each action asserts
    /// that the controller returns the delegated <see cref="IActionResult"/> unchanged.
    /// </summary>
    public class IdpControllerTests
    {
        private readonly Mock<IIdpService> _idpService = new();

        private IdpController CreateController()
        {
            var controller = new IdpController(_idpService.Object);
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            return controller;
        }

        [Fact]
        public async Task InitiateAuthenticationFlow_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("initiated");
            _idpService.Setup(s => s.StartAuthenticationFlowAsync(
                    "client", "https://cb", "fwd", null, It.IsAny<HttpRequest>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().InitiateAuthenticationFlow("client", "https://cb", "fwd", null);

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task InitiateAuthenticationFlow_PassesSignupFlowThrough()
        {
            var sentinel = new OkObjectResult("signup");
            _idpService.Setup(s => s.StartAuthenticationFlowAsync(
                    "client", "https://cb", null, "signup", It.IsAny<HttpRequest>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().InitiateAuthenticationFlow("client", "https://cb", null, "signup");

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task Callback_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("callback");
            _idpService.Setup(s => s.HandleCallbackAsync(
                    "code", "state", null, null, It.IsAny<HttpRequest>(), It.IsAny<HttpResponse>()))
                .ReturnsAsync(sentinel);

            var result = await CreateController().Callback("code", "state", null, null);

            result.Should().BeSameAs(sentinel);
        }

        [Fact]
        public async Task OidcUiConfig_DelegatesAndReturnsResult()
        {
            var sentinel = new OkObjectResult("ui-config");
            _idpService.Setup(s => s.GetUiConfigAsync()).ReturnsAsync(sentinel);

            var controller = CreateController();
            var result = await controller.OidcUiConfig();
            controller.Response.Headers.CacheControl.ToString().Should().Be("no-store, no-cache, must-revalidate");

            result.Should().BeSameAs(sentinel);
        }
    
        [Fact]
        public async Task ReturnTarget_DelegatesWithTheQuery_AndIsNeverCached()
        {
            var sentinel = new OkObjectResult(new ReturnTargetResponse());
            _idpService.Setup(s => s.GetReturnTargetAsync("portal-web", "https://app.example.com/callback")).ReturnsAsync(sentinel);
            var controller = CreateController();

            var result = await controller.ReturnTarget("portal-web", "https://app.example.com/callback");

            result.Should().BeSameAs(sentinel);
            controller.Response.Headers.CacheControl.ToString().Should().Be("no-store, no-cache, must-revalidate");
        }

        [Fact]
        public void ReturnTarget_IsAnonymous_GetIdpReturnTarget()
        {
            var method = typeof(IdpController).GetMethod(nameof(IdpController.ReturnTarget))!;

            method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), false).Should().NotBeEmpty();
            var get = (HttpGetAttribute)method.GetCustomAttributes(typeof(HttpGetAttribute), false).Single();
            get.Template.Should().Be("return-target");
        }
    }
}
