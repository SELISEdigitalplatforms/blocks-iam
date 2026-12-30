using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Users
{
    public interface IEmailWeakSignalMonitor
    {
        /// <summary>
        /// Notes an allowed new account's domain. Only logs (many sign-ups from one domain, a very new domain); it never
        /// refuses and never slows the sign-up: the domain age lookup runs in the background.
        /// </summary>
        void Record(string domain);
    }

    /// <summary>
    /// Weak signs of abuse, log only (design: decisions/iam.md "Email sign-up check v2", step 7). A new domain or a burst
    /// of sign-ups is normal for a real new company, so these are for review, not for refusing. Per instance and in
    /// memory: with several instances each counts its own share, which is enough to spot a burst.
    /// </summary>
    public sealed class EmailWeakSignalMonitor : IEmailWeakSignalMonitor
    {
        public const string RdapClientName = "email-domain-rdap";
        public const int BurstThreshold = 20;
        public static readonly TimeSpan BurstWindow = TimeSpan.FromHours(1);
        public static readonly TimeSpan YoungDomainAge = TimeSpan.FromDays(30);
        private static readonly TimeSpan AgeRecheck = TimeSpan.FromHours(24);
        private static readonly TimeSpan RdapTimeout = TimeSpan.FromSeconds(3);
        private const int MaxTrackedDomains = 50_000;

        private readonly ConcurrentDictionary<string, Burst> _bursts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> _ageCheckedUtc = new(StringComparer.Ordinal);
        private readonly IHttpClientFactory _httpClients;
        private readonly TimeProvider _time;
        private readonly ILogger<EmailWeakSignalMonitor> _logger;

        public EmailWeakSignalMonitor(IHttpClientFactory httpClients, ILogger<EmailWeakSignalMonitor> logger)
            : this(httpClients, TimeProvider.System, logger)
        {
        }

        public EmailWeakSignalMonitor(IHttpClientFactory httpClients, TimeProvider time, ILogger<EmailWeakSignalMonitor> logger)
        {
            _httpClients = httpClients;
            _time = time;
            _logger = logger;
        }

        public void Record(string domain)
        {
            if (RealEmailProviders.Contains(domain))
            {
                return;
            }

            var now = _time.GetUtcNow().UtcDateTime;
            CountBurst(domain, now);
            if (ShouldCheckAge(domain, now))
            {
                _ = Task.Run(() => CheckAgeAsync(domain, now));
            }
        }

        private void CountBurst(string domain, DateTime now)
        {
            Bound(_bursts);
            var burst = _bursts.AddOrUpdate(
                domain,
                _ => new Burst(now, 1),
                (_, current) => now - current.StartUtc > BurstWindow ? new Burst(now, 1) : current with { Count = current.Count + 1 });
            if (burst.Count == BurstThreshold)
            {
                _logger.LogWarning(
                    "Email weak sign: {Count} new accounts from domain {Domain} within {Minutes} minutes (log only)",
                    burst.Count, domain, (int)BurstWindow.TotalMinutes);
            }
        }

        private bool ShouldCheckAge(string domain, DateTime now)
        {
            if (_ageCheckedUtc.TryGetValue(domain, out var checkedUtc) && now - checkedUtc < AgeRecheck)
            {
                return false;
            }

            Bound(_ageCheckedUtc);
            _ageCheckedUtc[domain] = now;
            return true;
        }

        internal async Task CheckAgeAsync(string domain, DateTime now)
        {
            try
            {
                using var timeout = new CancellationTokenSource(RdapTimeout);
                var client = _httpClients.CreateClient(RdapClientName);
                using var response = await client.GetAsync($"https://rdap.org/domain/{Uri.EscapeDataString(domain)}", timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    return;
                }

                var registered = RegistrationDate(await response.Content.ReadAsStringAsync(timeout.Token));
                if (registered is not null && now - registered.Value < YoungDomainAge)
                {
                    _logger.LogWarning(
                        "Email weak sign: domain {Domain} was registered {Days} days ago (log only)",
                        domain, (int)(now - registered.Value).TotalDays);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                // Log only and best effort: an unknown age is simply not a sign.
                _logger.LogDebug(ex, "Email weak sign: domain age of {Domain} unknown", domain);
            }
        }

        /// <summary>The "registration" event date of an RDAP domain answer, or null when it has none.</summary>
        public static DateTime? RegistrationDate(string rdapJson)
        {
            using var document = JsonDocument.Parse(rdapJson);
            if (!document.RootElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in events.EnumerateArray())
            {
                if (item.TryGetProperty("eventAction", out var action)
                    && action.GetString() == "registration"
                    && item.TryGetProperty("eventDate", out var date)
                    && date.TryGetDateTime(out var value))
                {
                    return value.ToUniversalTime();
                }
            }

            return null;
        }

        // Bounded memory: drop everything rather than track ages; the counts restart.
        private static void Bound<T>(ConcurrentDictionary<string, T> map)
        {
            if (map.Count >= MaxTrackedDomains)
            {
                map.Clear();
            }
        }

        private sealed record Burst(DateTime StartUtc, int Count);
    }
}
