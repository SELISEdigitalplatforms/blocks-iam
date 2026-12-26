using Iam.DomainService.Users;
using Moq;

namespace XUnitTest.IamTests.Users
{
    /// <summary>Answers the email domain blacklist lookup like the repository: the asked domains that are listed.</summary>
    internal static class EmailDomainBlackListStub
    {
        public static Mock<IUserRepository> WithBlackListedDomains(this Mock<IUserRepository> users, params string[] listed)
        {
            var set = listed.ToHashSet(StringComparer.Ordinal);
            users.Setup(u => u.GetBlackListedEmailDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()))
                .ReturnsAsync((IReadOnlyCollection<string> domains) => domains.Where(set.Contains).ToHashSet(StringComparer.Ordinal));
            return users;
        }
    }
}
