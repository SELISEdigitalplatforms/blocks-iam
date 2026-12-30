using System.Diagnostics;
using Blocks.CaptchaDriver;
using Blocks.Extension.DependencyInjection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace XUnitTest.Captcha
{
    /// <summary>
    /// SPEC36 C3/E7 (D5): a captcha provider that does not answer within 5 seconds counts as not
    /// verified (fail closed), so sign-in answers captcha_invalid instead of waiting on HttpClient's 100 s.
    /// </summary>
    public class CaptchaVerificationTimeoutTests
    {
        private sealed class SlowHandler : HttpMessageHandler
        {
            public TimeSpan Delay { get; init; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Delay, cancellationToken);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}") };
            }
        }

        private static IHttpClientFactory Factory(TimeSpan delay)
        {
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new SlowHandler { Delay = delay }));
            return factory.Object;
        }

        [Fact]
        public void TheCapIsFiveSeconds_OnTheServiceAndTheNamedClient()
        {
            HttpClientService.VerificationTimeout.Should().Be(TimeSpan.FromSeconds(5));

            var services = new ServiceCollection();
            services.AddLogging();
            services.RegisterBlocksCaptchaService();
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientService.ClientName)
                .Timeout.Should().Be(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task AProviderSlowerThanTheCap_IsCutOff()
        {
            var service = new HttpClientService(Factory(TimeSpan.FromSeconds(30)), TimeSpan.FromMilliseconds(200));
            var sw = Stopwatch.StartNew();

            var act = () => service.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://provider.example/siteverify"), "application/json");

            await act.Should().ThrowAsync<OperationCanceledException>();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task ReCaptcha_ProviderSlowerThanTheCap_IsNotVerified()
        {
            var config = new Mock<IRecaptchaConfigFactory>();
            var recaptcha = new Mock<IRecaptchaConfig>();
            recaptcha.Setup(r => r.ResolveRecaptchaUri()).Returns("https://provider.example/siteverify?secret=s&response=r");
            config.Setup(c => c.GetRecaptchaConfig(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(recaptcha.Object);
            var sut = new ReCaptchaVerificationService(
                new HttpClientService(Factory(TimeSpan.FromSeconds(30)), TimeSpan.FromMilliseconds(200)),
                Options.Create(new CaptchaOptions { RecaptchaVerificationUrl = "https://provider.example/siteverify" }),
                NullLogger<ReCaptchaVerificationService>.Instance,
                config.Object);

            var result = await sut.VerifyAsync("token");

            result.Verified.Should().BeFalse();
        }
    }
}
