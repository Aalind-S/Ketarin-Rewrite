using System.Net;

internal sealed class RetryAfterFixture(HttpStatusCode status, string header) : HttpMessageHandler
{
    private int calls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = new HttpResponseMessage(++calls == 1 ? status : HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Retry-After", header);
        return Task.FromResult(response);
    }

    internal static async Task Run()
    {
        var saved = DownloadRequest.RetrySeconds;
        try
        {
            DownloadRequest.RetrySeconds = 30;
            foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable })
            foreach (var header in new[] { "Sat, 01 Jan 2000 00:00:00 GMT", "invalid", "0", "60" })
            {
                var handler = new RetryAfterFixture(status, header);
                using var client = new HttpClient(handler);
                using var stop = new CancellationTokenSource();
                var pending = DownloadRequest.SendAsync(client,
                    () => new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/"), 1, stop.Token, null, "download");
                // The handler replies synchronously. Cancel any pending delay without waiting 30 seconds.
                stop.Cancel();
                try
                {
                    using var result = await pending;
                    if (header == "0" && handler.calls == 2 && result.IsSuccessStatusCode) continue;
                    if (header == "60" && handler.calls == 1 && result.StatusCode == status) continue;
                    throw new Exception($"Unexpected retry for {status}, Retry-After {header}, calls {handler.calls}");
                }
                catch (OperationCanceledException) when (header is not ("0" or "60") && handler.calls == 1) { }
            }
        }
        finally { DownloadRequest.RetrySeconds = saved; }
    }
}
