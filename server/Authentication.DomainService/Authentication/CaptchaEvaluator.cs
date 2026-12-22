using System.Collections.Concurrent;
using Authentication.DomainService.Oidc.Repositories;
using Blocks.CaptchaDriver;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authentication.DomainService.Authentication
{
    public sealed class CaptchaEvaluator : ICaptchaEvaluator
    {
        /// <summary>Repeated errors for one tenant's unusable configuration are logged at most this often.</summary>
        public static readonly TimeSpan UnusableConfigurationLogInterval = TimeSpan.FromMinutes(1);

        private static readonly string[] SignInProviders = { "recaptcha", "hcaptcha" };

        private readonly ICaptchaService _captchaService;
        private readonly ICaptchaConfigurationService _captchaConfigurationService;
        private readonly ILogger<CaptchaEvaluator> _logger;
        private readonly TimeProvider _timeProvider;
        private readonly ConcurrentDictionary<string, DateTimeOffset> _lastUnusableLog = new(StringComparer.Ordinal);

        public CaptchaEvaluator(
            ICaptchaService captchaService,
            ICaptchaConfigurationService captchaConfigurationService,
            ILogger<CaptchaEvaluator>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _captchaService = captchaService;
            _captchaConfigurationService = captchaConfigurationService;
            _logger = logger ?? NullLogger<CaptchaEvaluator>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public Task<CaptchaConfiguration?> GetConfigurationAsync()
            => _captchaConfigurationService.GetCaptchaConfigurationAsync();

        public async Task<CaptchaConfiguration?> GetEnforcedConfigurationAsync()
        {
            var configuration = await _captchaConfigurationService.GetCaptchaConfigurationAsync();
            if (configuration == null || !configuration.IsEnable)
            {
                return null;
            }

            var missing = MissingForSignIn(configuration);
            if (missing == null)
            {
                return configuration;
            }

            LogUnusable(configuration.Provider, missing);
            return null;
        }

        /// <summary>
        /// What keeps an enabled configuration from being enforced on sign-in, or null when nothing does.
        /// </summary>
        public static string? MissingForSignIn(CaptchaConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            if (!SignInProviders.Contains(configuration.Provider?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                return "provider";
            }

            if (string.IsNullOrWhiteSpace(configuration.CaptchaKey))
            {
                return "site key";
            }

            return string.IsNullOrWhiteSpace(configuration.CaptchaSecret) && string.IsNullOrWhiteSpace(configuration.SecretId)
                ? "secret"
                : null;
        }

        public async Task<object> VerifyAsync(string captchaCode, string configurationName)
        {
            var response = await _captchaService.VerifyCaptchaAsync(new VerifyCaptchaRequest
            {
                VerificationCode = captchaCode,
                ConfigurationName = configurationName
            });

            if (!response.Verified)
            {
                // Never the code itself: it is a credential for the provider.
                _logger.LogWarning(
                    "Captcha verification failed for tenant {TenantId} with provider {Provider}",
                    BlocksContext.GetContext()?.TenantId, configurationName);
            }

            return new { Verified = response.Verified };
        }

        private void LogUnusable(string? provider, string missing)
        {
            var tenantId = BlocksContext.GetContext()?.TenantId ?? string.Empty;
            var key = $"{tenantId}|{provider}|{missing}";
            var now = _timeProvider.GetUtcNow();
            var logged = false;
            _lastUnusableLog.AddOrUpdate(
                key,
                _ =>
                {
                    logged = true;
                    return now;
                },
                (_, last) =>
                {
                    if (now - last < UnusableConfigurationLogInterval)
                    {
                        return last;
                    }

                    logged = true;
                    return now;
                });

            if (logged)
            {
                _logger.LogError(
                    "Captcha is enabled for tenant {TenantId} but not usable for sign-in (provider {Provider}, missing {Missing}); sign-in runs without captcha",
                    tenantId, provider, missing);
            }
        }
    }
}
