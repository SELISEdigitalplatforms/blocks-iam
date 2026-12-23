namespace Blocks.CaptchaDriver;

/// <summary>
/// <see cref="IHttpClientService"/> implementation backed by <see cref="IHttpClientFactory"/>.
/// Every verification call is capped at <see cref="VerificationTimeout"/>: a provider that has not
/// answered by then counts as not verified, so a slow provider cannot hold a sign-in for long.
/// </summary>
public sealed class HttpClientService : IHttpClientService
{
    /// <summary>The longest a captcha provider may take to answer one verification.</summary>
    public static readonly TimeSpan VerificationTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The named <see cref="HttpClient"/> the verification calls use.</summary>
    public const string ClientName = nameof(CaptchaDriver);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeSpan _timeout;

    public HttpClientService(IHttpClientFactory httpClientFactory)
        : this(httpClientFactory, VerificationTimeout)
    {
    }

    /// <summary>For tests: a shorter cap than <see cref="VerificationTimeout"/>.</summary>
    public HttpClientService(IHttpClientFactory httpClientFactory, TimeSpan timeout)
    {
        _httpClientFactory = httpClientFactory;
        _timeout = timeout;
    }

    /// <inheritdoc />
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage? request, string? contentType)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (contentType is null)
        {
            throw new ArgumentNullException(nameof(contentType));
        }

        var client = _httpClientFactory.CreateClient(ClientName);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Content-Type", contentType);

        // The default completion option buffers the body, so the cap covers the whole answer.
        using var timeout = new CancellationTokenSource(_timeout);
        return await client.SendAsync(request, timeout.Token);
    }
}
