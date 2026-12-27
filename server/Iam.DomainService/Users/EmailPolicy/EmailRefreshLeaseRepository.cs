using Blocks.Genesis;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Iam.DomainService.Users
{
    /// <summary>The one shared state of the daily refresh: who runs it now, and when it last finished.</summary>
    [BsonIgnoreExtraElements]
    public sealed class EmailRefreshLease
    {
        [BsonId]
        public string Id { get; set; } = EmailRefreshLeaseRepository.LeaseId;
        public DateTime LockedUntilUtc { get; set; }
        public DateTime? LastSuccessUtc { get; set; }
        public string? LastResult { get; set; }
    }

    public interface IEmailRefreshLeaseRepository
    {
        /// <summary>
        /// Takes the refresh for <paramref name="lockFor"/> when it is due (no success within <paramref name="every"/>)
        /// and nobody holds it. Exactly one caller wins across every instance and host.
        /// </summary>
        Task<bool> TryAcquireAsync(TimeSpan every, TimeSpan lockFor, CancellationToken ct);

        /// <summary>Releases the lease; a success also starts the next waiting period.</summary>
        Task ReleaseAsync(bool succeeded, string result, CancellationToken ct);
    }

    /// <summary>Root database collection <c>EmailBlockListRefreshLeases</c>, one document.</summary>
    public sealed class EmailRefreshLeaseRepository : IEmailRefreshLeaseRepository
    {
        public const string CollectionName = "EmailBlockListRefreshLeases";
        public const string LeaseId = "emailDomain";
        private const int DuplicateKey = 11000;

        private readonly IDbContextProvider _dbContextProvider;
        private readonly IBlocksSecret _blocksSecret;

        public EmailRefreshLeaseRepository(IDbContextProvider dbContextProvider, IBlocksSecret blocksSecret)
        {
            _dbContextProvider = dbContextProvider;
            _blocksSecret = blocksSecret;
        }

        public async Task<bool> TryAcquireAsync(TimeSpan every, TimeSpan lockFor, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            var filter = Builders<EmailRefreshLease>.Filter;
            var due = filter.Eq(x => x.Id, LeaseId)
                & filter.Lt(x => x.LockedUntilUtc, now)
                & (filter.Eq(x => x.LastSuccessUtc, null) | filter.Lt(x => x.LastSuccessUtc, now - every));
            try
            {
                // Upsert: the first run creates the document. When it exists but is not due or is held, the filter
                // misses and the upsert's insert hits the same _id: a duplicate key, which means "not ours".
                var result = await Collection().UpdateOneAsync(
                    due,
                    Builders<EmailRefreshLease>.Update.Set(x => x.LockedUntilUtc, now + lockFor),
                    new UpdateOptions { IsUpsert = true },
                    ct);
                return result.ModifiedCount > 0 || result.UpsertedId is not null;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Code == DuplicateKey)
            {
                return false;
            }
        }

        public Task ReleaseAsync(bool succeeded, string result, CancellationToken ct)
        {
            var update = Builders<EmailRefreshLease>.Update
                .Set(x => x.LockedUntilUtc, DateTime.MinValue)
                .Set(x => x.LastResult, result);
            if (succeeded)
            {
                update = update.Set(x => x.LastSuccessUtc, DateTime.UtcNow);
            }

            return Collection().UpdateOneAsync(x => x.Id == LeaseId, update, cancellationToken: ct);
        }

        private IMongoCollection<EmailRefreshLease> Collection() =>
            _dbContextProvider
                .GetDatabase(_blocksSecret.DatabaseConnectionString, _blocksSecret.RootDatabaseName, false)
                .GetCollection<EmailRefreshLease>(CollectionName);
    }
}
