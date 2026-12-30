using FluentAssertions;
using Iam.DomainService.Users;
using Microsoft.Extensions.Logging;
using Moq;

namespace XUnitTest.IamTests.Users
{
    public sealed class EmailWeakSignalMonitorTests
    {
        private readonly Mock<ILogger<EmailWeakSignalMonitor>> _logger = new();

        private EmailWeakSignalMonitor Sut()
        {
            // The age lookup gets a client that never answers, so only the burst rule logs.
            var clients = new Mock<IHttpClientFactory>();
            clients.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(new HttpClient(new NoAnswer()));
            return new EmailWeakSignalMonitor(clients.Object, _logger.Object);
        }

        private int Warnings() => _logger.Invocations.Count(i => i.Method.Name == nameof(ILogger.Log) && (LogLevel)i.Arguments[0] == LogLevel.Warning);

        [Fact]
        public void ABurstFromOneDomain_IsLoggedOnce()
        {
            var monitor = Sut();
            for (var i = 0; i < EmailWeakSignalMonitor.BurstThreshold * 2; i++)
            {
                monitor.Record("newco.example");
            }

            Warnings().Should().Be(1);
        }

        [Fact]
        public void RealProviders_AreNeverCounted()
        {
            var monitor = Sut();
            for (var i = 0; i < EmailWeakSignalMonitor.BurstThreshold; i++)
            {
                monitor.Record("gmail.com");
            }

            Warnings().Should().Be(0);
        }

        [Fact]
        public void RegistrationDate_ReadsTheRdapRegistrationEvent()
        {
            const string json = "{\"events\":[{\"eventAction\":\"expiration\",\"eventDate\":\"2030-01-01T00:00:00Z\"},{\"eventAction\":\"registration\",\"eventDate\":\"2026-12-20T10:00:00Z\"}]}";
            EmailWeakSignalMonitor.RegistrationDate(json).Should().Be(new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc));
            EmailWeakSignalMonitor.RegistrationDate("{}").Should().BeNull();
        }

        private sealed class NoAnswer : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
