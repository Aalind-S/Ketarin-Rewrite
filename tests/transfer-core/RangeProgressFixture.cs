using System.Net;

internal sealed class RangeProgressFixture : HttpMessageHandler
{
    private const int Size = 4 * 1024 * 1024;

    internal static async Task VerifyAsync()
    {
        using var client = new HttpClient(new RangeProgressFixture());
        using var original = new HttpResponseMessage(HttpStatusCode.OK);
        original.Content.Headers.ContentLength = Size;
        original.Headers.ETag = new("\"fixture\"");
        original.Headers.AcceptRanges.Add("bytes");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(path, "other writer");
            if ((await SegmentedDownload.TryAsync(client, () => new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/file"),
                original, path, 4, 0, default, _ => { })).Completed || !File.Exists(path) || await File.ReadAllTextAsync(path) != "other writer")
                throw new Exception("Segmented transfer removed or changed an existing file.");
            File.Delete(path);
            var percentages = new System.Collections.Concurrent.ConcurrentQueue<int?>();
            var statuses = new System.Collections.Concurrent.ConcurrentQueue<TransferStatus>();
            if (!(await SegmentedDownload.TryAsync(client, () => new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/file"),
                original, path, 4, 0, default, _ => { }, percentages.Enqueue, statuses.Enqueue)).Completed)
                throw new Exception("Unexpected fallback during progress test.");
            var values = percentages.ToArray();
            if (values.First() != 0 || values.Last() != 100 || !values.SequenceEqual(values.Distinct().Order()))
                throw new Exception("Parallel percentages must increase and finish exactly once.");
            if (!statuses.First().Restarted || statuses.Last().Received != Size || statuses.Count(s => s.Received == Size) != 1)
                throw new Exception("Segmented transfer did not report one final byte count.");
        }
        finally { File.Delete(path); }

        using (var http = new HttpClient(new FileTransferHandler(new HeaderResetHandler(), 10)))
        using (var response = await DownloadRequest.SendAsync(http,
            () => new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/test"), 1, default, null, "download"))
            response.EnsureSuccessStatusCode();

        foreach (var changed in new[] { false, true })
        {
            var handler = new ResetHandler(changed);
            using var http = new HttpClient(new FileTransferHandler(handler, 10));
            using var parked = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20 };
            parked.Content.Headers.ContentLength = Size;
            parked.Headers.ETag = original.Headers.ETag;
            parked.Headers.AcceptRanges.Add("bytes");
            try
            {
                var result = await SegmentedDownload.TryAsync(http, () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/file");
                    request.Headers.IfNoneMatch.ParseAdd("\"old\"");
                    return request;
                }, parked, path, 4, 0, default, _ => { });
                using var full = result.Replacement;
                if (changed || result.Completed || full is null || (await full.Content.ReadAsByteArrayAsync()).Length != Size)
                    throw new Exception("Expected a fresh single stream for the same file only.");
            }
            catch (InvalidDataException) when (changed) { }
            if (handler.Restarts != 1 || File.Exists(path))
                throw new Exception("Expected one restart and no leftover segment file.");
        }
    }

    private sealed class HeaderResetHandler : HttpMessageHandler
    {
        private int attempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (++attempts == 1 && request.Version == HttpVersion.Version20)
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "HTTP/2 reset before headers");
            if (attempts != 2 || request.Version != HttpVersion.Version11 || request.VersionPolicy != HttpVersionPolicy.RequestVersionExact)
                throw new Exception("Expected a single HTTP/1.1 retry after an HTTP/2 protocol failure.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class ResetHandler(bool changed) : HttpMessageHandler
    {
        internal int Restarts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Range is not null)
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "HTTP/2 stream reset");
            if (request.Version != HttpVersion.Version11 || request.VersionPolicy != HttpVersionPolicy.RequestVersionExact
                || request.Headers.IfNoneMatch.Any() || request.Headers.IfMatch.Single().Tag != "\"fixture\"")
                throw new Exception("Invalid restart request.");
            Restarts++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[Size]) };
            response.Headers.ETag = new(changed ? "\"changed\"" : "\"fixture\"");
            return Task.FromResult(response);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        await Task.Yield();
        var range = request.Headers.Range!.Ranges.Single();
        var start = range.From!.Value;
        var end = range.To!.Value;
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(new byte[checked((int)(end - start + 1))])
        };
        response.Headers.ETag = new("\"fixture\"");
        response.Content.Headers.ContentRange = new(start, end, Size);
        return response;
    }
}
