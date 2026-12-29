using System.Security.Cryptography;
using System.Text;

namespace Iam.DomainService.Utilities
{
    /// <summary>
    /// Makes a caller-supplied value safe to put in a log line.
    /// </summary>
    public static class LogText
    {
        private const int FingerprintLength = 12;

        /// <summary>
        /// Removes line breaks, so a value taken from a request cannot end the current log entry and
        /// forge another one. A value without line breaks comes back unchanged.
        /// </summary>
        public static string? Clean(string? value)
        {
            // Always goes through Replace, with no early return: that is what code scanning recognises.
            return value?.Replace("\r", string.Empty).Replace("\n", string.Empty);
        }

        /// <summary>
        /// Stands in for a private value such as an email address: the first 12 hex characters of its SHA-256. Lines about the
        /// same value share a fingerprint, and the value itself never reaches the log. To find the
        /// lines about a known address, compute the fingerprint of its normalized form and search for it.
        /// </summary>
        public static string Fingerprint(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(hash, 0, FingerprintLength / 2).ToLowerInvariant();
        }
    }
}
