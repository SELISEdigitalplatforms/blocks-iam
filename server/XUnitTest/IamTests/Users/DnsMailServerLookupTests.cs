using DnsClient;
using DnsClient.Protocol;
using FluentAssertions;
using Iam.DomainService.Users;
using Moq;

namespace XUnitTest.IamTests.Users
{
    public sealed class DnsMailServerLookupTests
    {
        private const ushort NxDomainFlags = 3; // RCODE 3 in the low bits of the header flags
        private readonly Mock<ILookupClient> _dns = new();

        private static IDnsQueryResponse Response(bool hasError, ushort flags = 0, params DnsResourceRecord[] answers)
        {
            var response = new Mock<IDnsQueryResponse>();
            response.SetupGet(r => r.HasError).Returns(hasError);
            response.SetupGet(r => r.Header).Returns(new DnsResponseHeader(1, flags, 1, answers.Length, 0, 0));
            response.SetupGet(r => r.Answers).Returns(answers);
            return response.Object;
        }

        private void Answer(string domain, QueryType type, IDnsQueryResponse response) =>
            _dns.Setup(d => d.QueryAsync(domain, type, It.IsAny<QueryClass>(), It.IsAny<CancellationToken>())).ReturnsAsync(response);

        private static MxRecord Mx(string host) =>
            new(new ResourceRecordInfo("x.example.", ResourceRecordType.MX, QueryClass.IN, 300, 0), 10, DnsString.Parse(host));

        [Fact]
        public async Task MxHosts_AreReturnedInStoredForm_AndCached()
        {
            Answer("x.example", QueryType.MX, Response(false, 0, Mx("Mail.Mailinator.com.")));
            var lookup = new DnsMailServerLookup(_dns.Object);

            var first = await lookup.LookupAsync("x.example");
            await lookup.LookupAsync("x.example");

            first.Status.Should().Be(MailServerStatus.Found);
            first.Hosts.Should().Equal("mail.mailinator.com");
            _dns.Verify(d => d.QueryAsync("x.example", QueryType.MX, It.IsAny<QueryClass>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task UnknownDomain_HasNoMailServer()
        {
            Answer("gone.example", QueryType.MX, Response(true, NxDomainFlags));
            (await new DnsMailServerLookup(_dns.Object).LookupAsync("gone.example")).Status.Should().Be(MailServerStatus.NoMailServer);
        }

        [Fact]
        public async Task NoMx_ButAnAddress_StillTakesMail()
        {
            // RFC 5321: without MX, mail goes to the domain's own address.
            Answer("a.example", QueryType.MX, Response(false));
            Answer("a.example", QueryType.A, Response(false, 0,
                new ARecord(new ResourceRecordInfo("a.example.", ResourceRecordType.A, QueryClass.IN, 300, 0), System.Net.IPAddress.Loopback)));
            (await new DnsMailServerLookup(_dns.Object).LookupAsync("a.example")).Status.Should().Be(MailServerStatus.Found);
        }

        [Fact]
        public async Task Timeout_IsAFailedLookup_NotARefusal()
        {
            _dns.Setup(d => d.QueryAsync("slow.example", QueryType.MX, It.IsAny<QueryClass>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DnsResponseException(DnsResponseCode.ConnectionTimeout));
            (await new DnsMailServerLookup(_dns.Object).LookupAsync("slow.example")).Status.Should().Be(MailServerStatus.Failed);
        }
    }
}
