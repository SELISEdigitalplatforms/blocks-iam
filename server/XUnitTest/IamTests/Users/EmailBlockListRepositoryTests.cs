using Blocks.Genesis;
using FluentAssertions;
using Iam.DomainService.Entities;
using Iam.DomainService.Users;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using XUnitTest.TestSupport;

namespace XUnitTest.IamTests.Users
{
    public sealed class EmailBlockListRepositoryTests
    {
        private const string Connection = "mongodb://localhost:27017";
        private const string RootDb = "BlocksRootDb";

        private readonly Mock<IDbContextProvider> _db = new();
        private readonly Mock<IBlocksSecret> _secret = new();
        private readonly Mock<IMongoCollection<BlackListInformation>> _collection = MongoMock.Collection<BlackListInformation>();

        public EmailBlockListRepositoryTests()
        {
            _secret.SetupGet(s => s.DatabaseConnectionString).Returns(Connection);
            _secret.SetupGet(s => s.RootDatabaseName).Returns(RootDb);
            var database = MongoMock.Database();
            MongoMock.OnDatabase(database, EmailBlockListRepository.CollectionName, _collection);
            _db.Setup(d => d.GetDatabase(Connection, RootDb, false)).Returns(database.Object);
        }

        private EmailBlockListRepository Sut() => new(_db.Object, _secret.Object);

        private static string Render(FilterDefinition<BlackListInformation> filter) =>
            filter.Render(new RenderArgs<BlackListInformation>(BsonSerializer.LookupSerializer<BlackListInformation>(), BsonSerializer.SerializerRegistry)).ToString();

        [Fact]
        public async Task Find_ReadsOnlyEmailKeysOfTheRootDatabase()
        {
            FilterDefinition<BlackListInformation>? captured = null;
            _collection.Setup(c => c.FindAsync(It.IsAny<FilterDefinition<BlackListInformation>>(), It.IsAny<FindOptions<BlackListInformation, BlackListInformation>>(), It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<BlackListInformation>, FindOptions<BlackListInformation, BlackListInformation>, CancellationToken>((f, _, _) => captured = f)
                .ReturnsAsync(() => MongoMock.Cursor(Array.Empty<BlackListInformation>()));

            await Sut().FindAsync([EmailBlockKeys.Domain, "password"], ["temp.com"]);

            // A password entry with the same value must never be read as an email block.
            var rendered = Render(captured!);
            rendered.Should().Contain("emailDomain").And.NotContain("password");
        }

        [Fact]
        public async Task Find_NothingToLookFor_SkipsTheQuery()
        {
            (await Sut().FindAsync([EmailBlockKeys.Domain], [])).Should().BeEmpty();
            _db.Verify(d => d.GetDatabase(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        }

        [Fact]
        public async Task Add_RefusesAKeyThatIsNotAnEmailKey()
        {
            var act = () => Sut().AddAsync("password", ["123456"], "test");
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }
}
