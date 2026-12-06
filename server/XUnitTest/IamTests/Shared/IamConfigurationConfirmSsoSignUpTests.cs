using FluentAssertions;
using Iam.DomainService.Dtos;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace XUnitTest.IamTests.Shared
{
    /// <summary>
    /// IdentityConfigurations.ConfirmSsoSignUp is read through IAM's own view of the document. A project that
    /// never saved it has no field at all. The repository treats the missing value as automatic creation.
    /// </summary>
    public class IamConfigurationConfirmSsoSignUpTests
    {
        [Fact]
        public void MissingField_ReadsAsNotSet()
        {
            var document = new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "IsOidcEnabled", true } };

            var view = BsonSerializer.Deserialize<IamConfiguration>(document);

            view.ConfirmSsoSignUp.Should().BeNull();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void StoredValue_ReadsBack(bool stored)
        {
            var document = new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "ConfirmSsoSignUp", stored } };

            var view = BsonSerializer.Deserialize<IamConfiguration>(document);

            view.ConfirmSsoSignUp.Should().Be(stored);
        }
    }
}
