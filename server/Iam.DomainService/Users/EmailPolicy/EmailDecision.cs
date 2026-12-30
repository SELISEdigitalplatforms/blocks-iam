namespace Iam.DomainService.Users
{
    /// <summary>Which parts of the email check run.</summary>
    public enum EmailCheckScope
    {
        /// <summary>Tenant rules, then the global block lists and the mail server check.</summary>
        Full,

        /// <summary>Only the tenant's rules (SSO and social sign-up: the provider already checked the mailbox).</summary>
        TenantOnly
    }

    /// <summary>Why an email was refused. <see cref="None"/> means it may be used.</summary>
    public enum EmailRefusal
    {
        None,

        /// <summary>The tenant limits sign-ups to some domains and this is not one of them.</summary>
        NotInTenantDomains,

        /// <summary>Hard block: a platform admin banned this address.</summary>
        BannedAddress,

        /// <summary>Hard block: a platform admin banned this domain.</summary>
        BannedDomain,

        /// <summary>Soft block: a known throwaway domain.</summary>
        ThrowawayDomain,

        /// <summary>Soft block: the domain's mail server belongs to a throwaway service.</summary>
        ThrowawayMailServer,

        /// <summary>Soft block: the domain cannot receive mail at all.</summary>
        NoMailServer
    }

    public sealed record EmailDecision(EmailRefusal Refusal)
    {
        public static readonly EmailDecision Allowed = new(EmailRefusal.None);

        public bool IsAllowed => Refusal == EmailRefusal.None;

        /// <summary>
        /// What the user is told. A tenant refusal says to use the company email; every global refusal says the same
        /// neutral sentence, so it never tells an abuser which list or check stopped them.
        /// </summary>
        public string? Message => Refusal switch
        {
            EmailRefusal.None => null,
            EmailRefusal.NotInTenantDomains => EmailDomainRules.TenantOnlyDomainsMessage,
            _ => EmailDomainRules.BlockedEmailMessage
        };
    }
}
