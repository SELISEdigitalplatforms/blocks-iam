namespace Authentication.DomainService.Security.Contracts
{
    /// <summary>Body of <c>POST security/users/{userId}/sessions/revoke</c>. Other fields are ignored.</summary>
    public sealed class RevokeUserSessionsRequest
    {
        /// <summary>Why the sessions end: 3 to 500 characters after trimming. Stored with each ended session and shown to the user.</summary>
        public string? Reason { get; set; }
    }
}
