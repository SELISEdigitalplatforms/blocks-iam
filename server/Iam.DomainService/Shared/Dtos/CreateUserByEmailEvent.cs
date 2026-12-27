namespace Iam.DomainService.Dtos
{
    public class CreateUserByEmailEvent
    {
        public string Email { get; set; }
        public string EventQueue { get; set; }
        public string EventType { get; set; }
        public string OrganizationId { get; set; }
        public List<string> Roles { get; set; }
        public List<string> Permissions { get; set; }
        public string TenantId { get; set; }
        public bool ForceInvitation { get; set; }

        /// <summary>
        /// The sender understands an answer with <c>Success = false</c>. Without it a refused request
        /// gets no answer, because a sender that does not know the field reads any answer as a success.
        /// </summary>
        public bool ReportFailure { get; set; }

        /// <summary>The user who asked for the account; returned unchanged in the answer.</summary>
        public string? RequestedByUserId { get; set; }
    }
}
