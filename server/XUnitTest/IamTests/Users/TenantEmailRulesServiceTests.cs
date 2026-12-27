using FluentAssertions;
using Iam.DomainService.Services;
using Iam.DomainService.Shared.Entities;
using Iam.DomainService.Users;
using Moq;

namespace XUnitTest.IamTests.Users
{
    public sealed class TenantEmailRulesServiceTests
    {
        private readonly Mock<IIdentityAccessManagementRepository> _repository = new();
        private TenantEmailRules? _saved;

        public TenantEmailRulesServiceTests()
        {
            _repository.Setup(r => r.SaveTenantEmailRulesAsync(It.IsAny<TenantEmailRules>(), It.IsAny<string?>()))
                .Callback<TenantEmailRules, string?>((rules, _) => _saved = rules)
                .ReturnsAsync(true);
        }

        private TenantEmailRulesService Sut() => new(_repository.Object);

        [Fact]
        public async Task Save_StoresEntriesInCompareForm_SortedAndWithoutDuplicates()
        {
            var result = await Sut().SaveAsync(new TenantEmailRules
            {
                AllowedEmailDomains = ["YopMail.com", "yopmail.com."],
                AllowedEmails = ["Contractor+x@GoogleMail.com"],
                OnlyEmailDomains = ["@company.de", "company.com"]
            });

            result.IsSuccess.Should().BeTrue();
            _saved!.AllowedEmailDomains.Should().Equal("yopmail.com");
            _saved.AllowedEmails.Should().Equal("contractor@gmail.com");
            _saved.OnlyEmailDomains.Should().Equal("company.com", "company.de");
        }

        [Fact]
        public async Task Save_OneBadEntry_RefusesTheWholeSave_AndNamesIt()
        {
            var result = await Sut().SaveAsync(new TenantEmailRules { OnlyEmailDomains = ["company.com", "*.evil.com"] });

            result.IsSuccess.Should().BeFalse();
            result.Errors!.Values.Should().ContainSingle(v => v.Contains("*.evil.com"));
            _repository.Verify(r => r.SaveTenantEmailRulesAsync(It.IsAny<TenantEmailRules>(), It.IsAny<string?>()), Times.Never);
        }

        [Fact]
        public async Task Save_TooManyEntries_IsRefused()
        {
            var domains = Enumerable.Range(0, TenantEmailRulesService.MaxEntriesPerList + 1).Select(i => $"d{i}.com").ToList();
            var result = await Sut().SaveAsync(new TenantEmailRules { AllowedEmailDomains = domains });
            result.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task Get_NoRulesSaved_GivesThreeEmptyLists()
        {
            var result = await Sut().GetAsync();
            result.EmailRules.OnlyEmailDomains.Should().BeEmpty();
            result.EmailRules.AllowedEmails.Should().BeEmpty();
        }
    }
}
