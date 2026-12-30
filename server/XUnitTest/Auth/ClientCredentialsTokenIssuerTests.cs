using Api.Security;
using Authentication.DomainService.Authentication;
using Authentication.DomainService.Entities;
using Authentication.DomainService.OAuth;
using Authentication.DomainService.OAuth.ResponseModel;
using Authentication.DomainService.OAuth.Services;
using Authentication.DomainService.Services;
using Blocks.Genesis;
using Blocks.Secrets;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using StackExchange.Redis;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Blocks.Genesis.Entities.Iam;

namespace XUnitTest.Auth
{
    public class ClientCredentialsTokenIssuerTests : IDisposable
    {
        private readonly Mock<IAuthenticationRepository> _authRepo = new();
        private readonly Mock<ICertificateProviderFactory> _certFactory = new();
        private readonly Mock<ICryptoService> _crypto = new();
        private readonly Mock<ICacheClient> _cache = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly Mock<ISecretService> _secrets = new(MockBehavior.Strict);

        public ClientCredentialsTokenIssuerTests()
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId: "tenant-1", roles: null, userId: "actor-1", impersonated: false,
                isAuthenticated: true, requestUri: "https://test", organizationId: "default",
                permissions: null, expireOn: DateTime.UtcNow.AddHours(1), email: "a@b.com",
                userName: "tester", phoneNumber: null, displayName: "T", oauthToken: null,
                originalTenantId: "tenant-1", impersonationSessionId: null, applicationDomain: "test"));
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private ClientCredentialsTokenIssuer Create()
        {
            var authService = new ClientCredentialAuthorizationService(
                _authRepo.Object, _certFactory.Object, _crypto.Object, _cache.Object, _tenants.Object,
                TestDoubles.ClientCredentialSecretTestDoubles.Resolver(_secrets));
            return new ClientCredentialsTokenIssuer(_authRepo.Object, authService);
        }

        private static HttpRequest MakeRequest(Dictionary<string, string>? form = null, string? authHeader = null)
        {
            var ctx = new DefaultHttpContext();
            var dict = (form ?? new Dictionary<string, string>())
                .ToDictionary(kv => kv.Key, kv => new StringValues(kv.Value));
            ctx.Request.Form = new FormCollection(dict);
            if (authHeader != null)
            {
                ctx.Request.Headers["Authorization"] = authHeader;
            }
            return ctx.Request;
        }

        private static readonly Dictionary<string, string> FormCredentials = new() { ["client_id"] = "c1", ["client_secret"] = "s1" };

        private static string Basic(string clientId, string clientSecret) =>
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));

        /// <summary>The status and body the API sends: written by MVC with the JSON settings of Program.cs.</summary>
        private static async Task<(int Status, JsonObject Body)> WriteAsync(IActionResult result)
        {
            var services = new ServiceCollection().AddLogging();
            services.AddControllers().AddJsonOptions(options => options.JsonSerializerOptions.TypeInfoResolver =
                (options.JsonSerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(SecretFieldsJsonModifier.Apply));
            await using var provider = services.BuildServiceProvider();
            using var body = new MemoryStream();
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Response.Body = body;

            await result.ExecuteResultAsync(new ActionContext(context, new RouteData(), new ActionDescriptor()));

            return (context.Response.StatusCode, JsonNode.Parse(body.ToArray())!.AsObject());
        }

        /// <summary>An error answer holds the error and its description only: no token field in either spelling.</summary>
        private static async Task ShouldBeErrorWithoutTokenAsync(IActionResult result, int status, string error)
        {
            var (sentStatus, body) = await WriteAsync(result);

            sentStatus.Should().Be(status);
            body.Select(field => field.Key).Should().Equal("error", "error_description");
            body["error"]!.GetValue<string>().Should().Be(error);
        }

        private void ArrangeValidClient(bool isActive = true)
        {
            const string certificatePassword = "pwd";
            using var rsa = RSA.Create(2048);
            using var certificate = new CertificateRequest("CN=blocks-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            var cacheDb = new Mock<IDatabase>();
            cacheDb.Setup(d => d.StringGet(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .Returns(certificate.Export(X509ContentType.Pkcs12, certificatePassword));
            _cache.Setup(c => c.CacheDatabase()).Returns(cacheDb.Object);
            _crypto.Setup(c => c.Hash(It.IsAny<byte[]>(), It.IsAny<bool>())).Returns("cache-key");
            _tenants.Setup(t => t.GetTenantByID("tenant-1")).Returns(new Tenant
            {
                TenantId = "tenant-1",
                ItemId = "tenant-item-1",
                DbConnectionString = string.Empty,
                JwtTokenParameters = new JwtTokenParameters
                {
                    Issuer = "https://issuer",
                    PrivateCertificatePassword = certificatePassword,
                    IssueDate = DateTime.UtcNow
                }
            });
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _authRepo.Setup(r => r.GetClientCredentialByIdAsync("c1")).ReturnsAsync(new ClientCredential
            {
                ItemId = "c1",
                OrganizationId = "default",
                ClientSecret = "s1",
                IsActive = isActive,
                AccessTokenValidForNumberMinutes = 15,
                Roles = ["svc-role"],
                Permissions = ["svc-permission"]
            });
        }

        // ---------- success (#805) ----------

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Issue_ValidClient_AnswersBothSpellings(bool basicHeader)
        {
            ArrangeValidClient();
            var request = basicHeader ? MakeRequest(authHeader: Basic("c1", "s1")) : MakeRequest(FormCredentials);
            var before = DateTime.UtcNow;

            var (status, body) = await WriteAsync(await Create().IssueAsync(request));

            status.Should().Be(StatusCodes.Status200OK);
            // The exact answer: a field that is renamed, removed or added fails here. Apps read these names.
            body.Select(field => field.Key).Should().BeEquivalentTo(
                "accessToken", "tokenType", "expiresIn", "expiresUtc", "access_token", "token_type", "expires_in");

            body["tokenType"]!.GetValue<string>().Should().Be("Bearer");
            body["expiresIn"]!.GetValueKind().Should().Be(JsonValueKind.Number);
            body["expiresIn"]!.GetValue<int>().Should().Be(15 * 60);
            body["expiresUtc"]!.GetValue<DateTime>().Should().BeCloseTo(before.AddMinutes(15), TimeSpan.FromSeconds(30));

            body["access_token"]!.GetValue<string>().Should().Be(body["accessToken"]!.GetValue<string>());
            body["token_type"]!.GetValue<string>().Should().Be("Bearer");
            body["expires_in"]!.GetValueKind().Should().Be(JsonValueKind.Number);
            body["expires_in"]!.GetValue<int>().Should().Be(15 * 60);

            var token = new JwtSecurityTokenHandler().ReadJwtToken(body["access_token"]!.GetValue<string>());
            token.Issuer.Should().Be("https://issuer");
            token.Claims.Should().Contain(c => c.Type == "client_id" && c.Value == "c1")
                .And.Contain(c => c.Type == BlocksContext.ROLES_CLAIM && c.Value == "svc-role")
                .And.Contain(c => c.Type == BlocksContext.PERMISSION_CLAIM && c.Value == "svc-permission");
        }

        /// <summary>The four fields apps already read are sent as they were before the standard names were added.</summary>
        [Fact]
        public async Task Issue_ValidClient_KeepsTheExistingFieldsAsTheyWere()
        {
            ArrangeValidClient();
            var result = await Create().IssueAsync(MakeRequest(FormCredentials));
            var sent = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ClientCredentialsTokenResponse>().Subject;

            var (_, before) = await WriteAsync(new OkObjectResult(new { sent.AccessToken, TokenType = "Bearer", sent.ExpiresIn, sent.ExpiresUtc }));
            var (_, now) = await WriteAsync(result);

            before.Count.Should().Be(4);
            foreach (var (name, value) in before)
            {
                now[name]!.ToJsonString().Should().Be(value!.ToJsonString(), name);
            }
        }

        [Theory]
        [InlineData("s1", StatusCodes.Status200OK)]
        [InlineData("wrong", StatusCodes.Status401Unauthorized)]
        public async Task TokenEndpoint_ClientCredentials_IsNeverCached(string secret, int status)
        {
            ArrangeValidClient();
            var endpoint = new OidcTokenEndpoint(null!, null!, Create(), null!, null!, NullLogger<OidcTokenEndpoint>.Instance);
            var request = MakeRequest(new() { ["client_id"] = "c1", ["client_secret"] = secret });

            var result = await endpoint.TokenAsync(GrantTypes.ClientCredential, request);

            (await WriteAsync(result)).Status.Should().Be(status);
            request.HttpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
            request.HttpContext.Response.Headers.Pragma.ToString().Should().Be("no-cache");
        }

        // ---------- errors ----------

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Issue_WrongSecret_Returns401WithoutToken(bool basicHeader)
        {
            ArrangeValidClient();
            var request = basicHeader
                ? MakeRequest(authHeader: Basic("c1", "wrong"))
                : MakeRequest(new() { ["client_id"] = "c1", ["client_secret"] = "wrong" });

            await ShouldBeErrorWithoutTokenAsync(await Create().IssueAsync(request), StatusCodes.Status401Unauthorized, "invalid_client");
        }

        [Fact]
        public async Task Issue_InactiveClient_Returns401WithoutToken()
        {
            ArrangeValidClient(isActive: false);

            await ShouldBeErrorWithoutTokenAsync(
                await Create().IssueAsync(MakeRequest(FormCredentials)), StatusCodes.Status401Unauthorized, "invalid_client");
        }

        [Theory]
        [InlineData("client_id")]
        [InlineData("client_secret")]
        public async Task Issue_OneCredentialMissing_Returns400WithoutToken(string missing)
        {
            ArrangeValidClient();
            var form = new Dictionary<string, string>(FormCredentials);
            form.Remove(missing);

            await ShouldBeErrorWithoutTokenAsync(await Create().IssueAsync(MakeRequest(form)), StatusCodes.Status400BadRequest, "invalid_client");
        }

        [Fact]
        public async Task Issue_MissingCredentials_ReturnsBadRequestInvalidClient()
        {
            var result = await Create().IssueAsync(MakeRequest());

            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status400BadRequest, "invalid_client");
            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            bad.Value.Should().BeEquivalentTo(new { error = "invalid_client", error_description = "Missing client authentication" });
        }

        [Fact]
        public async Task Issue_MalformedBasicAuthHeader_ReturnsBadRequestInvalidClient()
        {
            // No form creds and a malformed Basic header -> extraction leaves creds empty.
            var result = await Create().IssueAsync(MakeRequest(authHeader: "Basic !!!not-base64!!!"));

            result.Should().BeOfType<BadRequestObjectResult>();
            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status400BadRequest, "invalid_client");
        }

        [Fact]
        public async Task Issue_AuthConfigurationMissing_ReturnsServerError()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync((IdentityConfiguration)null!);

            var form = new Dictionary<string, string> { ["client_id"] = "c1", ["client_secret"] = "s1" };
            var result = await Create().IssueAsync(MakeRequest(form));

            var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            bad.Value.Should().BeEquivalentTo(new { error = "server_error", error_description = "Authentication configuration missing" });
            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status400BadRequest, "server_error");
        }

        [Fact]
        public async Task Issue_InvalidClient_Returns401()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _authRepo.Setup(r => r.GetClientCredentialByIdAsync("c1")).ReturnsAsync((ClientCredential)null!);

            var form = new Dictionary<string, string> { ["client_id"] = "c1", ["client_secret"] = "s1" };
            var result = await Create().IssueAsync(MakeRequest(form));

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status401Unauthorized, "invalid_client");
        }

        [Fact]
        public async Task Issue_BasicAuthHeader_Parsed_AndInvalidClientReturns401()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _authRepo.Setup(r => r.GetClientCredentialByIdAsync("basic-client")).ReturnsAsync((ClientCredential)null!);

            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("basic-client:basic-secret"));
            var result = await Create().IssueAsync(MakeRequest(authHeader: $"Basic {encoded}"));

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status401Unauthorized, "invalid_client");
            _authRepo.Verify(r => r.GetClientCredentialByIdAsync("basic-client"), Times.Once);
        }

        [Fact]
        public async Task Issue_SecretStoreUnavailable_Returns503TemporarilyUnavailable()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _authRepo.Setup(r => r.GetClientCredentialByIdAsync("c1"))
                .ReturnsAsync(new ClientCredential { ItemId = "c1", ClientSecret = string.Empty, ClientSecretReference = "cs-ref", IsActive = true });
            _secrets.Setup(s => s.GetValueAsync("cs-ref", It.IsAny<CancellationToken>())).ThrowsAsync(new SecretVaultException("down cs-ref", "get", "cs-ref"));

            var form = new Dictionary<string, string> { ["client_id"] = "c1", ["client_secret"] = "s1" };
            var result = await Create().IssueAsync(MakeRequest(form));

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
            obj.Value!.ToString().Should().Contain("temporarily_unavailable").And.NotContain("cs-ref");
            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable");
        }

        [Fact]
        public async Task Issue_ServerErrorFromTokenService_Returns400()
        {
            _authRepo.Setup(r => r.GetAuthenticationConfigurationAsync()).ReturnsAsync(new IdentityConfiguration());
            _authRepo.Setup(r => r.GetClientCredentialByIdAsync("c1"))
                .ReturnsAsync(new ClientCredential { ClientSecret = "s1", IsActive = true });
            // Tenant not resolvable -> cert/tenant resolution fails -> server_error (not invalid_client) -> 400 branch.
            _tenants.Setup(t => t.GetTenantByID(It.IsAny<string>())).Returns((Tenant)null!);

            var form = new Dictionary<string, string> { ["client_id"] = "c1", ["client_secret"] = "s1" };
            var result = await Create().IssueAsync(MakeRequest(form));

            var obj = result.Should().BeOfType<ObjectResult>().Subject;
            obj.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            await ShouldBeErrorWithoutTokenAsync(result, StatusCodes.Status400BadRequest, "server_error");
        }
    }
}
