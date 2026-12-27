using Iam.DomainService.Users;
using Moq;

namespace XUnitTest.IamTests.Users
{
    /// <summary>
    /// An email check for tests of its callers: refuses an email whose domain (or a parent) is listed, as a throwaway
    /// domain, and allows everything else. The check's own rules are tested in EmailSignupPolicyTests.
    /// </summary>
    internal static class EmailPolicyStub
    {
        public static Mock<IEmailSignupPolicy> Blocking(params string[] domains) => Refusing(EmailRefusal.ThrowawayDomain, domains);

        public static Mock<IEmailSignupPolicy> Refusing(EmailRefusal refusal, params string[] domains)
        {
            var listed = domains.ToHashSet(StringComparer.Ordinal);
            var policy = new Mock<IEmailSignupPolicy>();
            policy.Setup(p => p.CheckAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<EmailCheckScope>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> emails, EmailCheckScope _, CancellationToken _) =>
                    (IReadOnlyDictionary<string, EmailDecision>)emails.Distinct(StringComparer.Ordinal).ToDictionary(
                        email => email,
                        email => EmailDomainRules.DomainCandidates(email).Any(listed.Contains) ? new EmailDecision(refusal) : EmailDecision.Allowed,
                        StringComparer.Ordinal));
            return policy;
        }
    }
}
