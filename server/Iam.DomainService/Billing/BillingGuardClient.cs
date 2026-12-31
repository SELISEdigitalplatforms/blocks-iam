using BillingDriver;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Billing
{
    /// <summary>
    /// <see cref="IBillingGuardClient"/> over billing's in-process driver (<see cref="IBillingDriverService.Guard"/>), registered
    /// only when <c>Billing:Enabled</c> is true. Fails open: no driver, a refusal of the call itself (not a denial), an exception
    /// or no answer within <see cref="Timeout"/> proceed with one warning (operation, tenant group, reason; nothing secret).
    /// The driver is resolved per call from a new scope, so this singleton never holds a scoped billing service.
    /// </summary>
    public sealed class BillingGuardClient : IBillingGuardClient
    {
        /// <summary>The longest IAM waits for billing before it goes on without an answer.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

        /// <summary>Recorded as the caller in billing's audit entries.</summary>
        public const string Actor = "system:blocks-iam";

        private readonly IServiceScopeFactory _scopes;
        private readonly IConfiguration _configuration;
        private readonly ILogger<BillingGuardClient> _logger;

        public BillingGuardClient(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<BillingGuardClient> logger)
        {
            _scopes = scopes;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>Replaceable in tests.</summary>
        public TimeSpan Timeout { get; init; } = DefaultTimeout;

        public bool IsConfigured => true;

        public async Task<GuardOutcome> CheckAsync(
            string tenantGroupId,
            string operation,
            decimal quantity = 1,
            decimal? current = null,
            string? scopeId = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(tenantGroupId))
            {
                _logger.LogWarning("Billing guard skipped: no tenant group. operation={Operation}", operation);
                return GuardOutcome.Proceed;
            }

            var group = tenantGroupId.Trim().ToLowerInvariant();
            try
            {
                using var scope = _scopes.CreateScope();
                var billing = scope.ServiceProvider.GetService<IBillingDriverService>();
                if (billing is null)
                {
                    _logger.LogWarning("Billing guard skipped: billing is not registered. operation={Operation} tenantGroup={TenantGroup}", operation, group);
                    return GuardOutcome.Proceed;
                }

                var workspace = _configuration["Billing:Workspace"];
                var context = new BillingCallContext(string.IsNullOrWhiteSpace(workspace) ? "live" : workspace, Actor: Actor);
                var request = new GuardCheck("ext:" + group, operation, quantity, current, scopeId?.Trim().ToLowerInvariant());

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(Timeout);
                var response = await billing.Guard.CheckAsync(context, request, timeout.Token).WaitAsync(Timeout, ct).ConfigureAwait(false);

                if (response is null || !response.IsSuccess || response.Data is null)
                {
                    _logger.LogWarning(
                        "Billing guard proceeds: billing did not answer. operation={Operation} tenantGroup={TenantGroup} status={StatusCode} error={Error}",
                        operation, group, (int?)response?.StatusCode, response?.Error);
                    return GuardOutcome.Proceed;
                }

                var decision = response.Data;
                if (decision.Allowed)
                {
                    return GuardOutcome.Proceed;
                }

                _logger.LogInformation(
                    "Billing denied the operation. operation={Operation} tenantGroup={TenantGroup} reason={Reason} limit={Limit} used={Used} requested={Requested}",
                    operation, group, decision.Reason, decision.Limit, decision.Used, decision.Requested);
                return GuardOutcome.Deny(ToRefusal(decision, operation));
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                _logger.LogWarning("Billing guard proceeds: no answer within {Timeout}. operation={Operation} tenantGroup={TenantGroup}", Timeout, operation, group);
                return GuardOutcome.Proceed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Billing guard proceeds: the check failed. operation={Operation} tenantGroup={TenantGroup} errorType={ErrorType}",
                    operation, group, ex.GetType().Name);
                return GuardOutcome.Proceed;
            }
        }

        /// <summary>The <c>billing</c> object of the refusal, from billing's decision.</summary>
        public static BillingRefusal ToRefusal(GuardDecision decision, string operation)
        {
            ArgumentNullException.ThrowIfNull(decision);
            return new BillingRefusal
            {
                Reason = decision.Reason,
                Operation = string.IsNullOrWhiteSpace(decision.Operation) ? operation : decision.Operation,
                Feature = decision.Feature,
                Limit = decision.Limit,
                Used = decision.Used,
                Requested = decision.Requested,
                Plan = decision.Plan,
                UpgradeHint = decision.UpgradeHint,
                Message = string.IsNullOrWhiteSpace(decision.Message)
                    ? "This operation is not included in the project's plan."
                    : decision.Message
            };
        }
    }
}
