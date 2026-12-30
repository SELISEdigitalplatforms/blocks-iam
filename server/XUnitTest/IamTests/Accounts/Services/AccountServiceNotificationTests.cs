using Microsoft.Extensions.Configuration;
using Blocks.Genesis;
using Iam.DomainService.Actions;
using Blocks.Genesis.Entities.Iam;
using FluentAssertions;
using Iam.DomainService.Accounts;
using Iam.DomainService.Dtos;
using Iam.DomainService.Notifications;
using Iam.DomainService.Shared.Entities;
using Moq;
using XUnitTest.IamTests.Accounts.TestHelpers;
using XUnitTest.IamTests.Notifications;

namespace XUnitTest.IamTests.Accounts.Services
{
    public partial class AccountServiceTests
    {
        private (AccountService Service, RecordingSender Sender) CreateNotifyingService(
            IAccountLockNoticeLimiter? limiter = null,
            Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
            IActionPublisher? actions = null)
        {
            var sender = new RecordingSender();
            var allowAll = new Mock<IAccountLockNoticeLimiter>();
            allowAll.Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(true);
            var service = new AccountService(
                _loggerMock.Object, _repositoryMock.Object, _iamServiceMock.Object, _cacheClientMock.Object, _tenantsMock.Object,
                _accountValidatorMock.Object, _changePasswordValidatorMock.Object, _recoverValidatorMock.Object,
                _userMutationMock.Object, _resourceMutationMock.Object, _captchaServiceMock.Object, _captchaConfigurationServiceMock.Object,
                _userActivityDispatcherMock.Object, new SignupOrganizationResolver(_resourceRepositoryMock.Object),
                configuration: configuration,
                notificationSender: sender,
                actionPublisher: actions,
                lockNoticeLimiter: limiter ?? allowAll.Object);
            return (service, sender);
        }

