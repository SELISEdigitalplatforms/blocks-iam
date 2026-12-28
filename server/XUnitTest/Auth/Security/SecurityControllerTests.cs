using Api.Controllers;
using Authentication.DomainService.Oidc.Repositories;
using Authentication.DomainService.Security.Contracts;
using Authentication.DomainService.Security.Models;
using Authentication.DomainService.Security.Services;
using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Activity.RequestModel;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Notifications;
using Iam.DomainService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth.Security
{
    public class SecurityControllerTests : IDisposable
    {
        private const string ActorUserId = "user-1";
        private const string SessionId = "session-1";

        private readonly Mock<ISecurityQueryService> _securityQuery;
        private readonly Mock<ISessionRevocationService> _revocation;
        private readonly Mock<IActivityQueryService> _activity;
        private readonly Mock<IRefreshTokenRepository> _refreshTokens;
        private readonly Mock<IAccessGrantService> _accessGrant = new();

        public SecurityControllerTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1",
                roles: null,
                userId: ActorUserId,
                impersonated: false,
                isAuthenticated: true,
                requestUri: "https://test/security",
                organizationId: "default",
                permissions: null,
                expireOn: DateTime.UtcNow.AddHours(1),
                email: "user@blocks.com",
                userName: "tester",
                phoneNumber: null,
                displayName: "Tester",
                oauthToken: null,
                originalTenantId: "tenant-1",
                impersonationSessionId: null,
                applicationDomain: "test"));

            _securityQuery = new Mock<ISecurityQueryService>(MockBehavior.Strict);
            _revocation = new Mock<ISessionRevocationService>(MockBehavior.Strict);
            _activity = new Mock<IActivityQueryService>(MockBehavior.Strict);
            _refreshTokens = new Mock<IRefreshTokenRepository>(MockBehavior.Strict);
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private SecurityController CreateController()
        {
            return new SecurityController(
                _securityQuery.Object,
                _revocation.Object,
                _activity.Object,
                _accessGrant.Object);
        }

        [Fact]
        public async Task GetSummary_ReturnsOkWithDto()
        {
            var summary = new SecuritySummaryDto
            {
                CurrentSessionId = SessionId,
                TotalSessions = 2,
                ActiveSessions = 1,
                ExpiredSessions = 1,
                RevokedSessions = 0,
                LastActivityAt = DateTime.UtcNow,
                LastLoginAt = DateTime.UtcNow.AddHours(-1),
            };
            _securityQuery.Setup(s => s.GetSecuritySummaryAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(summary);

            var result = await CreateController().GetSummary(null, CancellationToken.None);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            ok.Value.Should().BeSameAs(summary);
        }

        [Fact]
        public async Task GetSessions_ReturnsOkWithList()
        {
            var sessions = new List<UserSessionDto>
            {
                new()
                {
                    SessionId = SessionId,
                    IsCurrent = true,
                    Status = SessionStatus.Active,
                    LastActivityAt = DateTime.UtcNow,
                }
            };
            _securityQuery.Setup(s => s.GetUserSessionsAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(sessions);

            var result = await CreateController().GetUserSessions(null, CancellationToken.None);

            var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
            ok.Value.Should().BeSameAs(sessions);
        }

        [Fact]
        public async Task GetSessionDetails_NotFound_ReturnsSession_Not_Found()
        {
            _securityQuery.Setup(s => s.GetSessionDetailsAsync(ActorUserId, "missing", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SessionDetailsDto { Overview = null });

            var result = await CreateController().GetSessionDetails("missing", null, CancellationToken.None);

            var notFound = result.Result.Should().BeOfType<NotFoundObjectResult>().Subject;
            notFound.Value.Should().NotBeNull();
        }

        [Fact]
        public async Task GetSessionDetails_Found_ReturnsOkWithDetails()
        {
            var details = new SessionDetailsDto
            {
                Overview = new SessionOverviewDto { SessionId = SessionId },
                Applications = new List<ApplicationDto> { new() { ClientId = "c1" } },
                Timeline = new List<TimelineEventDto> { new() { At = DateTime.UtcNow } },
            };
            _securityQuery.Setup(s => s.GetSessionDetailsAsync(ActorUserId, SessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(details);

            var result = await CreateController().GetSessionDetails(SessionId, null, CancellationToken.None);

            result.Result.Should().BeOfType<OkObjectResult>();
        }

        [Fact]
        public async Task RevokeSession_CurrentSession_ReturnsBadRequest()
        {
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SessionId);

            var response = new RevokeSessionResponse
            {
                SessionId = SessionId,
                Warnings = new List<string> { "cannot_revoke_current_session" },
            };
            _revocation.Setup(r => r.RevokeSessionAsync(SessionId, ActorUserId, SessionId, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);

            var result = await CreateController().RevokeSession(SessionId, new Authentication.DomainService.Security.Contracts.RevokeSessionRequest(), CancellationToken.None);

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            bad.Value.Should().NotBeNull();
        }

        [Fact]
        public async Task RevokeSession_OtherSession_ReturnsOk()
        {
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync("current-session");

            var response = new RevokeSessionResponse
            {
                SessionId = "other-session",
                AlreadyRevoked = false,
                RevokedAt = DateTime.UtcNow,
                RevokedRefreshTokens = 1,
                Warnings = new List<string>(),
            };
            _revocation.Setup(r => r.RevokeSessionAsync(
                    "other-session",
                    ActorUserId,
                    "current-session",
                    "user_revoked",
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);

            var result = await CreateController().RevokeSession("other-session", new() { Reason = "user_revoked" }, CancellationToken.None);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            ok.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task RevokeAnotherUsersSessionIsRefusedWhenTheCallerMayNotManageThem()
        {
            _accessGrant.Setup(d => d.IsConsoleCaller()).Returns(true);
            _accessGrant.Setup(d => d.AuthorizeManageUserAsync("other-user")).ReturnsAsync(false);

            var result = await CreateController().RevokeSession(
                "their-session",
                new() { UserId = "other-user", Reason = "admin" },
                CancellationToken.None);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task RevokeAnotherUsersRefreshTokenIsRefusedWhenTheCallerMayNotManageThem()
        {
            _accessGrant.Setup(d => d.IsConsoleCaller()).Returns(true);
            _accessGrant.Setup(d => d.AuthorizeManageUserAsync("other-user")).ReturnsAsync(false);

            var result = await CreateController().RevokeRefreshToken(
                "their-token",
                new() { UserId = "other-user" },
                CancellationToken.None);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task ConsoleRevokingAnotherUsersSessionProceedsWhenTheCallerMayManageThem()
        {
            _accessGrant.Setup(d => d.IsConsoleCaller()).Returns(true);
            _accessGrant.Setup(d => d.AuthorizeManageUserAsync("other-user")).ReturnsAsync(true);
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync("other-user", It.IsAny<CancellationToken>()))
                .ReturnsAsync("their-current");
            var response = new RevokeSessionResponse { SessionId = "their-session", Warnings = new List<string>() };
            _revocation.Setup(r => r.RevokeSessionAsync("their-session", "other-user", "their-current", "admin", It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);

            var result = await CreateController().RevokeSession(
                "their-session",
                new() { UserId = "other-user", Reason = "admin" },
                CancellationToken.None);

            result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(response);
        }

        [Fact]
        public async Task RevokingOwnSessionNeverAsksAccessGrant()
        {
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync("current-session");
            _revocation.Setup(r => r.RevokeSessionAsync("old-session", ActorUserId, "current-session", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RevokeSessionResponse { SessionId = "old-session", Warnings = new List<string>() });

            await CreateController().RevokeSession("old-session", new() { UserId = ActorUserId }, CancellationToken.None);

            _accessGrant.Verify(d => d.AuthorizeManageUserAsync(It.IsAny<string>()), Times.Never);
        }

        // ---------- a project's own token (Construct) acts on its own user only ----------

        [Fact]
        public async Task ProjectTokenMayNotRevokeAnotherUsersSession_EvenWhenAccessGrantWouldAllow()
        {
            _accessGrant.Setup(d => d.AuthorizeManageUserAsync("other-user")).ReturnsAsync(true);

            var result = await CreateController().RevokeSession(
                "their-session", new() { UserId = "other-user" }, CancellationToken.None);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            _accessGrant.Verify(d => d.AuthorizeManageUserAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ProjectTokenMayNotRevokeAnotherUsersRefreshToken()
        {
            var result = await CreateController().RevokeRefreshToken(
                "their-token", new() { UserId = "other-user" }, CancellationToken.None);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task ProjectTokenMayNotReadAnotherUsersSecurityData()
        {
            var controller = CreateController();

            (await controller.GetSummary("other-user", CancellationToken.None))
                .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            (await controller.GetUserSessions("other-user", CancellationToken.None)).Result
                .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            (await controller.GetSessionDetails(SessionId, "other-user", CancellationToken.None)).Result
                .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            (await controller.GetActivity(new SecurityController.GetActivityPayload { UserId = "other-user" }, CancellationToken.None))
                .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        [Fact]
        public async Task RevokeSession_NoBody_RevokesTheCallersOwnSession()
        {
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync("current-session");
            var response = new RevokeSessionResponse { SessionId = "old-session", Warnings = new List<string>() };
            _revocation.Setup(r => r.RevokeSessionAsync("old-session", ActorUserId, "current-session", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);

            var result = await CreateController().RevokeSession("old-session", null, CancellationToken.None);

            result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(response);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("some-user")]
        public async Task ClientCredentialTokenIsRefused(string? userId)
        {
            UseClientCredentialCaller();
            _accessGrant.Setup(d => d.IsConsoleCaller()).Returns(true);
            _accessGrant.Setup(d => d.AuthorizeManageUserAsync(It.IsAny<string>())).ReturnsAsync(true);

            var revoke = await CreateController().RevokeSession(SessionId, new() { UserId = userId }, CancellationToken.None);
            var revokeToken = await CreateController().RevokeRefreshToken("rt-1", new() { UserId = userId }, CancellationToken.None);
            var sessions = await CreateController().GetUserSessions(userId, CancellationToken.None);

            revoke.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            revokeToken.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            sessions.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        // ---------- a revoke that matches nothing ----------

        [Fact]
        public async Task RevokeSession_NotASessionOfTheUser_ReturnsBadRequestSessionNotFound()
        {
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync("current-session");
            _revocation.Setup(r => r.RevokeSessionAsync("unknown", ActorUserId, "current-session", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RevokeSessionResponse { SessionId = "unknown", Warnings = new List<string> { "session_not_found" } });

            var result = await CreateController().RevokeSession("unknown", new(), CancellationToken.None);

            result.Should().BeOfType<BadRequestObjectResult>()
                .Which.Value.Should().BeEquivalentTo(new { error = "session_not_found" });
        }

        [Fact]
        public async Task RevokeRefreshToken_NotATokenOfTheUser_ReturnsBadRequestRefreshTokenNotFound()
        {
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(ActorUserId, It.IsAny<CancellationToken>()))
                .ReturnsAsync("current-session");
            _revocation.Setup(r => r.RevokeRefreshTokenAsync("rt-x", ActorUserId, "current-session", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RevokeSessionResponse { Warnings = new List<string> { "refresh_token_not_found" } });

            var result = await CreateController().RevokeRefreshToken("rt-x", new(), CancellationToken.None);

            result.Should().BeOfType<BadRequestObjectResult>()
                .Which.Value.Should().BeEquivalentTo(new { error = "refresh_token_not_found" });
        }

        private static void UseClientCredentialCaller()
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: string.Empty, impersonated: false,
                isAuthenticated: true, requestUri: "https://test/security", organizationId: "org-1",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null, userName: null,
                phoneNumber: null, displayName: null, oauthToken: null, originalTenantId: "tenant-1",
                impersonationSessionId: null, applicationDomain: "test", clientId: "client-1"));
        }

        [Fact]
        public async Task GetActivity_DelegatesToActivityQueryService()
        {
            var response = new ActivityPageResponse
            {
                Items = new List<ActivityItemDto>
                {
                    new()
                    {
                        ItemId = "1",
                        UserId = ActorUserId,
                        ActorUserId = ActorUserId,
                        Category = UserActivityCategory.Auth,
                        Event = "LOGIN_SUCCESS",
                        CreatedDate = DateTime.UtcNow,
                    }
                },
                TotalCount = 1,
                Page = 0,
                PageSize = 25,
            };
            _activity.Setup(a => a.GetActivityPageAsync(
                    ActorUserId,
                    It.IsAny<GetActivitiesRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);

            var result = await CreateController().GetActivity(
                new Api.Controllers.SecurityController.GetActivityPayload
                {
                    Page = null,
                    PageSize = null,
                    SessionId = "session-1",
                    ClientId = null,
                    Events = new List<string> { "LOGIN_SUCCESS", "LOGIN_FAILURE", "SESSION_REVOKED" },
                    Outcomes = new List<string> { "Success" },
                    Categories = new List<UserActivityCategory> { UserActivityCategory.Auth },
                    From = null,
                    To = null,
                    Search = "ip",
                },
                CancellationToken.None);

            var ok = result.Should().BeOfType<OkObjectResult>().Subject;
            ok.Value.Should().BeSameAs(response);
            _activity.Verify(a => a.GetActivityPageAsync(
                ActorUserId,
                It.Is<GetActivitiesRequest>(r =>
                    r.Page == 0
                    && r.PageSize == 25
                    && r.Filter!.SessionId == "session-1"
                    && r.Filter.Events!.Contains("LOGIN_SUCCESS")
                    && r.Filter.Events!.Contains("LOGIN_FAILURE")
                    && r.Filter.Events!.Contains("SESSION_REVOKED")
                    && r.Filter.Outcomes!.Contains("Success")
                    && r.Filter.Categories!.Contains(UserActivityCategory.Auth)
                    && r.Filter.Search == "ip"),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        // ---------- RevokeUserSessions (#802): the loop, the counts and the one notification ----------

        private const string Target = "ada";
        private const string Admin = "os-admin";
        private const string CurrentSession = "admin-session";

        private readonly Mock<IBuiltInNotificationSender> _sender = new();
        private readonly List<string> _revokeOrder = [];

        private SecurityController CreateAdminController()
        {
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: Admin, impersonated: true,
                isAuthenticated: true, requestUri: "https://test/security", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null, userName: null,
                phoneNumber: null, displayName: null, oauthToken: null, originalTenantId: "root-tenant",
                impersonationSessionId: null, applicationDomain: "test"));
            _accessGrant.Setup(a => a.AuthorizeRevokeAllSessionsAsync(Target)).ReturnsAsync(true);
            _securityQuery.Setup(s => s.ResolveCurrentSessionIdAsync(Target, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CurrentSession);
            return new SecurityController(
                _securityQuery.Object, _revocation.Object, _activity.Object, _accessGrant.Object,
                _sender.Object, NullLogger<SecurityController>.Instance);
        }

        private void WithSessions(params string[] sessionIds) =>
            _securityQuery.Setup(s => s.GetUserSessionsAsync(Target, It.IsAny<CancellationToken>()))
                .ReturnsAsync(sessionIds.Select(id => new UserSessionDto { SessionId = id, UserId = Target }).ToList());

        private void Revoking(string sessionId, Func<RevokeSessionResponse> result) =>
            _revocation.Setup(r => r.RevokeSessionAsync(sessionId, Target, CurrentSession, "Lost laptop", false, CancellationToken.None))
                .Callback(() => _revokeOrder.Add(sessionId))
                .ReturnsAsync(result);

        private static RevokeSessionResponse Ended(params string[] warnings) =>
            new() { AlreadyRevoked = false, RevokedAt = DateTime.UtcNow, Warnings = [.. warnings] };

        private static Task<IActionResult> Revoke(SecurityController controller, string reason = "  Lost laptop  ") =>
            controller.RevokeUserSessions(Target, new RevokeUserSessionsRequest { Reason = reason });

        private static string Counts(IActionResult result) =>
            System.Text.Json.JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value);

        [Fact]
        public async Task H1_P1_EndsEverySessionOnceInOrder_WithTheTrimmedReasonAndNoPerSessionNotification()
        {
            WithSessions("s1", "s2");
            Revoking("s1", () => Ended());
            Revoking("s2", () => Ended());

            var result = await Revoke(CreateAdminController());

            Counts(result).Should().Be("""{"revokedSessions":2,"failedSessions":0}""");
            _revokeOrder.Should().Equal("s1", "s2");
            _securityQuery.Verify(s => s.GetUserSessionsAsync(Target, It.IsAny<CancellationToken>()), Times.Once);
            _revocation.Verify(r => r.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            _revocation.Verify(r => r.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData("throws", 0, 1)]
        [InlineData("refresh_token_revoke_skipped:db_unreachable", 0, 1)]
        [InlineData("cannot_revoke_current_session", 0, 1)]
        [InlineData("already_revoked", 0, 0)]
        [InlineData("session_not_found", 0, 0)]
        [InlineData("idp_session_revoke_failed", 1, 0)]
        [InlineData("timeline_event_publish_failed", 1, 0)]
        [InlineData("refresh_token_cache_remove_failed", 1, 0)]
        [InlineData("", 1, 0)]
        public async Task C8_C9_EachResultIsCountedAsTheTableSays(string result, int revoked, int failed)
        {
            WithSessions("s1");
            Revoking("s1", () => result switch
            {
                "throws" => throw new InvalidOperationException("store down"),
                "already_revoked" => new RevokeSessionResponse { AlreadyRevoked = true },
                "" => Ended(),
                _ => Ended(result),
            });

            var response = await Revoke(CreateAdminController());

            Counts(response).Should().Be($$"""{"revokedSessions":{{revoked}},"failedSessions":{{failed}}}""");
            _sender.Verify(s => s.SendAsync(It.IsAny<BuiltInNotification>()), revoked > 0 ? Times.Once() : Times.Never());
        }

        [Fact]
        public async Task Example2_C8_C10_AFailureDoesNotStopTheLoop_AndARepeatEndsWhatIsStillActive()
        {
            WithSessions("s1", "s2", "s3");
            Revoking("s1", () => Ended());
            Revoking("s2", () => throw new InvalidOperationException("store down"));
            Revoking("s3", () => Ended());
            var controller = CreateAdminController();

            Counts(await Revoke(controller)).Should().Be("""{"revokedSessions":2,"failedSessions":1}""");
            _revokeOrder.Should().Equal("s1", "s2", "s3");

            WithSessions("s2");
            Revoking("s2", () => Ended());
            Counts(await Revoke(controller)).Should().Be("""{"revokedSessions":1,"failedSessions":0}""");

            _securityQuery.Verify(s => s.GetUserSessionsAsync(Target, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _sender.Verify(s => s.SendAsync(It.IsAny<BuiltInNotification>()), Times.Exactly(2));
        }

        [Fact]
        public async Task H3_NoSessions_AnswersZero_EndsNothing_AndSendsNothing()
        {
            WithSessions();

            Counts(await Revoke(CreateAdminController())).Should().Be("""{"revokedSessions":0,"failedSessions":0}""");

            _revocation.Verify(r => r.RevokeSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            _sender.Verify(s => s.SendAsync(It.IsAny<BuiltInNotification>()), Times.Never);
        }

        [Fact]
        public async Task C14_EverySessionFailedOrWasGone_SendsNothing()
        {
            WithSessions("s1", "s2");
            Revoking("s1", () => Ended("cannot_revoke_current_session"));
            Revoking("s2", () => new RevokeSessionResponse { AlreadyRevoked = true });

            Counts(await Revoke(CreateAdminController())).Should().Be("""{"revokedSessions":0,"failedSessions":1}""");

            _sender.Verify(s => s.SendAsync(It.IsAny<BuiltInNotification>()), Times.Never);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public async Task H11_OneNotificationForTheWholeAction_WithTheExactContent(int sessionCount)
        {
            var ids = Enumerable.Range(1, sessionCount).Select(i => $"s{i}").ToArray();
            WithSessions(ids);
            foreach (var id in ids)
            {
                Revoking(id, () => Ended());
            }

            var sent = new List<BuiltInNotification>();
            _sender.Setup(s => s.SendAsync(It.IsAny<BuiltInNotification>())).Callback<BuiltInNotification>(sent.Add).ReturnsAsync(true);

            await Revoke(CreateAdminController());

            var notification = sent.Should().ContainSingle().Subject;
            notification.TenantId.Should().Be("tenant-1");
            notification.ConfigurationName.Should().Be(BuiltInNotificationNames.SessionRevoked);
            notification.UserIds.Should().Equal(Target);
            notification.IncludeImpersonatedActor.Should().BeFalse();
            var payload = notification.Payload.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
            payload.Keys.Should().BeEquivalentTo("event", "title", "description", "userId", "reason", "occurredAt");
            payload["event"].Should().Be(BuiltInNotificationNames.SessionRevoked);
            payload["title"].Should().Be("Session ended");
            payload["description"].Should().Be("Your sessions were ended.");
            payload["userId"].Should().Be(Target);
            payload["reason"].Should().Be("Lost laptop");
        }

        [Fact]
        public async Task H11_APartialFailureStillSendsTheOneNotification()
        {
            WithSessions("s1", "s2");
            Revoking("s1", () => Ended("refresh_token_revoke_skipped:db_unreachable"));
            Revoking("s2", () => Ended());

            Counts(await Revoke(CreateAdminController())).Should().Be("""{"revokedSessions":1,"failedSessions":1}""");

            _sender.Verify(s => s.SendAsync(It.Is<BuiltInNotification>(n => n.ConfigurationName == BuiltInNotificationNames.SessionRevoked)), Times.Once);
        }

        [Fact]
        public async Task C16_AThrowingSenderDoesNotChangeTheAnswer()
        {
            WithSessions("s1");
            Revoking("s1", () => Ended());
            _sender.Setup(s => s.SendAsync(It.IsAny<BuiltInNotification>())).ThrowsAsync(new InvalidOperationException("publisher down"));

            Counts(await Revoke(CreateAdminController())).Should().Be("""{"revokedSessions":1,"failedSessions":0}""");
        }

        [Fact]
        public async Task WithoutASender_TheSessionsStillEnd()
        {
            CreateAdminController(); // the admin context and mocks; the controller below has no sender
            var controller = new SecurityController(_securityQuery.Object, _revocation.Object, _activity.Object, _accessGrant.Object);
            WithSessions("s1");
            Revoking("s1", () => Ended());

            Counts(await Revoke(controller)).Should().Be("""{"revokedSessions":1,"failedSessions":0}""");
        }

        [Fact]
        public async Task C3_NotAnEnvironmentSession_IsRefusedBeforeAnythingIsRead()
        {
            var controller = CreateAdminController();
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: Admin, impersonated: false,
                isAuthenticated: true, requestUri: "https://test/security", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: null, userName: null,
                phoneNumber: null, displayName: null, oauthToken: null, originalTenantId: "tenant-1",
                impersonationSessionId: null, applicationDomain: "test"));

            var result = await Revoke(controller);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            _accessGrant.Verify(a => a.AuthorizeRevokeAllSessionsAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task C6_TheCallersOwnId_IsBadRequestWithTheHint()
        {
            var result = await CreateAdminController().RevokeUserSessions(Admin, new RevokeUserSessionsRequest { Reason = "Lost laptop" });

            result.Should().BeOfType<BadRequestObjectResult>()
                .Which.Value.Should().BeEquivalentTo(new { error = "cannot_revoke_own_sessions", hint = "POST /auth/logout-all" });
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ab ")]
        public async Task C1_AnInvalidReason_IsBadRequest_BeforeTheUserIsRead(string? reason)
        {
            var controller = CreateAdminController();

            var result = await controller.RevokeUserSessions(Target, reason is null ? null : new RevokeUserSessionsRequest { Reason = reason });

            result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeEquivalentTo(new { error = "invalid_reason" });
            _accessGrant.Verify(a => a.AuthorizeRevokeAllSessionsAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task C7_AnUnknownUser_IsNotFound()
        {
            var controller = CreateAdminController();
            _accessGrant.Setup(a => a.AuthorizeRevokeAllSessionsAsync(Target)).ReturnsAsync((bool?)null);

            var result = await Revoke(controller);

            result.Should().BeOfType<NotFoundObjectResult>().Which.Value.Should().BeEquivalentTo(new { error = "user_not_found" });
        }

        [Fact]
        public async Task C4_C5_ARefusedAccessGrant_IsForbidden_AndNoSessionIsRead()
        {
            var controller = CreateAdminController();
            _accessGrant.Setup(a => a.AuthorizeRevokeAllSessionsAsync(Target)).ReturnsAsync(false);

            var result = await Revoke(controller);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            _securityQuery.Verify(s => s.GetUserSessionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
