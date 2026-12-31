using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// The MFA part of the shared captcha and MFA check, for services other than blocks-iam (the HTTP version in Genesis
/// calls these). Both act only for the user of the token. A decided result is always 200; every other status means
/// "unavailable" to the caller. The MFA service is blocks-iam's own (see <c>ApiVerificationSetup</c>), the same
/// instance the check uses in process. No route name: these endpoints are never protected by the check themselves.
/// </summary>
[ApiController]
[Route("mfa/api-verification")]
public sealed class ApiVerificationMfaController : ControllerBase
{
    private const string Unavailable = "verification_unavailable";

    private readonly IApiVerificationMfa _mfa;
    private readonly ILogger<ApiVerificationMfaController> _logger;

    public ApiVerificationMfaController(IApiVerificationMfa mfa, ILogger<ApiVerificationMfaController> logger)
    {
        _mfa = mfa;
        _logger = logger;
    }

    /// <summary>Whether the user of the token has a usable MFA method: <c>{ "usable": true | false }</c>.</summary>
    [HttpGet("status")]
    [Authorize]
    public Task<IActionResult> GetStatus(CancellationToken cancellationToken) =>
        AnswerAsync("status", async () => Ok(new { usable = await _mfa.GetStatusAsync(cancellationToken) }));

    /// <summary>
    /// Checks the code of the user's own challenge: <c>{ "result": "valid" | "invalid" | "setup_required" | "locked" }</c>.
    /// </summary>
    [HttpPost("verify")]
    [Authorize]
    public Task<IActionResult> Verify([FromBody] ApiVerificationMfaVerifyRequest? request, CancellationToken cancellationToken) =>
        AnswerAsync("verify", async () =>
        {
            var result = await _mfa.VerifyAsync(request?.MfaId ?? string.Empty, request?.Code ?? string.Empty, cancellationToken);
            return Ok(new { result = ResultText(result) });
        });

    private async Task<IActionResult> AnswerAsync(string step, Func<Task<IActionResult>> answer)
    {
        Response.Headers.CacheControl = "no-store";

        var context = BlocksContext.GetContext();
        if (string.IsNullOrWhiteSpace(context?.UserId))
        {
            // A token without a user (a client credential): 401 with an empty body.
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return new EmptyResult();
        }

        try
        {
            return await answer();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The service never puts a code, challenge ID or secret into an exception.
            _logger.LogWarning(
                ex,
                "API verification MFA {Step} unavailable in environment {TenantId} for user {UserId}: {Failure}",
                step, context.TenantId, context.UserId, ex.GetType().Name);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = Unavailable });
        }
    }

    private static string ResultText(ApiVerificationMfaResult result) => result switch
    {
        ApiVerificationMfaResult.Valid => "valid",
        ApiVerificationMfaResult.SetupRequired => "setup_required",
        ApiVerificationMfaResult.Locked => "locked",
        _ => "invalid",
    };
}