        private static async Task EventuallyAsync(Func<bool> condition)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!condition() && DateTime.UtcNow < until)
            {
                await Task.Delay(10);
            }
        }

        private static User LockedUser()
        {
            var user = TestDataBuilder.CreateUser();
            user.LastLockoutUtc = new DateTime(2026, 12, 23, 10, 15, 0, DateTimeKind.Utc);
            user.LockoutUntilUtc = new DateTime(2026, 12, 23, 10, 30, 0, DateTimeKind.Utc);
            return user;
        }

        private static readonly AccountLockNotice Notice = new("failed_logins", "Chrome, Windows, desktop", "203.0.113.7");

        [Fact]
        public async Task Locked_SendsTheNotice_InTheContextOrganization()
        {
            TestContext.Install(orgId: "org-1");
            try
            {
                var (service, sender) = CreateNotifyingService();
                var user = LockedUser();
                user.OrganizationIds = new List<string> { "org-1" };

                await service.NotifyAccountLockedAsync(user, Notice);
                await EventuallyAsync(() => sender.Sent.Count > 0);

                var sent = sender.Sent.Should().ContainSingle().Subject;
                sent.ConfigurationName.Should().Be("iam-account-locked");
                sent.UserIds.Should().Equal(user.ItemId);
                sent.TenantId.Should().Be("tenant-1");
                sent.OrganizationId.Should().Be("org-1");
                var json = RecordingSender.PayloadJson(sent);
                json.Should().Contain("lockoutUntilUtc").And.Contain("too_many_failed_attempts");
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_WithoutContextOrganization_SendsOneNoticePerAccountOrganization()
        {
            TestContext.Install(orgId: "");
            try
            {
                var (service, sender) = CreateNotifyingService();
                var user = LockedUser();
                user.OrganizationIds = new List<string> { "org-1", "org-2", "org-1" };

                await service.NotifyAccountLockedAsync(user, Notice);
                await EventuallyAsync(() => sender.Sent.Count >= 2);

                sender.Sent.Select(n => n.OrganizationId).Should().Equal("org-1", "org-2");
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_Mail_CarriesTheThreeKeptAndFiveNewValues()
        {
            TestContext.Install(tenantId: "tenant-1");
            try
            {
                var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["BLOCKS_IAM_BASE_URL"] = "https://iam.example.com/" }).Build();
                var (service, _) = CreateNotifyingService(configuration: config);
                SendMail? mail = null;
                _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).Callback<SendMail>(m => mail = m).ReturnsAsync(true);
                var user = LockedUser();

                await service.NotifyAccountLockedAsync(user, Notice);
                await EventuallyAsync(() => mail != null);

                mail.Should().NotBeNull();
                mail!.Purpose.Should().Be("AccountLockedNotification");
                mail.To.Should().Equal(user.Email!.Trim().ToLowerInvariant());
                mail.BodyDataContext.Should().BeEquivalentTo(new Dictionary<string, string>
                {
                    ["User.DisplayName"] = $"{user.FirstName} {user.LastName}",
                    ["LockoutUntil"] = user.LockoutUntilUtc!.Value.ToString("g"),
                    ["LockoutReason"] = "Too many failed login attempts",
                    ["LockedAtUtc"] = "2026-12-23T10:15:00Z",
                    ["LockoutUntilUtc"] = "2026-12-23T10:30:00Z",
                    ["DeviceInformation"] = "Chrome, Windows, desktop",
                    ["IpAddress"] = "203.0.113.7",
                    ["ResetPasswordUrl"] = "https://iam.example.com/oidc/forgot-password?tenant_id=tenant-1"
                });
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_WithoutTheIamBaseUrl_StillMails_WithAnEmptyResetLink_AndWarns()
        {
            TestContext.Install();
            try
            {
                var (service, _) = CreateNotifyingService(configuration: new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
                SendMail? mail = null;
                _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).Callback<SendMail>(m => mail = m).ReturnsAsync(true);

                await service.NotifyAccountLockedAsync(LockedUser(), Notice);
                await EventuallyAsync(() => mail != null);

                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BLOCKS_IAM_BASE_URL")))
                {
                    mail!.BodyDataContext["ResetPasswordUrl"].Should().BeEmpty();
                    _loggerMock.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(),
                        It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("BLOCKS_IAM_BASE_URL")), It.IsAny<Exception?>(),
                        It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
                }
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_LimiterSaysNo_NoMailAndNoNotice_ButUserLockedIsPublished()
        {
            TestContext.Install();
            try
            {
                var limiter = new Mock<IAccountLockNoticeLimiter>();
                var asked = new TaskCompletionSource();
                limiter.Setup(l => l.TryAcquireAsync("tenant-1", It.IsAny<string>(), It.IsAny<DateTime>()))
                    .Callback(() => asked.TrySetResult()).ReturnsAsync(false);
                var actions = new Mock<IActionPublisher>();
                var (service, sender) = CreateNotifyingService(limiter.Object, actions: actions.Object);
                var user = LockedUser();

                await service.NotifyAccountLockedAsync(user, Notice with { Reason = "failed_mfa" });
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(50);

                actions.Verify(a => a.PublishAsync(IamActionNames.UserLocked, It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
                System.Text.Json.JsonSerializer.Serialize(actions.Invocations.Single().Arguments[1])
                    .Should().Be($"{{\"userId\":\"{user.ItemId}\",\"reason\":\"failed_mfa\"}}");
                _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
                sender.Sent.Should().BeEmpty();
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_NoEmail_SkipsTheLimiterMailAndNotice_ButPublishesUserLocked()
        {
            TestContext.Install();
            try
            {
                var limiter = new Mock<IAccountLockNoticeLimiter>();
                var actions = new Mock<IActionPublisher>();
                var (service, sender) = CreateNotifyingService(limiter.Object, actions: actions.Object);
                var user = LockedUser();
                user.Email = " ";

                await service.NotifyAccountLockedAsync(user, Notice);
                await Task.Delay(50);

                actions.Verify(a => a.PublishAsync(IamActionNames.UserLocked, It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
                limiter.Verify(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
                _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);
                sender.Sent.Should().BeEmpty();
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_TheCallerDoesNotWaitForTheLimiterTheMailOrTheNotice()
        {
            TestContext.Install();
            var release = new TaskCompletionSource<bool>();
            try
            {
                var limiter = new Mock<IAccountLockNoticeLimiter>();
                limiter.Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>())).Returns(release.Task);
                var (service, _) = CreateNotifyingService(limiter.Object);
                var mailed = new TaskCompletionSource();
                _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).Callback(() => mailed.TrySetResult()).ReturnsAsync(true);

                var call = service.NotifyAccountLockedAsync(LockedUser(), Notice);

                (await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(call, "the limiter is still blocked");
                _iamServiceMock.Verify(s => s.SendEmailAsync(It.IsAny<SendMail>()), Times.Never);

                release.SetResult(true);
                await mailed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                release.TrySetResult(false);
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Locked_MailAndNoticeFailures_AreOnlyLogged()
        {
            TestContext.Install(orgId: "org-1");
            try
            {
                var (service, sender) = CreateNotifyingService();
                sender.Throw = true;
                _iamServiceMock.Setup(s => s.SendEmailAsync(It.IsAny<SendMail>())).ThrowsAsync(new InvalidOperationException("queue down"));

                var act = async () => await service.NotifyAccountLockedAsync(LockedUser(), Notice);

                await act.Should().NotThrowAsync();
                await EventuallyAsync(() => sender.Sent.Count > 0);
                sender.Sent.Should().ContainSingle("the notice is still tried after the mail failed");
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Unlock_ByAdmin_NotifiesThatUser_AndNotifierFailureDoesNotFailUnlock()
        {
            TestContext.Install(orgId: "org-1");
            try
            {
                var (service, sender) = CreateNotifyingService();
                sender.Throw = true;
                var user = TestDataBuilder.CreateUser();
                user.OrganizationIds = new List<string> { "org-1" };
                _repositoryMock.Setup(r => r.GetUserByIdAsync(user.ItemId)).ReturnsAsync(user);
                _repositoryMock.Setup(r => r.UpdateUserAsync(It.IsAny<User>())).ReturnsAsync(true);

                var result = await service.UnlockAccountAsync(user.ItemId);

                result.IsSuccess.Should().BeTrue();
                var sent = sender.Sent.Should().ContainSingle().Subject;
                sent.ConfigurationName.Should().Be("iam-account-unlocked");
                sent.UserIds.Should().Equal(user.ItemId);
                sent.OrganizationId.Should().Be("org-1");
            }
            finally
            {
                TestContext.Clear();
            }
        }

        [Fact]
        public async Task Unlock_UserNotFound_NoNotification()
        {
            var (service, sender) = CreateNotifyingService();
            _repositoryMock.Setup(r => r.GetUserByIdAsync("missing")).ReturnsAsync((User)null!);

            var result = await service.UnlockAccountAsync("missing");

            result.IsSuccess.Should().BeFalse();
            sender.Sent.Should().BeEmpty();
        }
    }
}
