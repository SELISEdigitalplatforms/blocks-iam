using FluentAssertions;
using Iam.DomainService.Dtos;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace XUnitTest.IamTests.Shared
{
    /// <summary>
    /// IdentityConfigurations.ConfirmSsoSignUp is read through IAM's own view of the document. A project that
    /// never saved it has no field at all, which must read as "not set" (the repository then asks, true), never
    /// as false, which would silently keep today's auto-create.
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
