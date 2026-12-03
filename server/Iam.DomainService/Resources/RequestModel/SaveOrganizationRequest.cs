using Iam.DomainService.Shared.Entities;
using Blocks.Genesis.Entities.Iam;

namespace Iam.DomainService.Resources
{
    public class SaveOrganizationRequest
    {
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public List<string> DefaultRoleForMembers { get; set; } = new List<string>();
        public List<string> DefaultPermissionsForMembers { get; set; } = new List<string>();
        public string? Email { get; set; }
        public string? PhoneNumber { get; set; }
        public string? WebsiteUrl { get; set; }
        public List<Address> Addresses { get; set; } = new List<Address>();
        /// <summary>
        /// Free-form extras. Tri-state: omitted (null) leaves the stored bag untouched, an empty
        /// object clears it, and a populated object replaces it wholesale. There is no per-key
        /// merge, so a client sends the complete bag it wants persisted.
        /// </summary>
        public Dictionary<string, object>? Attributes { get; set; }
        /// <summary>
        /// Free-form labels. Tri-state like <see cref="Attributes"/>: omitted (null) leaves the stored
        /// tags untouched, an empty list clears them, and a populated list replaces them wholesale.
        /// Blank entries are dropped, the rest trimmed and de-duplicated (case-sensitive).
        /// </summary>
        public List<string>? Tags { get; set; }
        public Theme? Theme { get; set; }
        public string? LogoUrl { get; set; }
        public string? LogoId { get; set; }
        public string? Industry { get; set; }
        public string? TimeZone { get; set; }
        public string? Currency { get; set; }
        public string? DateFormat { get; set; }
        public string? TimeFormat { get; set; }
        public string? Locale { get; set; }
        public bool? IsEnable { get; set; }
    }
}
