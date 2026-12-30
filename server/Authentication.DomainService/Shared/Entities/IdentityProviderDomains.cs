using MongoDB.Bson.Serialization.Attributes;

namespace Authentication.DomainService.Entities
{
    /// <summary>
    /// The email domains of one social identity provider, in the project database
    /// (<c>IdentityProviderDomains</c>). <see cref="ItemId"/> is the provider's ItemId. No record, or an
    /// empty list, means no domains. Domains are stored normalised, in the order they were first sent.
    /// </summary>
    [BsonIgnoreExtraElements]
    public sealed class IdentityProviderDomains
    {
        public const string CollectionName = "IdentityProviderDomains";

        [BsonId]
        public string ItemId { get; set; } = string.Empty;

        public List<string> Domains { get; set; } = [];

        public DateTime CreatedDate { get; set; }
        public DateTime LastUpdatedDate { get; set; }
        public string? CreatedBy { get; set; }
        public string? LastUpdatedBy { get; set; }
    }
}
