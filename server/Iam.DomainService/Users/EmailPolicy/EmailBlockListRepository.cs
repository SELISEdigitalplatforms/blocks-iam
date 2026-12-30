using Blocks.Genesis;
using Iam.DomainService.Entities;
using MongoDB.Driver;

namespace Iam.DomainService.Users
{
    /// <summary>The <c>Key</c> values of the global email block lists in <c>BlackListInformations</c>.</summary>
    public static class EmailBlockKeys
    {
        /// <summary>Soft: a throwaway domain (public lists, daily refresh). A tenant's allowed list can undo it.</summary>
        public const string Domain = "emailDomain";

        /// <summary>Soft: a throwaway mail server domain; a sign-up domain whose MX host is it (or under it) is refused.</summary>
        public const string MailServer = "emailMxHost";

        /// <summary>Hard: a domain a platform admin banned. No tenant can undo it.</summary>
        public const string BannedDomain = "emailDomainBanned";

        /// <summary>Hard: one address (canonical form) a platform admin banned. No tenant can undo it.</summary>
        public const string BannedAddress = "emailBanned";
    }

    public interface IEmailBlockListRepository
    {
        /// <summary>The entries with one of <paramref name="keys"/> whose value is one of <paramref name="values"/>.</summary>
        Task<IReadOnlyList<BlackListInformation>> FindAsync(IReadOnlyCollection<string> keys, IReadOnlyCollection<string> values, CancellationToken ct = default);

        /// <summary>Every value stored under <paramref name="key"/>.</summary>
        Task<IReadOnlySet<string>> GetValuesAsync(string key, CancellationToken ct = default);

        /// <summary>Adds the values under <paramref name="key"/>; a value already stored is left as it is.</summary>
        Task AddAsync(string key, IReadOnlyCollection<string> values, string addedBy, CancellationToken ct = default);
    }

    /// <summary>
    /// The email keys of the root database's <c>BlackListInformations</c> (the password blacklist shares the
    /// collection and is never read or written here). Global on purpose: one entry applies to every tenant.
    /// </summary>
    public sealed class EmailBlockListRepository : IEmailBlockListRepository
    {
        public const string CollectionName = "BlackListInformations";
        private const int WriteBatchSize = 1000;

        private static readonly HashSet<string> EmailKeys = new(StringComparer.Ordinal)
        {
            EmailBlockKeys.Domain, EmailBlockKeys.MailServer, EmailBlockKeys.BannedDomain, EmailBlockKeys.BannedAddress
        };

        private readonly IDbContextProvider _dbContextProvider;
        private readonly IBlocksSecret _blocksSecret;

        public EmailBlockListRepository(IDbContextProvider dbContextProvider, IBlocksSecret blocksSecret)
        {
            _dbContextProvider = dbContextProvider;
            _blocksSecret = blocksSecret;
        }

        public async Task<IReadOnlyList<BlackListInformation>> FindAsync(
            IReadOnlyCollection<string> keys, IReadOnlyCollection<string> values, CancellationToken ct = default)
        {
            if (keys.Count == 0 || values.Count == 0)
            {
                return [];
            }

            // No try/catch, like the password check: an outage fails the request instead of letting a blocked email in.
            var filter = Builders<BlackListInformation>.Filter.In(x => x.Key, keys.Where(EmailKeys.Contains))
                & Builders<BlackListInformation>.Filter.In(x => x.Value, values.Distinct(StringComparer.Ordinal));
            return await Collection().Find(filter).ToListAsync(ct);
        }

        public async Task<IReadOnlySet<string>> GetValuesAsync(string key, CancellationToken ct = default)
        {
            EnsureEmailKey(key);
            var values = await Collection()
                .Find(x => x.Key == key)
                .Project(x => x.Value)
                .ToListAsync(ct);
            return values.ToHashSet(StringComparer.Ordinal);
        }

        public async Task AddAsync(string key, IReadOnlyCollection<string> values, string addedBy, CancellationToken ct = default)
        {
            EnsureEmailKey(key);
            var now = DateTime.UtcNow;
            foreach (var batch in values.Distinct(StringComparer.Ordinal).Chunk(WriteBatchSize))
            {
                // Upsert by (Key, Value) with $setOnInsert: a value stored meanwhile is not duplicated or changed.
                var writes = batch.Select(value => new UpdateOneModel<BlackListInformation>(
                    Builders<BlackListInformation>.Filter.Eq(x => x.Key, key) & Builders<BlackListInformation>.Filter.Eq(x => x.Value, value),
                    Builders<BlackListInformation>.Update
                        .SetOnInsert(x => x.AddedBy, addedBy)
                        .SetOnInsert(x => x.AddedDate, now))
                { IsUpsert = true });
                await Collection().BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, ct);
            }
        }

        private static void EnsureEmailKey(string key)
        {
            if (!EmailKeys.Contains(key))
            {
                throw new ArgumentException("Only the email block list keys may be used here.", nameof(key));
            }
        }

        private IMongoCollection<BlackListInformation> Collection() =>
            _dbContextProvider
                .GetDatabase(_blocksSecret.DatabaseConnectionString, _blocksSecret.RootDatabaseName, false)
                .GetCollection<BlackListInformation>(CollectionName);
    }
}
