using FluentAssertions;
using Iam.DomainService.Users;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.IamTests.Users
{
    public sealed class EmailDomainRefreshTests
    {
        private readonly Mock<IEmailDomainSourceClient> _sources = new();
        private readonly Mock<IEmailBlockListRepository> _blockList = new();
        private IReadOnlyCollection<string>? _added;

        public EmailDomainRefreshTests()
        {
            _blockList.Setup(b => b.AddAsync(EmailBlockKeys.Domain, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, IReadOnlyCollection<string>, string, CancellationToken>((_, values, _, _) => _added = values)
                .Returns(Task.CompletedTask);
        }

        private EmailDomainRefreshService Sut() => new(_sources.Object, _blockList.Object, NullLogger<EmailDomainRefreshService>.Instance);

        // Five sources, each padded past the minimum size with its own unique domains.
        private void Sources(IEnumerable<string[]> shared, IEnumerable<string>? suffixes = null)
        {
            var lists = shared.Select((extra, i) => (IReadOnlySet<string>)Enumerable.Range(0, EmailDomainRefreshService.MinDomainsPerSource)
                .Select(n => $"pad{i}-{n}.com").Concat(extra).ToHashSet()).ToList();
            _sources.Setup(s => s.DownloadAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EmailDomainSources(lists, (suffixes ?? []).ToHashSet()));
        }

        private void Stored(params string[] values) =>
            _blockList.Setup(b => b.GetValuesAsync(EmailBlockKeys.Domain, It.IsAny<CancellationToken>())).ReturnsAsync(values.ToHashSet());

        [Fact]
        public void Build_KeepsDomainsInTwoSources_MinusPublicSuffixesAndRealProviders()
        {
            var sources = new EmailDomainSources(
                [new HashSet<string> { "temp.com", "once.com", "github.io", "vip.sohu.com" }, new HashSet<string> { "temp.com", "github.io", "vip.sohu.com" }],
                new HashSet<string> { "github.io" });

            EmailDomainRefreshService.Build(sources).Should().BeEquivalentTo("temp.com");
        }

        [Fact]
        public async Task Refresh_AddsOnlyTheMissingDomains_AndNeverDeletes()
        {
            Sources([["new.com", "old.com"], ["new.com", "old.com"], [], [], []]);
            Stored([.. Enumerable.Range(0, 100).Select(n => $"s{n}.com"), "old.com", "gone.com"]);

            var result = await Sut().RefreshAsync(CancellationToken.None);

            result.Succeeded.Should().BeTrue();
            _added.Should().BeEquivalentTo("new.com");
        }

        [Fact]
        public async Task Refresh_TooManyNewDomains_IsStopped()
        {
            // A broken or poisoned source must not flood the list.
            Sources([["a.com", "b.com", "c.com"], ["a.com", "b.com", "c.com"], [], [], []]);
            Stored("s1.com", "s2.com", "s3.com", "s4.com", "s5.com", "s6.com", "s7.com", "s8.com", "s9.com", "s10.com");

            var result = await Sut().RefreshAsync(CancellationToken.None);

            result.Succeeded.Should().BeFalse();
            _added.Should().BeNull();
        }

        [Fact]
        public async Task Refresh_ACutOffSource_IsStopped()
        {
            _sources.Setup(s => s.DownloadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new EmailDomainSources(
                [new HashSet<string> { "a.com" }, new HashSet<string> { "a.com" }], new HashSet<string>()));

            (await Sut().RefreshAsync(CancellationToken.None)).Succeeded.Should().BeFalse();
            _added.Should().BeNull();
        }

        [Fact]
        public void ParseDomainList_SkipsCommentsAndExtraColumns()
        {
            EmailDomainSourceClient.ParseDomainList("# header\nTemp.com\nbad domain\n\nx.org,2024\n")
                .Should().BeEquivalentTo("temp.com", "x.org");
        }

        [Fact]
        public async Task Worker_RunsOnlyWhenItTakesTheLease()
        {
            var lease = new Mock<IEmailRefreshLeaseRepository>();
            lease.Setup(l => l.TryAcquireAsync(It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var refresh = new Mock<IEmailDomainRefreshService>();

            await Worker(lease, refresh).RunOnceAsync(CancellationToken.None);

            refresh.Verify(r => r.RefreshAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task Worker_AFailedRefresh_ReleasesTheLeaseWithoutASuccess()
        {
            var lease = new Mock<IEmailRefreshLeaseRepository>();
            lease.Setup(l => l.TryAcquireAsync(It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var refresh = new Mock<IEmailDomainRefreshService>();
            refresh.Setup(r => r.RefreshAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("github down"));

            await Worker(lease, refresh).RunOnceAsync(CancellationToken.None);

            // Not a success: the next hourly check tries again.
            lease.Verify(l => l.ReleaseAsync(false, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        private static EmailDomainRefreshWorker Worker(Mock<IEmailRefreshLeaseRepository> lease, Mock<IEmailDomainRefreshService> refresh) =>
            new(lease.Object, refresh.Object, new ConfigurationBuilder().Build(), NullLogger<EmailDomainRefreshWorker>.Instance);
    }
}
