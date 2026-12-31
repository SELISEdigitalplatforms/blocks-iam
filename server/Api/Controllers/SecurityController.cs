using Authentication.DomainService.Security.Contracts;
using Authentication.DomainService.Security.Models;
using Authentication.DomainService.Security.Services;
using Authentication.DomainService.Utilities;
using Blocks.Genesis;
using Iam.DomainService.Activity.RequestModel;
using Iam.DomainService.AccessGrant;
using Iam.DomainService.Dtos;
using Iam.DomainService.Notifications;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging.Abstractions;
using Blocks.Genesis.Entities.Iam;

namespace Api.Controllers
{
    /// <summary>
    /// Self-service security endpoints.
    /// All routes live under <c>/security</c>.
    /// </summary>
    [ApiController]
    [Route("security")]
    public class SecurityController : ControllerBase
    {
        private readonly ISecurityQueryService _securityQueryService;
        private readonly ISessionRevocationService _sessionRevocationService;
        private readonly IActivityQueryService _activityQueryService;
        private readonly IAccessGrantService _accessGrant;
        private readonly IBuiltInNotificationSender? _notificationSender;
        private readonly ILogger<SecurityController> _logger;

        // Warnings of the single-session sign-out, also used as error codes in the answers.
        private const string CannotRevokeCurrentSession = "cannot_revoke_current_session";
        private const string SessionNotFound = "session_not_found";

        private const int MinReasonLength = 3;
        private const int MaxReasonLength = 500;

        public SecurityController(
            ISecurityQueryService securityQueryService,
            ISessionRevocationService sessionRevocationService,
            IActivityQueryService activityQueryService,
            IAccessGrantService accessGrant,
            // Optional: registered by both hosts; without it the action ends sessions and notifies no one.
            IBuiltInNotificationSender? notificationSender = null,
            ILogger<SecurityController>? logger = null)
        {
            _securityQueryService = securityQueryService;
            _sessionRevocationService = sessionRevocationService;
            _activityQueryService = activityQueryService;
            _accessGrant = accessGrant;
            _notificationSender = notificationSender;
            _logger = logger ?? NullLogger<SecurityController>.Instance;
        }

        [HttpGet("summary")]
        [ProtectedEndPoint("blocks-iam::iam::security-audit")]
        public async Task<IActionResult> GetSummary([FromQuery] string? uid, CancellationToken ct)
        {
            var actor = ResolveActor(uid);
            if (!await MayActForAsync(actor).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }
            var summary = await _securityQueryService.GetSecuritySummaryAsync(actor, ct);
            return Ok(summary);
        }

        [HttpGet("sessions")]
        [ProtectedEndPoint("blocks-iam::iam::security-audit")]
        [RootConsoleApi]
        public async Task<ActionResult<IReadOnlyList<UserSessionDto>>> GetUserSessions([FromQuery] string? uid, CancellationToken ct)
        {
            var actor = ResolveActor(uid);
            if (!await MayActForAsync(actor).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }
            var sessions = await _securityQueryService.GetUserSessionsAsync(actor, ct);
            return Ok(sessions);
        }

