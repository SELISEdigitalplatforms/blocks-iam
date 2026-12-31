using System.Globalization;
using Blocks.Genesis;
using StackExchange.Redis;

namespace Authentication.DomainService.EmailOtp
{
    /// <summary>One email code challenge as Redis holds it. The code and the browser secret appear only as digests.</summary>
    public sealed class EmailOtpChallenge
    {
        public required string ChallengeId { get; init; }
        public required string TenantId { get; init; }
        public required string Email { get; init; }
        public required string CodeHmac { get; init; }
        public required string SecretHash { get; init; }
        public int WrongCodes { get; init; }
        public long LastSentUnix { get; init; }
        public long ExpiresUnix { get; init; }
    }

    public enum EmailOtpCheckStatus
    {
        /// <summary>The right code: the challenge is gone and the email is returned.</summary>
        Verified,

        /// <summary>A wrong code, counted; the challenge stays.</summary>
        WrongCode,

        /// <summary>The wrong code that used up the last try: the challenge is gone.</summary>
        Spent,

        /// <summary>No such challenge (unknown, expired, used, spent).</summary>
        Missing,

        /// <summary>The browser secret does not match; nothing changed.</summary>
        BrowserMismatch
    }

    public sealed record EmailOtpCheckResult(EmailOtpCheckStatus Status, string? Email = null, int WrongCodes = 0);

    public enum EmailOtpResendStatus
    {
        Resent,
        TooSoon,
        Missing,
        BrowserMismatch
    }

    public sealed record EmailOtpResendResult(EmailOtpResendStatus Status, int RetryAfterSeconds = 0);

    /// <summary>Redis did not answer. The endpoints answer <c>503 otp_unavailable</c>, never "not found".</summary>
    public sealed class EmailOtpUnavailableException : Exception
    {
        public EmailOtpUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
    }

    public interface IEmailOtpChallengeStore
    {
        Task CreateAsync(EmailOtpChallenge challenge);

        Task<EmailOtpChallenge?> GetAsync(string tenantId, string challengeId);

        /// <summary>
        /// Counts, compares and deletes in one script: the right code deletes the challenge, and so does the wrong
        /// code that reaches <paramref name="maxWrongCodes"/>. A secret that does not match changes nothing.
        /// </summary>
        Task<EmailOtpCheckResult> CheckCodeAsync(string tenantId, string challengeId, string secretHash, string codeHmac, int maxWrongCodes);

        /// <summary>
        /// Puts a new code under the same id when the last send is at least <paramref name="cooldownSeconds"/> old.
        /// The expiry (the key's TTL) and the wrong-code count stay as they are.
        /// </summary>
        Task<EmailOtpResendResult> ResendAsync(string tenantId, string challengeId, string secretHash, string codeHmac, long nowUnix, int cooldownSeconds);

        Task DeleteAsync(string tenantId, string challengeId);
    }

    /// <summary>
    /// Challenges under <c>iam:{tenantId}:email-otp:challenge:{challengeId}</c>: a hash whose TTL (at most 300 s) is
    /// set with its fields. Every later change is one Lua script that first checks the key exists, so no script can
    /// create a key without a TTL.
    /// </summary>
    public sealed class EmailOtpChallengeStore : IEmailOtpChallengeStore
    {
        private const string TenantField = "tenant";
        private const string EmailField = "email";
        private const string CodeField = "code";
        private const string SecretField = "secret";
        private const string WrongField = "wrong";
        private const string SentField = "sent";
        private const string ExpiresField = "expires";

        // Returns {status, email-or-empty, wrong}. 0 verified, 1 wrong, 2 spent, -1 missing, -2 browser mismatch.
        private const string CheckScript = @"
if redis.call('EXISTS', KEYS[1]) == 0 then return {-1, '', 0} end
if redis.call('HGET', KEYS[1], 'secret') ~= ARGV[1] then return {-2, '', 0} end
if redis.call('HGET', KEYS[1], 'code') == ARGV[2] then
  local email = redis.call('HGET', KEYS[1], 'email')
  redis.call('DEL', KEYS[1])
  return {0, email, 0}
end
local wrong = redis.call('HINCRBY', KEYS[1], 'wrong', 1)
if wrong >= tonumber(ARGV[3]) then
  redis.call('DEL', KEYS[1])
  return {2, '', wrong}
end
return {1, '', wrong}";

        // Returns {status, retryAfter}. 0 resent, 1 too soon, -1 missing, -2 browser mismatch.
        private const string ResendScript = @"
if redis.call('EXISTS', KEYS[1]) == 0 then return {-1, 0} end
if redis.call('HGET', KEYS[1], 'secret') ~= ARGV[1] then return {-2, 0} end
local sent = tonumber(redis.call('HGET', KEYS[1], 'sent'))
local now = tonumber(ARGV[3])
local cooldown = tonumber(ARGV[4])
if now - sent < cooldown then return {1, cooldown - (now - sent)} end
redis.call('HSET', KEYS[1], 'code', ARGV[2], 'sent', ARGV[3])
return {0, 0}";

        private readonly ICacheClient _cacheClient;

        public EmailOtpChallengeStore(ICacheClient cacheClient)
        {
            _cacheClient = cacheClient;
        }

        public static string Key(string tenantId, string challengeId) =>
            $"iam:{RequireTenant(tenantId)}:email-otp:challenge:{challengeId}";

