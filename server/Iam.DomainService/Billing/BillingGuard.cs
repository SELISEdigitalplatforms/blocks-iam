using System.Text.Json.Serialization;
using Blocks.Genesis;

namespace Iam.DomainService.Billing
{
    /// <summary>
    /// The operations IAM asks billing about before it does them (lower case, <c>&lt;service&gt;.&lt;thing&gt;.&lt;action&gt;</c>).
    /// IAM holds no plan logic: billing's operation rules decide, and an operation without a rule is allowed.
    /// Accounts are not limited: an environment's accounts are the users of the customer's application. The plan's members are the
    /// project's team, which OS checks when it invites someone.
    /// </summary>
    public static class BillingOperations
    {
        /// <summary>A new SSO identity provider (OAuth 2.0 / OIDC) configured for a tenant.</summary>
        public const string IdentityProviderCreate = "iam.identity-provider.create";
    }

    /// <summary>
    /// The <c>billing</c> object of a refusal, the same in every Blocks service:
    /// <c>{ code: "billing_denied", reason, operation, feature, limit, used, requested, plan, upgradeHint }</c>.
    /// </summary>
    public sealed class BillingRefusal
    {
        public const string DeniedCode = "billing_denied";

        public string Code { get; init; } = DeniedCode;
        public string? Reason { get; init; }
        public string? Operation { get; init; }
        public string? Feature { get; init; }

        /// <summary>The plan's limit; null means unlimited (or none applies).</summary>
        public decimal? Limit { get; init; }
        public decimal? Used { get; init; }
        public decimal? Requested { get; init; }
        public string? Plan { get; init; }
        public string? UpgradeHint { get; init; }

        /// <summary>Billing's user-facing English message; sent as <c>errors.billing</c>, not inside this object.</summary>
        [JsonIgnore]
        public string Message { get; init; } = "This operation is not included in the project's plan.";
    }

    /// <summary>What a billing check tells the caller: go on, or refuse with <see cref="Refusal"/>.</summary>
    public sealed record GuardOutcome(bool Allowed, BillingRefusal? Refusal)
    {
        /// <summary>Go on: billing allowed it, has no rule for it, is not configured or could not answer (fail open).</summary>
        public static GuardOutcome Proceed { get; } = new(true, null);

        public static GuardOutcome Deny(BillingRefusal refusal) => new(false, refusal ?? throw new ArgumentNullException(nameof(refusal)));

        public bool IsDenied => !Allowed;
    }

    /// <summary>
    /// Asks billing (in-process, <c>SeliseBlocks.BillingDriver.OS</c>) whether an operation may run. Never throws: billing not
    /// registered, an error answer, an exception or no answer within <see cref="BillingGuardClient.Timeout"/> all proceed and
    /// are logged once as a warning.
    /// </summary>
    public interface IBillingGuardClient
    {
        /// <summary>False when billing is not configured (<c>Billing:Enabled</c> is not true): every check proceeds without asking.</summary>
        bool IsConfigured { get; }

        /// <param name="tenantGroupId">The project (tenant group) id; billing's subject is <c>ext:&lt;id lower case&gt;</c>.</param>
        /// <param name="operation">See <see cref="BillingOperations"/>.</param>
        /// <param name="quantity">How many the caller is about to add.</param>
        /// <param name="current">How many the project holds now, when only the caller knows it.</param>
        /// <param name="scopeId">The environment's tenant id (lower case), when the operation is about one environment.</param>
        Task<GuardOutcome> CheckAsync(
            string tenantGroupId,
            string operation,
            decimal quantity = 1,
            decimal? current = null,
            string? scopeId = null,
            CancellationToken ct = default);
    }

    /// <summary>Billing is not configured: every operation proceeds.</summary>
    public sealed class NoOpBillingGuardClient : IBillingGuardClient
    {
        public bool IsConfigured => false;

        public Task<GuardOutcome> CheckAsync(
            string tenantGroupId, string operation, decimal quantity = 1, decimal? current = null, string? scopeId = null,
            CancellationToken ct = default) =>
            Task.FromResult(GuardOutcome.Proceed);
    }

    /// <summary>The refusal in IAM's error envelope (Genesis <c>BaseMutationResponse</c>) plus the <c>billing</c> object.</summary>
    public sealed class BillingDeniedMutationResponse : BaseMutationResponse
    {
        public BillingRefusal? Billing { get; set; }
    }

    public static class BillingRefusals
    {
        /// <summary>The key of the refusal's message in <c>errors</c>.</summary>
        public const string ErrorKey = "billing";

        /// <summary>The HTTP 403 body: <c>{ isSuccess: false, errors: { billing: message }, billing: {...} }</c>.</summary>
        public static BillingDeniedMutationResponse Response(BillingRefusal refusal)
        {
            ArgumentNullException.ThrowIfNull(refusal);
            return new BillingDeniedMutationResponse
            {
                IsSuccess = false,
                Errors = new Dictionary<string, string> { [ErrorKey] = refusal.Message },
                Billing = refusal
            };
        }
    }
}
