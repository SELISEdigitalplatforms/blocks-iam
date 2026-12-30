using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Users
{
    /// <summary>
    /// Runs the email domain refresh once a day across all instances: every hour each instance asks the shared lease
    /// whether the refresh is due, and only the one that takes it runs. Switched off with
    /// <c>EmailDomainRefresh:Enabled = false</c> (for example where the servers may not reach GitHub).
    /// </summary>
    public sealed class EmailDomainRefreshWorker : BackgroundService
    {
        public const string EnabledSetting = "EmailDomainRefresh:Enabled";
        public static readonly TimeSpan Every = TimeSpan.FromHours(24);
        public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
        public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(5);

        private readonly IEmailRefreshLeaseRepository _lease;
        private readonly IEmailDomainRefreshService _refresh;
        private readonly bool _enabled;
        private readonly ILogger<EmailDomainRefreshWorker> _logger;

        public EmailDomainRefreshWorker(
            IEmailRefreshLeaseRepository lease,
            IEmailDomainRefreshService refresh,
            IConfiguration configuration,
            ILogger<EmailDomainRefreshWorker> logger)
        {
            _lease = lease;
            _refresh = refresh;
            _enabled = configuration.GetValue(EnabledSetting, true);
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_enabled)
            {
                _logger.LogInformation("Email domain refresh is switched off ({Setting})", EnabledSetting);
                return;
            }

            try
            {
                // Let the service finish starting before the first check.
                await Task.Delay(StartDelay, stoppingToken);
                while (!stoppingToken.IsCancellationRequested)
                {
                    await RunOnceAsync(stoppingToken);
                    await Task.Delay(CheckInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        /// <summary>One check: take the lease if due, refresh, release. Never throws except on shutdown.</summary>
        public async Task RunOnceAsync(CancellationToken ct)
        {
            try
            {
                if (!await _lease.TryAcquireAsync(Every, LockFor, ct))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Email domain refresh: the lease could not be read; next try in an hour");
                return;
            }

            var result = await RefreshSafelyAsync(ct);
            await _lease.ReleaseAsync(result.Succeeded, result.Summary, CancellationToken.None);
        }

        private async Task<EmailDomainRefreshResult> RefreshSafelyAsync(CancellationToken ct)
        {
            try
            {
                return await _refresh.RefreshAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A download or database failure keeps the current list; the next hourly check tries again.
                _logger.LogError(ex, "Email domain refresh failed; the stored list is unchanged");
                return new EmailDomainRefreshResult(false, $"failed: {ex.GetType().Name}");
            }
        }
    }
}
