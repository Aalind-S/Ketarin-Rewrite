using System.Net;

internal sealed class JobHttpClient : HttpClient
{
    internal const int MaxBufferedResponseBytes = 32 * 1024 * 1024;

    internal JobHttpClient(HttpMessageHandler handler, bool detailedNetworkLogging) : base(handler)
    {
        DetailedNetworkLogging = detailedNetworkLogging;
        // Bound text/metadata requests that buffer the entire response. Package downloads
        // use ResponseHeadersRead and stream the body, so large installers remain supported.
        MaxResponseContentBufferSize = MaxBufferedResponseBytes;
    }

    internal bool DetailedNetworkLogging { get; }
    internal GitHubAdditionalSources.ArtifactAuthorization? ArtifactAuthorization { get; init; }
}

internal static class DownloadRequest
{
    internal static void EnsureSuccess(HttpResponseMessage response, Uri requestedUrl)
    {
        if (response.IsSuccessStatusCode)
            return;

        var message = response.ReasonPhrase ?? response.StatusCode.ToString();
        throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({message}) ({SafeDisplayUrl(requestedUrl)}).",
            null, response.StatusCode);
    }

    // Keep ordinary URL diagnostics, but never display URI userinfo, fragments,
    // or queries with common credential/signature parameter names.
    internal static string SafeDisplayUrl(Uri uri)
    {
        var address = new UriBuilder(uri) { UserName = "", Password = "", Fragment = "" };
        var query = uri.Query.TrimStart('?');
        if (query.Split(['&', ';']).Any(part =>
            System.Text.RegularExpressions.Regex.IsMatch(WebUtility.UrlDecode(part.Split('=', 2)[0]),
                "auth|token|key|secret|sig|password|credential|session|cookie|header|code|jwt|ticket|policy|passphrase|bearer|(?:^|[-_])(?:pwd|passwd|sid)(?:$|[-_])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
            address.Query = "";
        return address.Uri.AbsoluteUri;
    }

    internal static int RetrySeconds { get; set; }
    internal static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(RetrySeconds is > 0 and <= 300 ? RetrySeconds : attempt);

    internal static string ApiHint(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return " Check whether the API token expired or was revoked.";
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0"))
        {
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
            return delay is { TotalSeconds: > 0 } wait
                ? $" API rate limit reached. Retry in {Math.Ceiling(wait.TotalSeconds)} seconds."
                : " API rate limit reached. Wait before retrying.";
        }
        return response.StatusCode == HttpStatusCode.Forbidden ? " Check the token permissions for this project." : "";
    }

    internal static bool ProtocolFailure(Exception error) => error is
        HttpIOException { HttpRequestError: HttpRequestError.HttpProtocolError }
        or HttpRequestException { HttpRequestError: HttpRequestError.HttpProtocolError }
        or HttpProtocolException || error.InnerException is HttpProtocolException;

    internal static bool CanRetryBody(Exception error) => ProtocolFailure(error) || error is HttpIOException
        { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError }
        || error is HttpRequestException { InnerException: OperationCanceledException };

    internal static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, Func<HttpRequestMessage> createRequest, int retryCount, CancellationToken cancellationToken,
        Action<string>? log, string purpose, HttpCompletionOption completion = HttpCompletionOption.ResponseHeadersRead)
    {
        try
        {
            var retryHttp11 = false;
            for (var attempt = 1; ; attempt++)
            {
                using var request = createRequest();
                if (retryHttp11)
                {
                    request.Version = HttpVersion.Version11;
                    request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
                }
                var requestedHost = request.RequestUri?.IdnHost;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                using var redirectTiming = (purpose is "metadata" or "download" or "variable page") && log is not null && requestedHost is not null
                    ? new HttpRedirectTiming(requestedHost, timer, client is not JobHttpClient jobClient || jobClient.DetailedNetworkLogging) : null;
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request, completion, cancellationToken);
                    var elapsed = timer.Elapsed;
                    if (purpose is "download" or "variable page" || elapsed >= TimeSpan.FromSeconds(2))
                    {
                        var finalHost = response.RequestMessage?.RequestUri?.IdnHost ?? requestedHost;
                        var host = finalHost == requestedHost ? finalHost : $"{requestedHost} \u2192 {finalHost}";
                        var hops = redirectTiming?.Describe(elapsed);
                        var phases = hops is null ? "" : $" Hops: {hops}.";
                        log?.Invoke($"{purpose} {request.Method} on {host} took {elapsed.TotalSeconds:F1}s (HTTP/{response.Version} {(int)response.StatusCode}).{phases}");
                        if (redirectTiming?.Detailed == true) log?.Invoke($"Network timing: {redirectTiming.DescribeNetwork()}");
                    }
                }
                catch (OperationCanceledException error) when (attempt <= retryCount
                    && !cancellationToken.IsCancellationRequested && error.InnerException is TimeoutException)
                {
                    log?.Invoke($"Response timed out. Retrying {purpose} request ({attempt + 1}/{retryCount + 1}).");
                    await Task.Delay(RetryDelay(attempt), cancellationToken);
                    continue;
                }
                catch (HttpRequestException error) when (attempt <= retryCount && !cancellationToken.IsCancellationRequested
                    && purpose == "download" && request.Method == HttpMethod.Get && request.Version.Major >= 2
                    && request.VersionPolicy != HttpVersionPolicy.RequestVersionExact && ProtocolFailure(error))
                {
                    retryHttp11 = true;
                    log?.Invoke("HTTP/2 request failed. Retrying the download over HTTP/1.1.");
                    await Task.Delay(RetryDelay(attempt), cancellationToken);
                    continue;
                }
                catch (HttpRequestException error) when (attempt <= retryCount && !cancellationToken.IsCancellationRequested
                    && (error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded
                        || error.InnerException is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }))
                {
                    log?.Invoke($"Connection interrupted. Retrying {purpose} request ({attempt + 1}/{retryCount + 1}).");
                    await Task.Delay(RetryDelay(attempt), cancellationToken);
                    continue;
                }
                var retryAfter = response.Headers.RetryAfter;
                var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date
                    ? date - DateTimeOffset.UtcNow
                    : RetryDelay(attempt));
                var retryTimeout = response.StatusCode == HttpStatusCode.RequestTimeout
                    && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
                if (attempt > retryCount || retryAfter is not null && delay > TimeSpan.FromSeconds(10)
                    || !retryTimeout && response.StatusCode is not (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.GatewayTimeout or HttpStatusCode.TooManyRequests))
                {
                    return response;
                }

                log?.Invoke($"HTTP {(int)response.StatusCode}. Retrying {purpose} request ({attempt + 1}/{retryCount + 1}).");
                response.Dispose();
                // An expired HTTP date should fall back to backoff. Explicit Retry-After: 0 remains immediate.
                await Task.Delay(delay < TimeSpan.Zero ? RetryDelay(attempt) : delay, cancellationToken);
            }
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException(
                $"No {purpose} response within {client.Timeout.TotalSeconds:g} seconds.", error);
        }
    }
}
