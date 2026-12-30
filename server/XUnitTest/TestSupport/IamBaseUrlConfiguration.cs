using Microsoft.Extensions.Configuration;

namespace XUnitTest.TestSupport
{
    /// <summary>Configuration with this deployment's public address, or without one (<c>null</c>).</summary>
    internal static class IamBaseUrlConfiguration
    {
        public static IConfiguration With(string? iamBaseUrl) =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["BLOCKS_IAM_BASE_URL"] = iamBaseUrl })
                .Build();
    }
}
