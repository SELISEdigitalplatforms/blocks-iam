using Blocks.Genesis;
using Microsoft.Extensions.Logging;

namespace Iam.DomainService.Billing
{
    /// <summary>
    /// IAM's billing checks for a tenant (a project environment): finds the project (the tenant's group) the operation is billed
    /// to and asks <see cref="IBillingGuardClient"/>. Never throws; anything it cannot work out proceeds (fail open).
    /// The root tenant (the platform's own IAM, where OS users sign up) is not a billed project: its checks always proceed.
    /// </summary>
    public interface IIamBillingGuard
    {
        /// <param name="tenantId">The environment's tenant id; null or blank uses the request's tenant (BlocksContext).</param>
        Task<GuardOutcome> CheckAsync(string? tenantId, string operation, decimal quantity = 1, decimal? current = null, CancellationToken ct = default);
    }

    public sealed class IamBillingGuard : IIamBillingGuard
    {
        private readonly IBillingGuardClient _client;
        private readonly ITenants _tenants;
        private readonly ILogger<IamBillingGuard> _logger;

        public IamBillingGuard(IBillingGuardClient client, ITenants tenants, ILogger<IamBillingGuard> logger)
        {
            _client = client;
            _tenants = tenants;
            _logger = logger;
        }

        public async Task<GuardOutcome> CheckAsync(
            string? tenantId, string operation, decimal quantity = 1, decimal? current = null, CancellationToken ct = default)
        {
            if (!_client.IsConfigured)
            {
                return GuardOutcome.Proceed;
            }

            try
            {
                tenantId = string.IsNullOrWhiteSpace(tenantId) ? BlocksContext.GetContext()?.TenantId : tenantId;
                if (string.IsNullOrWhiteSpace(tenantId))
                {
                    _logger.LogWarning("Billing guard proceeds: no tenant. operation={Operation}", operation);
                    return GuardOutcome.Proceed;
                }

                var tenant = _tenants.GetTenantByID(tenantId);
                if (tenant is null)
                {
                    _logger.LogWarning("Billing guard proceeds: tenant not found. operation={Operation} tenant={TenantId}", operation, tenantId);
                    return GuardOutcome.Proceed;
                }

                if (tenant.IsRootTenant)
                {
                    return GuardOutcome.Proceed;
                }

                if (string.IsNullOrWhiteSpace(tenant.TenantGroupId))
                {
                    _logger.LogWarning("Billing guard proceeds: the tenant has no project (tenant group). operation={Operation} tenant={TenantId}", operation, tenantId);
                    return GuardOutcome.Proceed;
                }

                return await _client.CheckAsync(tenant.TenantGroupId, operation, quantity, current, tenantId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Billing guard proceeds: the check failed. operation={Operation} tenant={TenantId} errorType={ErrorType}",
                    operation, tenantId, ex.GetType().Name);
                return GuardOutcome.Proceed;
            }
        }
    }
}
