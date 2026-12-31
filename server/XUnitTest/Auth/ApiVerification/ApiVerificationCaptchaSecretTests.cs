using Authentication.DomainService.ApiVerification;
using Blocks.Genesis;
using Blocks.Secrets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace XUnitTest.Auth.ApiVerification;

/// <summary>
/// #819 §6.5: the captcha secret of the shared check comes from Blocks Secrets for the current environment, in a new
/// scope and a service context per call, and is never cached or logged. Every failure gives no secret (H8, C14, C17).
/// </summary>
public sealed class ApiVerificationCaptchaSecretTests : IDisposable
{
    private const string TenantId = "tenant-1";
    private const string SecretId = "captcha-secret-id";
    private const string SecretValue = "fictitious-captcha-secret-value";

    private readonly Mock<ISecretService> _secretService = new();
    private readonly CapturingLogger<ApiVerificationCaptchaSecret> _logger = new();
    private int _scopes;

    public ApiVerificationCaptchaSecretTests()
    {
        BlocksContext.IsTestMode = true;
        SetCaller(TenantId, userId: "user-1", isAuthenticated: true);
    }

    public void Dispose()
    {
        BlocksContext.SetContext(null);
    }

    private static void SetCaller(string? tenantId, string? userId, bool isAuthenticated, string organizationId = "org-1") =>
        BlocksContext.SetContext(tenantId is null
            ? null
            : BlocksContext.Create(
                tenantId: tenantId, roles: [], userId: userId, isAuthenticated: isAuthenticated,
                requestUri: "/api/iam/users/create", organizationId: organizationId, expireOn: DateTime.UtcNow.AddMinutes(5),
                email: string.Empty, permissions: [], userName: string.Empty, phoneNumber: string.Empty,
                displayName: string.Empty, oauthToken: string.Empty, originalTenantId: tenantId));

    private ApiVerificationCaptchaSecret Create()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            Interlocked.Increment(ref _scopes);
            return _secretService.Object;
        });
        return new ApiVerificationCaptchaSecret(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _logger);
    }

    [Fact] // H8
    public async Task Returns_the_value_read_under_a_named_service_context_of_the_current_environment()
    {
        BlocksContext? observed = null;
        _secretService.Setup(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>()))
            .Callback(() => observed = BlocksContext.GetContext())
            .ReturnsAsync(SecretValue);

        (await Create().GetAsync(SecretId, CancellationToken.None)).Should().Be(SecretValue);

        observed!.TenantId.Should().Be(TenantId);
        observed.OrganizationId.Should().Be("org-1");
        observed.IsAuthenticated.Should().BeTrue();
        observed.UserId.Should().Be("blocks-iam-api-verification");
        BlocksContext.GetContext()!.UserId.Should().Be("user-1", "the caller's context is put back");
    }

    [Fact] // H8: also on a public API, where nobody is signed in
    public async Task Works_for_an_anonymous_caller_of_the_environment()
    {
        SetCaller(TenantId, userId: string.Empty, isAuthenticated: false, organizationId: string.Empty);
        BlocksContext? observed = null;
        _secretService.Setup(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>()))
            .Callback(() => observed = BlocksContext.GetContext())
            .ReturnsAsync(SecretValue);

        (await Create().GetAsync(SecretId, CancellationToken.None)).Should().Be(SecretValue);
        observed!.OrganizationId.Should().Be("default");
    }

    [Fact] // no caching, a new scope per call
    public async Task Reads_again_on_every_call_in_a_new_scope()
    {
        _secretService.Setup(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>())).ReturnsAsync(SecretValue);
        var secret = Create();

        await secret.GetAsync(SecretId, CancellationToken.None);
        await secret.GetAsync(SecretId, CancellationToken.None);

        _secretService.Verify(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>()), Times.Exactly(2));
        _scopes.Should().Be(2);
    }

    [Theory] // C14
    [InlineData("")]
    [InlineData("  ")]
    public async Task An_empty_id_gives_no_secret_without_a_read(string secretId)
    {
        (await Create().GetAsync(secretId, CancellationToken.None)).Should().BeNull();
        _secretService.VerifyNoOtherCalls();
    }

    [Fact] // C14
    public async Task No_environment_in_the_context_gives_no_secret_without_a_read()
    {
        SetCaller(null, null, false);

        (await Create().GetAsync(SecretId, CancellationToken.None)).Should().BeNull();
        _secretService.VerifyNoOtherCalls();
    }

    public static TheoryData<string> Failures() => ["not-found", "denied", "state", "vault", "other", "empty", "null"];

    [Theory] // C14, C17
    [MemberData(nameof(Failures))]
    public async Task A_missing_empty_or_unreadable_secret_gives_no_secret_and_no_value_in_logs(string failure)
    {
        var setup = _secretService.Setup(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>()));
        switch (failure)
        {
            case "not-found": setup.ThrowsAsync(new SecretNotFoundException(SecretId)); break;
            case "denied": setup.ThrowsAsync(new SecretAccessDeniedException("not-in-access-list")); break;
            case "state": setup.ThrowsAsync(new SecretStateException(SecretStatuses.Locked, "read value")); break;
            case "vault": setup.ThrowsAsync(new SecretVaultException("vault unreachable", "Get", SecretId, new InvalidOperationException())); break;
            case "other": setup.ThrowsAsync(new InvalidOperationException(SecretValue)); break;
            case "empty": setup.ReturnsAsync(string.Empty); break;
            default: setup.ReturnsAsync((string)null!); break;
        }

        (await Create().GetAsync(SecretId, CancellationToken.None)).Should().BeNull();

        foreach (var line in _logger.Lines)
        {
            line.Split(" | ")[0].Should().NotContain(SecretValue);
        }
    }

    [Fact] // cancellation is not swallowed
    public async Task Cancellation_is_passed_on()
    {
        _secretService.Setup(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());

        await FluentActions.Awaiting(() => Create().GetAsync(SecretId, CancellationToken.None)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact] // C17: a successful read logs nothing of the value
    public async Task A_successful_read_logs_no_value()
    {
        _secretService.Setup(s => s.GetValueAsync(SecretId, It.IsAny<CancellationToken>())).ReturnsAsync(SecretValue);

        await Create().GetAsync(SecretId, CancellationToken.None);

        string.Join("\n", _logger.Lines).Should().NotContain(SecretValue);
    }
}
