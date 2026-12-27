namespace Iam.DomainService.Shared.Dtos
{
    public class CreateUserByEmailPostEvent
    {
        public string Key { get; set; }
        public string UserId { get; set; }
        public string EventType { get; set; }
        public string TenantId { get; set; }
        public bool ForceInvitation { get; set; }
        public DateTime? KeyExpiresAtUtc { get; set; }

        /// <summary>False when the request was refused; then there is no <see cref="UserId"/> and no <see cref="Key"/>.</summary>
        public bool? Success { get; set; }

        /// <summary>Why the request was refused, as a code. Never the detail of the rule that matched.</summary>
        public string? FailureReason { get; set; }

        /// <summary>The requested address, on a refusal only: there is no user to look it up from.</summary>
        public string? Email { get; set; }

        public string? RequestedByUserId { get; set; }
    }
}