        public Task CreateAsync(EmailOtpChallenge challenge)
        {
            ArgumentNullException.ThrowIfNull(challenge);
            var key = Key(challenge.TenantId, challenge.ChallengeId);
            var ttl = TimeSpan.FromSeconds(Math.Max(1, challenge.ExpiresUnix - DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

            return GuardAsync(async () =>
            {
                var transaction = Database().CreateTransaction();
                var set = transaction.HashSetAsync(key,
                [
                    new HashEntry(TenantField, challenge.TenantId),
                    new HashEntry(EmailField, challenge.Email),
                    new HashEntry(CodeField, challenge.CodeHmac),
                    new HashEntry(SecretField, challenge.SecretHash),
                    new HashEntry(WrongField, challenge.WrongCodes),
                    new HashEntry(SentField, challenge.LastSentUnix),
                    new HashEntry(ExpiresField, challenge.ExpiresUnix)
                ]);
                var expire = transaction.KeyExpireAsync(key, ttl);
                if (!await transaction.ExecuteAsync())
                {
                    throw new EmailOtpUnavailableException("The email code challenge could not be stored.");
                }

                await Task.WhenAll(set, expire);
                return true;
            });
        }

        public Task<EmailOtpChallenge?> GetAsync(string tenantId, string challengeId) =>
            GuardAsync(async () =>
            {
                var entries = await Database().HashGetAllAsync(Key(tenantId, challengeId));
                if (entries.Length == 0)
                {
                    return null;
                }

                var fields = entries.ToDictionary(e => e.Name.ToString(), e => e.Value.ToString(), StringComparer.Ordinal);
                if (!fields.TryGetValue(TenantField, out var tenant)
                    || !fields.TryGetValue(EmailField, out var email)
                    || !fields.TryGetValue(CodeField, out var code)
                    || !fields.TryGetValue(SecretField, out var secret))
                {
                    return null;
                }

                return new EmailOtpChallenge
                {
                    ChallengeId = challengeId,
                    TenantId = tenant,
                    Email = email,
                    CodeHmac = code,
                    SecretHash = secret,
                    WrongCodes = ReadInt(fields, WrongField),
                    LastSentUnix = ReadLong(fields, SentField),
                    ExpiresUnix = ReadLong(fields, ExpiresField)
                };
            });

        public Task<EmailOtpCheckResult> CheckCodeAsync(string tenantId, string challengeId, string secretHash, string codeHmac, int maxWrongCodes) =>
            GuardAsync(async () =>
            {
                var result = AsArray(await Database().ScriptEvaluateAsync(
                    CheckScript,
                    [Key(tenantId, challengeId)],
                    [secretHash, codeHmac, maxWrongCodes]));
                var status = (int)result[0];
                var wrong = (int)result[2];
                return status switch
                {
                    0 => new EmailOtpCheckResult(EmailOtpCheckStatus.Verified, (string?)result[1]),
                    1 => new EmailOtpCheckResult(EmailOtpCheckStatus.WrongCode, WrongCodes: wrong),
                    2 => new EmailOtpCheckResult(EmailOtpCheckStatus.Spent, WrongCodes: wrong),
                    -2 => new EmailOtpCheckResult(EmailOtpCheckStatus.BrowserMismatch),
                    _ => new EmailOtpCheckResult(EmailOtpCheckStatus.Missing)
                };
            });

        public Task<EmailOtpResendResult> ResendAsync(string tenantId, string challengeId, string secretHash, string codeHmac, long nowUnix, int cooldownSeconds) =>
            GuardAsync(async () =>
            {
                var result = AsArray(await Database().ScriptEvaluateAsync(
                    ResendScript,
                    [Key(tenantId, challengeId)],
                    [secretHash, codeHmac, nowUnix, cooldownSeconds]));
                return (int)result[0] switch
                {
                    0 => new EmailOtpResendResult(EmailOtpResendStatus.Resent),
                    1 => new EmailOtpResendResult(EmailOtpResendStatus.TooSoon, (int)result[1]),
                    -2 => new EmailOtpResendResult(EmailOtpResendStatus.BrowserMismatch),
                    _ => new EmailOtpResendResult(EmailOtpResendStatus.Missing)
                };
            });

        public Task DeleteAsync(string tenantId, string challengeId) =>
            GuardAsync(() => Database().KeyDeleteAsync(Key(tenantId, challengeId)));

        private IDatabase Database() => _cacheClient.CacheDatabase();

        /// <summary>The array a script returned; a script that returned nothing reads as Redis not answering.</summary>
        public static RedisResult[] AsArray(RedisResult raw) =>
            (RedisResult[]?)raw ?? throw new EmailOtpUnavailableException("Redis returned no result.");

        internal static async Task<T> GuardAsync<T>(Func<Task<T>> action)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                throw new EmailOtpUnavailableException("Redis did not answer.", ex);
            }
        }

        private static int ReadInt(Dictionary<string, string> fields, string name) =>
            fields.TryGetValue(name, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

        private static long ReadLong(Dictionary<string, string> fields, string name) =>
            fields.TryGetValue(name, out var value) && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

        private static string RequireTenant(string? tenantId) =>
            string.IsNullOrWhiteSpace(tenantId)
                ? throw new InvalidOperationException("No tenant is available for the Redis key.")
                : tenantId;
    }
}
