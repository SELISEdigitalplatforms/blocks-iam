using MongoDB.Bson.Serialization.Attributes;

namespace Iam.DomainService.Entities
{
    [BsonIgnoreExtraElements]
    public class BlackListInformation
    {
        public string Key { get; set; }
        public string Value { get; set; }

        /// <summary>Who added an email entry (an admin name, or "daily-refresh"). Not set on older entries.</summary>
        [BsonIgnoreIfNull]
        public string? AddedBy { get; set; }

        [BsonIgnoreIfNull]
        public DateTime? AddedDate { get; set; }

        /// <summary>Why a hard block was added. Only on entries an admin added.</summary>
        [BsonIgnoreIfNull]
        public string? Reason { get; set; }
    }
}
