using System.Net;
using FluentAssertions;
using Idp.DomainService.Oidc.Services;

namespace XUnitTest.Auth.Oidc
{
    // The tenant public certificate is fetched anonymously first; only an Azure Blob URL that refuses anonymous
    // access is retried with an Entra token. These pin down when that retry happens.
    public class JwksBlobAccessTests
    {
        [Theory]
        [InlineData("https://stexample.blob.core.windows.net/c/Public/x.pfx", true)]
        [InlineData("https://stexample.blob.core.chinacloudapi.cn/c/x.pfx", true)]
        [InlineData("https://STEXAMPLE.BLOB.CORE.WINDOWS.NET/c/x.pfx", true)]
        [InlineData("https://iam.example.org/.well-known/blocks-certs/blocks-public.pfx", false)]
        [InlineData("https://bucket.s3.amazonaws.com/x.pfx", false)]
        [InlineData("https://cdn.example.org/blob.core.pfx", false)]
        public void IsAzureBlobUri_matches_blob_hosts_only(string url, bool expected) =>
            JwksService.IsAzureBlobUri(new Uri(url)).Should().Be(expected);

        [Theory]
        [InlineData(HttpStatusCode.NotFound, true)]
        [InlineData(HttpStatusCode.Conflict, true)]
        [InlineData(HttpStatusCode.Unauthorized, true)]
        [InlineData(HttpStatusCode.Forbidden, true)]
        [InlineData(HttpStatusCode.InternalServerError, false)]
        [InlineData(HttpStatusCode.ServiceUnavailable, false)]
        public void IsAccessRefused_only_for_auth_and_missing(HttpStatusCode status, bool expected) =>
            JwksService.IsAccessRefused(status).Should().Be(expected);
    }
}
