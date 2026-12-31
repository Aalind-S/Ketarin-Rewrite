#nullable enable
using System.Net;
using System.Text;
using System.Xml.Linq;

internal static class VariableEncodingTests
{
    internal static async Task Run()
    {
        const string page = "[café €]\r\n";
        foreach (var (charset, bytes) in new (string?, byte[])[]
        {
            (null, [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(page)]),
            ("utf-8", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(page)]),
            ("windows-1252", [91, 99, 97, 102, 233, 32, 128, 93, 13, 10]),
            ("\"Windows-1252\"", [91, 99, 97, 102, 233, 32, 128, 93, 13, 10])
        })
        {
            var handler = new Response(charset, bytes);
            using var client = new HttpClient(handler);
            var job = XElement.Parse("""
                <ApplicationJob><Variables><item><key><string>label</string></key><value>
                <UrlVariable><VariableType>StartEnd</VariableType><Url>https://example.invalid/page</Url>
                <StartText>[</StartText><EndText>]</EndText></UrlVariable>
                </value></item></Variables></ApplicationJob>
                """);
            var variables = new JobVariables(client, job, _ => { });
            using var request = await variables.CreatePreviewRequestAsync("https://example.invalid/page", (string?)null, default);
            if (await variables.ReadPreviewPageAsync(request, default) != "[café €]\n")
                throw new Exception($"Incorrect preview decoding for {charset}.");
            if (await variables.ExpandAsync("{label}", default) != "café €"
                || job.Descendants("CachedContent").Single().Value != "café €" || handler.Requests != 2)
                throw new Exception($"Incorrect job decoding or duplicate request for {charset}.");
            variables.SetVariableValue("encoded", await variables.ExpandAsync("{label:urlencode}", default));
            if (await variables.ExpandAsync("{encoded:urldecode}", default) != "café €")
                throw new Exception("URL functions changed decoded text.");
        }
        using var unknownClient = new HttpClient(new Response("x-ketarin-unknown", [65]));
        var unknown = new JobVariables(unknownClient, new XElement("ApplicationJob"), _ => { });
        using var bad = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/page");
        try { await unknown.ReadPreviewPageAsync(bad, default); throw new Exception("Unknown charset was silently guessed."); }
        catch (InvalidOperationException e) when (e.InnerException is ArgumentException) { }
        Console.WriteLine("PASS: variable preview, extraction, cache and URL functions for BOM and legacy charset.");
    }

    private sealed class Response(string? charset, byte[] bytes) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("text/plain") { CharSet = charset };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }
}
