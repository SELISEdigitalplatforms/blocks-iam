using System.Reflection;
using Blocks.Genesis.Entities.Iam;

namespace Authentication.DomainService.Shared.ResponseModel
{
    /// <summary>
    /// An identity provider as the identity-provider read API returns it: every stored field, plus its
    /// email domains. A subclass, so the API's secret-field filter covers it as it does the provider.
    /// </summary>
    public sealed class IdentityProviderResponse : IdentityProvider
    {
        private static readonly PropertyInfo[] CopiedProperties = typeof(IdentityProvider)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
            .ToArray();

        /// <summary>The stored domains; empty when the provider has none.</summary>
        public List<string> Domains { get; set; } = [];

        public static IdentityProviderResponse From(IdentityProvider provider, IReadOnlyList<string>? domains)
        {
            ArgumentNullException.ThrowIfNull(provider);
            // The required members are set here; the copy below then carries every other property as well.
            var response = new IdentityProviderResponse
            {
                Provider = provider.Provider,
                ProviderType = provider.ProviderType,
                ClientId = provider.ClientId,
                ClientSecret = provider.ClientSecret,
                TokenEndpointAuthMethod = provider.TokenEndpointAuthMethod,
            };
            foreach (var property in CopiedProperties)
                property.SetValue(response, property.GetValue(provider));

            response.Domains = domains?.ToList() ?? [];
            return response;
        }
    }
}
