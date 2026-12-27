using System.Net;
using System.Net.Http.Headers;

internal static class SourceForgeMirrorSpeedTests
{
    internal static async Task Run()
    {
        const string html = "<input type='radio' name='mirror' value='auto'><input value=netix type=radio name=mirror>"
            + "<input type=radio name=mirror value=master><input type=hidden value=ignored><a href='?use_mirror=netix'>Link</a>"
            + "<input type=radio value='https://evil.invalid'><input type=radio value=wrong><input type=radio value=html>";
        if (!SourceForgeMirrorSpeedTest.ParseChoices(html).SequenceEqual(new[] { "netix", "master", "wrong", "html" }))
            throw new Exception("SourceForge mirror choice parsing did not reject unrelated or invalid values.");
        using var handler = new Fixture(html);
        using var client = new HttpClient(handler);
        var results = await SourceForgeMirrorSpeedTest.RunAsync(client, [], null, default);
        if (!results.Select(result => result.Mirror).Order().SequenceEqual(new[] { "master", "netix" })
            || results.Any(result => result.Bytes != SourceForgeMirrorSpeedTest.SampleBytes || result.BytesPerSecond <= 0)
            || handler.SampleRequests != 4 || handler.Ranges != 8)
            throw new Exception("SourceForge speed test did not bound samples, retain Range, or reject misdirected mirrors/HTML.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await SourceForgeMirrorSpeedTest.RunAsync(client, [], null, cancelled.Token); throw new Exception("A cancelled benchmark continued."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS: SourceForge mirror discovery, bounded sequential speed measurement, redirect identity, HTML rejection, and cancellation.");
    }

    private sealed class Fixture(string html) : HttpMessageHandler
    {
        internal int SampleRequests, Ranges;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            if (uri.Host == "sourceforge.net") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) });
            if (request.Headers.Range?.Ranges.Single().To != SourceForgeMirrorSpeedTest.SampleBytes - 1)
                throw new Exception("Mirror benchmark did not request a bounded range.");
            Ranges++;
            if (uri.Host == "downloads.sourceforge.net")
            {
                var mirror = uri.Query["?use_mirror=".Length..];
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri($"https://{(mirror == "wrong" ? "other" : mirror)}.dl.sourceforge.net{uri.AbsolutePath}");
                return Task.FromResult(response);
            }
            SampleRequests++;
            var bytes = new byte[SourceForgeMirrorSpeedTest.SampleBytes + 4096]; bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
            var body = new ByteArrayContent(bytes);
            body.Headers.ContentType = new MediaTypeHeaderValue(uri.Host.StartsWith("html.") ? "text/html" : "application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }
}
