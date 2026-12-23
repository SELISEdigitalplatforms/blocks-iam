using Iam.DomainService.Utilities;
using Microsoft.Extensions.Logging;
using BCryptNet = BCrypt.Net.BCrypt;

namespace Authentication.DomainService.Authentication
{
    /// <summary>
    /// Verifies a cleartext password against a BCrypt hash, optionally combined with a per-tenant salt.
    /// Extracted from <c>AuthorizationFlowService</c> so the login orchestrator no longer needs BCrypt.
    /// </summary>
    public sealed class PasswordHasher
    {
        private readonly ILogger<PasswordHasher> _logger;

        public PasswordHasher(ILogger<PasswordHasher> logger)
        {
            _logger = logger;
        }

        public bool Verify(string? password, string? passwordHash, string? optionalSalt = null)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                return false;
            }

            // An account without a password (social only) costs the same time as one with.
            if (string.IsNullOrWhiteSpace(passwordHash))
            {
                return UnknownUserLoginGuard.VerifyAgainstDummy(password, optionalSalt);
            }

            try
            {
                return BCryptNet.Verify(BuildPasswordMaterial(password, optionalSalt), passwordHash);
            }
            catch (Exception ex) when (ex is BCrypt.Net.SaltParseException or ArgumentException)
            {
                // An unreadable stored hash costs one dummy check too, so it answers as slowly as a wrong password.
                _logger.LogWarning(ex, "Password hash is not a valid BCrypt hash format.");
                return UnknownUserLoginGuard.VerifyAgainstDummy(password, optionalSalt);
            }
        }

        private static string BuildPasswordMaterial(string password, string? optionalSalt)
        {
            return string.IsNullOrWhiteSpace(optionalSalt)
                ? password
                : $"{password}::{optionalSalt}";
        }
    }
}
