using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Iam.DomainService.Users;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>
    /// The random values and digests behind an email code challenge. The code and the browser secret are never kept:
    /// only the code's HMAC (keyed with the tenant salt) and the secret's SHA-256 reach Redis.
    /// </summary>
    public static class EmailOtpSecrets
    {
        private const int CodeDigits = 6;
        private const int CodeUpperBound = 1_000_000;
        private const int ChallengeIdLength = 64;

        /// <summary>32 random bytes in lower-case hex.</summary>
        public static string NewChallengeId() => RandomHex(32);

        /// <summary>The browser secret: 32 random bytes in lower-case hex. Travels only in the HttpOnly cookie.</summary>
        public static string NewBrowserSecret() => RandomHex(32);

        /// <summary>6 digits from <see cref="RandomNumberGenerator"/>, leading zeros kept.</summary>
        public static string NewCode() =>
            RandomNumberGenerator.GetInt32(0, CodeUpperBound).ToString("D6", CultureInfo.InvariantCulture);

        /// <summary><c>HMAC-SHA256(key = tenant salt, "{challengeId}:{code}")</c> in lower-case hex.</summary>
        public static string CodeHmac(string tenantSalt, string challengeId, string code)
        {
            ArgumentException.ThrowIfNullOrEmpty(tenantSalt);
            var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(tenantSalt), Encoding.UTF8.GetBytes($"{challengeId}:{code}"));
            return Convert.ToHexString(mac).ToLowerInvariant();
        }

        /// <summary>SHA-256 of a value in lower-case hex: the browser secret as stored, and the email in key names.</summary>
        public static string Sha256Hex(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        /// <summary>Whether the cookie's secret is the one whose hash the challenge holds, compared in constant time.</summary>
        public static bool SecretMatches(string? secret, string? storedHash)
        {
            if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(storedHash))
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Sha256Hex(secret)),
                Encoding.ASCII.GetBytes(storedHash));
        }

        public static bool IsWellFormedChallengeId(string? challengeId) =>
            challengeId is { Length: ChallengeIdLength } && challengeId.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

        public static bool IsWellFormedCode(string? code) =>
            code is { Length: CodeDigits } && code.All(char.IsAsciiDigit);

        /// <summary>The email trimmed and lower-cased, when it is a valid address of at most 254 characters.</summary>
        public static bool TryNormalizeEmail(string? email, out string normalized)
        {
            normalized = email?.Trim().ToLowerInvariant() ?? string.Empty;
            return normalized.Length is > 0 and <= EmailOtpLimits.MaxEmailLength && UserIdentityRules.IsValidEmail(normalized);
        }

        private static string RandomHex(int bytes) =>
            Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
    }
}
