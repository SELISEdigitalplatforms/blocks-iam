using Authentication.DomainService.Entities;
using Authentication.DomainService.Services;
using FluentAssertions;
using Iam.DomainService.Dtos;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;
using Moq;

namespace XUnitTest.Auth
{
    /// <summary>SPEC36 D17: the device and IP values of the lock mail come from the audit record's helpers.</summary>
    public class RequestClientInfoProviderTests
    {
        private static (IHttpContextAccessor Accessor, Mock<IAuthenticationDomainService> Domain) Setup(string? ip, string userAgent, DeviceInformation? info)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers.UserAgent = userAgent;
            if (ip != null)
            {
                http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
            }

            var domain = new Mock<IAuthenticationDomainService>();
            domain.Setup(d => d.GetDeviceInfo(userAgent)).Returns(info!);
            return (new HttpContextAccessor { HttpContext = http }, domain);
        }

        [Fact]
        public void Current_JoinsBrowserOsAndDevice_AndTakesTheAuditIp()
        {
            var (accessor, domain) = Setup("203.0.113.9", "UA", new DeviceInformation { Browser = "Chrome", OS = "Windows", Device = "desktop", Brand = "B", Model = "M" });

            new RequestClientInfoProvider(accessor, domain.Object).GetCurrent()
                .Should().Be(new RequestClientInfo("Chrome, Windows, desktop", "203.0.113.9"));
        }

        [Fact]
        public void Current_LeavesOutEmptyParts_AndEmptyWhenUnknown()
        {
            var (accessor, domain) = Setup(null, "UA", new DeviceInformation { Browser = "", OS = "Android", Device = " " });

            new RequestClientInfoProvider(accessor, domain.Object).GetCurrent()
                .Should().Be(new RequestClientInfo("Android", string.Empty));
        }

        [Fact]
        public void Current_NoRequest_OrADetectorFailure_GivesEmptyValues()
        {
            var domain = new Mock<IAuthenticationDomainService>();
            new RequestClientInfoProvider(new HttpContextAccessor(), domain.Object).GetCurrent().Should().Be(RequestClientInfo.Empty);

            var (accessor, failing) = Setup("198.51.100.1", "UA", null);
            failing.Setup(d => d.GetDeviceInfo("UA")).Throws(new InvalidOperationException("parser"));
            new RequestClientInfoProvider(accessor, failing.Object).GetCurrent().Should().Be(new RequestClientInfo(string.Empty, "198.51.100.1"));
        }
    }
}
