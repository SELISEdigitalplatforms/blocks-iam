using Blocks.Genesis;
using Blocks.Genesis.Entities.Os;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Authentication.DomainService.ApiVerification;

/// <summary>Counts the rules of the shared check that require MFA in the current environment, for all services.</summary>
public interface IApiVerificationMfaRuleCounter
{
    /// <summary>The number of rules with <c>RequireMfa</c> true. A failed read throws.</summary>
    Task<long> CountMfaRulesAsync(CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class ApiVerificationMfaRuleCounter : IApiVerificationMfaRuleCounter
{
    private readonly IDbContextProvider _dbContextProvider;

    public ApiVerificationMfaRuleCounter(IDbContextProvider dbContextProvider)
    {
        _dbContextProvider = dbContextProvider;
    }

    /// <inheritdoc />
    public Task<long> CountMfaRulesAsync(CancellationToken cancellationToken) =>
        _dbContextProvider
            .GetCollection<BsonDocument>(ApiVerificationRule.CollectionName)
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq(nameof(ApiVerificationRule.RequireMfa), true), cancellationToken: cancellationToken);
}