        [HttpGet("sessions/{sessionId}")]
        [ProtectedEndPoint("blocks-iam::iam::security-audit")]
        [RootConsoleApi]
        public async Task<ActionResult<SessionDetailsDto>> GetSessionDetails(
            [FromRoute] string sessionId,
            [FromQuery] string? uid,
            CancellationToken ct)
        {
            var actor = ResolveActor(uid);
            if (!await MayActForAsync(actor).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            var details = await _securityQueryService.GetSessionDetailsAsync(actor, sessionId, ct);
            if (details.Overview == null)
            {
                return NotFound(new { error = SessionNotFound });
            }
            return Ok(details);
        }

        [HttpPost("sessions/{sessionId}/revoke", Name = "iam.session.revoke")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-security-audit")]
        [RootConsoleApi]
        public async Task<IActionResult> RevokeSession(
            [FromRoute] string sessionId,
            [FromBody] RevokeSessionRequest? req,
            CancellationToken ct)
        {
            var actor = ResolveActor(req?.UserId);
            if (!await MayActForAsync(actor).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            var currentSessionId = await _securityQueryService.ResolveCurrentSessionIdAsync(actor, ct);

            var result = await _sessionRevocationService.RevokeSessionAsync(
                sessionId, actor, currentSessionId, req?.Reason, ct);

            if (result.Warnings.Contains(CannotRevokeCurrentSession))
            {
                return BadRequest(new { error = CannotRevokeCurrentSession, hint = "POST /auth/logout" });
            }

            if (result.Warnings.Contains(SessionNotFound))
            {
                return BadRequest(new { error = SessionNotFound });
            }

            return Ok(result);
        }

        /// <summary>
        /// Ends every session of another user of this environment, with a reason, and sends that user one
        /// "Session ended" notification when at least one session ended. Only an environment session (the console
        /// inside an environment) may call it, never for itself (<c>POST /auth/logout-all</c> is for that).
        /// Each session ends through the single-session sign-out, which stores its audit record with the reason.
        /// </summary>
        /// <param name="userId">The user whose sessions end.</param>
        /// <param name="req">The reason, 3 to 500 characters after trimming.</param>
        /// <response code="200"><c>{ revokedSessions, failedSessions }</c>; a session that was already gone counts in neither.</response>
        /// <response code="400"><c>invalid_reason</c>, or <c>cannot_revoke_own_sessions</c> for the caller's own id.</response>
        /// <response code="403"><c>Access_Grant_Not_Allowed</c>: not an environment session, or the caller may not manage the user.</response>
        /// <response code="404"><c>user_not_found</c>.</response>
        [HttpPost("users/{userId}/sessions/revoke")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-security-audit")]
        public async Task<IActionResult> RevokeUserSessions(
            [FromRoute] string userId,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RevokeUserSessionsRequest? req)
        {
            var context = BlocksContext.GetContext();
            var caller = context?.UserId;
            if (string.IsNullOrWhiteSpace(caller) || context is not { Impersonated: true })
            {
                return GrantNotAllowed();
            }

            if (string.Equals(userId, caller, StringComparison.Ordinal))
            {
                return BadRequest(new { error = "cannot_revoke_own_sessions", hint = "POST /auth/logout-all" });
            }

            var reason = req?.Reason?.Trim();
            if (reason is null || reason.Length < MinReasonLength || reason.Length > MaxReasonLength)
            {
                return BadRequest(new { error = "invalid_reason" });
            }

            var allowed = await _accessGrant.AuthorizeRevokeAllSessionsAsync(userId).ConfigureAwait(false);
            if (allowed is null)
            {
                return NotFound(new { error = "user_not_found" });
            }

            if (allowed is false)
            {
                return GrantNotAllowed();
            }

            // A caller who disconnects does not stop a started loop: no request cancellation from here on.
            var sessions = await _securityQueryService.GetUserSessionsAsync(userId, CancellationToken.None).ConfigureAwait(false);
            var currentSessionId = await _securityQueryService.ResolveCurrentSessionIdAsync(userId, CancellationToken.None).ConfigureAwait(false);

            var revoked = 0;
            var failed = 0;
            foreach (var session in sessions)
            {
                var outcome = await EndSessionAsync(session.SessionId, userId, currentSessionId, reason).ConfigureAwait(false);
                if (outcome == SessionOutcome.Revoked)
                {
                    revoked++;
                }
                else if (outcome == SessionOutcome.Failed)
                {
                    failed++;
                }
            }

            if (revoked > 0)
            {
                await _notificationSender.TrySendAsync(SessionsEndedNotification(context.TenantId, userId, reason)).ConfigureAwait(false);
            }

            return Ok(new { revokedSessions = revoked, failedSessions = failed });
        }

        [HttpPost("refresh-tokens/{tokenId}/revoke")]
        // Deprecated: use "refresh-tokens/{tokenId}/revoke". Old shape kept as a compatibility alias.
        [HttpPost("revoke/refresh-tokens/{tokenId}")]
        [ProtectedEndPoint("blocks-iam::iam::mutate-security-audit")]
        public async Task<IActionResult> RevokeRefreshToken(
            [FromRoute] string tokenId,
            [FromBody] RevokeSessionRequest? req,
            CancellationToken ct)
        {
            var actor = ResolveActor(req?.UserId);
            if (!await MayActForAsync(actor).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            var currentSessionId = await _securityQueryService.ResolveCurrentSessionIdAsync(actor, ct);

            var result = await _sessionRevocationService.RevokeRefreshTokenAsync(
                tokenId, actor, currentSessionId, req?.Reason, ct);

            if (result.Warnings.Contains(CannotRevokeCurrentSession))
            {
                return BadRequest(new { error = CannotRevokeCurrentSession, hint = "POST /auth/logout" });
            }

            if (result.Warnings.Contains("refresh_token_not_found"))
            {
                return BadRequest(new { error = "refresh_token_not_found" });
            }

            return Ok(result);
        }

        [HttpPost("activity")]
        [ProtectedEndPoint("blocks-iam::iam::security-audit")]
        [RootConsoleApi]
        public async Task<IActionResult> GetActivity(
            [FromBody] GetActivityPayload payload,
            CancellationToken ct)
        {
            var actor = ResolveActor(payload?.UserId);
            if (!await MayActForAsync(actor).ConfigureAwait(false))
            {
                return GrantNotAllowed();
            }

            var req = new GetActivitiesRequest
            {
                Page = payload.Page ?? 0,
                PageSize = payload.PageSize ?? 25,
                Filter = new GetActivitiesFilter
                {
                    SessionId = payload.SessionId,
                    ClientId = payload.ClientId,
                    Events = payload.Events,
                    Outcomes = payload.Outcomes,
                    Categories = payload.Categories,
                    From = payload.From,
                    To = payload.To,
                    Search = payload.Search,
                },
            };

            var response = await _activityQueryService.GetActivityPageAsync(actor, req, ct);
            return Ok(response);
        }

        public sealed class GetActivityPayload
        {
            public int? Page { get; set; }
            public int? PageSize { get; set; }
            public string? SessionId { get; set; }
            public string? ClientId { get; set; }
            public List<string>? Events { get; set; }
            public List<string>? Outcomes { get; set; }
            public List<UserActivityCategory>? Categories { get; set; }
            public DateTime? From { get; set; }
            public DateTime? To { get; set; }
            public string? Search { get; set; }
            public string? UserId { get; set; }
        }

        /// <summary>
        /// Whose sessions and activity a call may read or revoke. A user may always act on themselves.
        /// Acting on another user is managing that user (access grant, R3), and only the Blocks OS console
        /// may do it: a project's own token, as an app such as Construct holds, acts on its own user alone.
        /// A token with no user, such as a client credential, acts on no one.
        /// </summary>
        private async Task<bool> MayActForAsync(string actor)
        {
            var caller = BlocksContext.GetContext()?.UserId;
            if (string.IsNullOrWhiteSpace(caller))
            {
                return false;
            }

            if (string.Equals(actor, caller, StringComparison.Ordinal))
            {
                return true;
            }

            return _accessGrant.IsConsoleCaller()
                && await _accessGrant.AuthorizeManageUserAsync(actor).ConfigureAwait(false);
        }

        private enum SessionOutcome
        {
            Revoked,
            Failed,
            AlreadyGone,
        }

        // One session of RevokeUserSessions, through the single-session sign-out without its own notification.
        private async Task<SessionOutcome> EndSessionAsync(string sessionId, string userId, string? currentSessionId, string reason)
        {
            RevokeSessionResponse result;
            try
            {
                result = await _sessionRevocationService.RevokeSessionAsync(
                    sessionId, userId, currentSessionId ?? string.Empty, reason, notifyUser: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The reason is not logged: it is free text from the admin.
                _logger.LogWarning(ex, "Ending session {SessionFingerprint} of a sign-out-everywhere failed", SecretLogMask.Fingerprint(sessionId));
                return SessionOutcome.Failed;
            }

            if (result.Warnings.Contains("refresh_token_revoke_skipped:db_unreachable")
                || result.Warnings.Contains(CannotRevokeCurrentSession))
            {
                return SessionOutcome.Failed;
            }

            return result.AlreadyRevoked || result.Warnings.Contains(SessionNotFound)
                ? SessionOutcome.AlreadyGone
                : SessionOutcome.Revoked;
        }

        // The one notification for a whole RevokeUserSessions action, to the user only (A5).
        private static BuiltInNotification SessionsEndedNotification(string? tenantId, string userId, string reason) =>
            new(tenantId,
                BuiltInNotificationNames.SessionRevoked,
                BuiltInNotificationSender.Recipients(userId),
                BuiltInNotificationSender.Payload(
                    BuiltInNotificationNames.SessionRevoked,
                    "Session ended",
                    "Your sessions were ended.",
                    fields: new Dictionary<string, object?> { ["userId"] = userId, ["reason"] = reason }),
                IncludeImpersonatedActor: false);

        private ObjectResult GrantNotAllowed() =>
            StatusCode(StatusCodes.Status403Forbidden, new { error = AccessGrantErrors.GrantNotAllowed });

        private static string ResolveActor(string? userIdOverride = null) =>
            !string.IsNullOrWhiteSpace(userIdOverride)
                ? userIdOverride
                : BlocksContext.GetContext()?.UserId ?? string.Empty;
    }
}