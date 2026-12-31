namespace Authentication.DomainService.ApiVerification;

/// <summary>
/// Body of <c>POST mfa/api-verification/verify</c>. Both fields are optional: a missing or empty one is answered
/// <c>invalid</c>, not 400. Anything else in the body (a user, method or environment) is ignored.
/// </summary>
public sealed class ApiVerificationMfaVerifyRequest
{
    /// <summary>The challenge ID from <c>mfa/generate</c>.</summary>
    public string? MfaId { get; set; }

    /// <summary>The code the user entered.</summary>
    public string? Code { get; set; }
}
