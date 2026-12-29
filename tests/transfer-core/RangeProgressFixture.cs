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
            if (await SegmentedDownload.TryAsync(client, () => new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/file"),
                original, path, 4, 0, default, _ => { }) || !File.Exists(path) || await File.ReadAllTextAsync(path) != "other writer")
                throw new Exception("Segmented transfer removed or changed an existing file.");
            File.Delete(path);
            var percentages = new System.Collections.Concurrent.ConcurrentQueue<int?>();
            var statuses = new System.Collections.Concurrent.ConcurrentQueue<TransferStatus>();
            if (!await SegmentedDownload.TryAsync(client, () => new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/file"),
                original, path, 4, 0, default, _ => { }, percentages.Enqueue, statuses.Enqueue))
                throw new Exception("Unexpected fallback during progress test.");
            var values = percentages.ToArray();
            if (values.First() != 0 || values.Last() != 100 || !values.SequenceEqual(values.Distinct().Order()))
                throw new Exception("Parallel percentages must increase and finish exactly once.");
            if (!statuses.First().Restarted || statuses.Last().Received != Size || statuses.Count(s => s.Received == Size) != 1)
                throw new Exception("Segmented transfer did not report one final byte count.");
        }
        finally { File.Delete(path); }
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
