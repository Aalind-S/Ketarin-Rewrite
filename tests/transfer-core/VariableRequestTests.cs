#nullable enable
using System.Net;
using System.Xml.Linq;

internal static class VariableRequestTests
{
    internal static async Task RunAsync()
    {
        await VerifyRandomMatches();
        var imported = CurlRequestImport.Parse("""
            curl 'https://example.invalid/token' -H 'Content-Type: application/json' -H 'Origin: https://example.invalid' -H 'Authorization: Bearer secret' -b 'session=secret' --data-raw '{"version":"{version}"}' --compressed
            """);
        if (imported.Url != "https://example.invalid/token" || imported.Request.Method != "POST"
            || imported.Request.BodyType != "JSON" || imported.Request.Body != """{"version":"{version}"}"""
            || imported.OmittedHeaders != 2 || imported.Request.Headers.Count != 2)
            throw new Exception("cURL JSON import did not preserve request or omit credentials.");
        var windows = CurlRequestImport.Parse("curl ^\"https://example.invalid/form^\" ^\r\n -H ^\"Origin: https://example.invalid^\" --data-raw ^\"version=17^&arch=arm64^\"");
        if (windows.Request.BodyType != "Form" || windows.Request.Body != "version=17&arch=arm64")
            throw new Exception("Windows cURL form import failed.");
        // Copy uses the draft, not resolved values. Quotes, literal line breaks, default
        // MIME headers, body type and variable references must round-trip through Paste.
        foreach (var (url, definition) in new[]
        {
            ("{url}", new VariableHttpRequest("GET", "Form", "", [new("X-Note", "it's $literal") , new("Authorization", "Bearer {token}")])),
            ("https://example.invalid/{version}?x=1&y=2", new VariableHttpRequest("POST", "JSON", "{\"text\":\"it's {version}\"}", [new("Origin", "https://example.invalid")])),
            ("{base}/api", new VariableHttpRequest("POST", "Form", "name=%7bversion%7d&arch=arm64", [])),
            ("https://example.invalid/raw", new VariableHttpRequest("POST", "Raw", "@file\nquote ' ^\" backslash\\\nnext line", [])),
            ("https://example.invalid/raw", new VariableHttpRequest("POST", "Raw", "{\"x\":17}", [new("Content-Type", "application/json")])),
            ("https://example.invalid/custom", new VariableHttpRequest("POST", "Form", "name=value", [new("Content-Type", "text/plain")]))
        })
        {
            var copied = CurlRequestImport.Copy(url, definition);
            var pasted = CurlRequestImport.Parse(copied.Command);
            if (copied.OmittedHeaders != 0 || pasted.Url != url || pasted.Request.Fingerprint != definition.Fingerprint)
                throw new Exception("Copy/Paste cURL did not preserve the request definition.");
        }
        var redacted = CurlRequestImport.Copy("https://example.invalid/", new VariableHttpRequest("GET", "Form", "",
            [new("Authorization", "Bearer literal-secret"), new("X-Access-Key", "literal-secret"), new("X-Api-Key", "{api_key}")]));
        if (redacted.OmittedHeaders != 2 || redacted.Command.Contains("literal-secret") ||
            !CurlRequestImport.Parse(redacted.Command).Request.Headers.SequenceEqual([new RequestHeader("X-Api-Key", "{api_key}")]))
            throw new Exception("Copy cURL did not omit literal credentials and retain credential variables.");
        var continued = CurlRequestImport.Parse("curl 'https://example.invalid/' \\\n -H 'X-Example: value'");
        if (continued.Request.Headers.Single().Value != "value") throw new Exception("Bash cURL continuation failed.");
        var cmdContinued = CurlRequestImport.Parse("curl \"https://example.invalid/\" ^\r\n -H \"X-Example: value\"");
        if (cmdContinued.Request.Headers.Single().Value != "value") throw new Exception("CMD cURL continuation failed.");
        foreach (var command in new[] { "curl https://example.invalid --data-binary @secret.txt", "curl https://example.invalid --upload-file secret.txt",
            "curl https://example.invalid -H 'Host: x' --next https://example.com" })
        {
            try { CurlRequestImport.Parse(command); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Unsafe/unsupported cURL import accepted.");
        }
        var legacy = new XElement("UrlVariable", new XElement("PostData", "version=17&arch=arm64"));
        var legacyRequest = VariableHttpRequest.Read(legacy);
        if (!legacyRequest.IsPost || legacyRequest.BodyType != "Form") throw new Exception("Legacy form data was lost.");
        legacyRequest.Write(legacy);
        if ((string?)legacy.Element("PostData") != "version=17&arch=arm64" || legacy.Element("HttpRequest") is not null)
            throw new Exception("Legacy form serialization changed.");

        var job = XElement.Parse("""
          <ApplicationJob><Variables>
            <item><key><string>version</string></key><value><UrlVariable><VariableType>Textual</VariableType><TextualContent>17</TextualContent></UrlVariable></value></item>
            <item><key><string>first</string></key><value><UrlVariable><VariableType>RegularExpression</VariableType><Url>https://example.invalid/value</Url><Regex>(.*)</Regex></UrlVariable></value></item>
            <item><key><string>second</string></key><value><UrlVariable><VariableType>RegularExpression</VariableType><Url>https://example.invalid/value</Url><Regex>(.*)</Regex></UrlVariable></value></item>
            <item><key><string>third</string></key><value><UrlVariable><VariableType>RegularExpression</VariableType><Url>https://example.invalid/token</Url><Regex>(.*)</Regex></UrlVariable></value></item>
          </Variables></ApplicationJob>
          """);
        var definitions = job.Descendants("UrlVariable").ToArray();
        new VariableHttpRequest("GET", "Form", "", [new("X-Variant", "first")]).Write(definitions[1]);
        new VariableHttpRequest("GET", "Form", "", [new("X-Variant", "second")]).Write(definitions[2]);
        imported.Request.Write(definitions[3]);
        using var client = new HttpClient(new Fixture());
        var cssJob = new XElement(job);
        var css = cssJob.Descendants("UrlVariable").ElementAt(1);
        css.SetElementValue("VariableType", "CssSelector");
        css.SetElementValue("SelectorExpression", "span:last-child");
        new VariableHttpRequest("GET", "Form", "", [new("X-Variant", "<span>a</span> text <span>b</span>")]).Write(css);
        if (await new JobVariables(client, cssJob).ExpandAsync("{first}", default) != "b"
            || (string?)css.Element("CachedContent") != "b")
            throw new Exception("CSS variable resolution or cached value changed.");
        VerifyPositions();
        var log = new List<string>();
        var variables = new JobVariables(client, job, log.Add);
        if (await variables.ExpandAsync("{first}/{second}/{third}", default) != "first/second/17")
            throw new Exception("Custom variable execution, cache isolation or JSON expansion failed.");
        using var preview = await variables.CreatePreviewRequestAsync(imported.Url, VariableHttpRequest.Read(definitions[3]), default);
        if (await variables.ReadPreviewPageAsync(preview, default) != "17")
            throw new Exception("Custom preview differs from runtime.");
        using var raw = await variables.CreatePreviewRequestAsync("https://example.invalid/raw",
            new VariableHttpRequest("POST", "Raw", "hello {version}", [new("Content-Type", "text/plain")]), default);
        if (await raw.Content!.ReadAsStringAsync() != "hello 17" || raw.Content.Headers.ContentType?.MediaType != "text/plain")
            throw new Exception("Raw body invalid.");
        if (!log.Any(line => line.Contains("variable page POST", StringComparison.Ordinal))
            || log.Any(line => line.Contains("Bearer secret", StringComparison.Ordinal)))
            throw new Exception("Request diagnostics missing or leaked credentials.");

        using var redirectClient = new HttpClient(new FileTransferHandler(new RedirectFixture(), 10));
        var redirectVariables = new JobVariables(redirectClient, job);
        using var get = await redirectVariables.CreatePreviewRequestAsync("https://example.invalid/redirect",
            new VariableHttpRequest("GET", "Form", "", [new("X-Private", "secret")]), default);
        if (await redirectVariables.ReadPreviewPageAsync(get, default) != "safe")
            throw new Exception("Cross-origin GET exposed custom headers.");
        using var post = await redirectVariables.CreatePreviewRequestAsync("https://example.invalid/redirect",
            new VariableHttpRequest("POST", "Raw", "secret", []), default);
        try { await redirectVariables.ReadPreviewPageAsync(post, default); }
        catch (HttpRequestException error) when (error.Message.Contains("different origin", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS: legacy form, JSON/raw body, safe cURL import, variable header cache, preview and redirect scoping.");
            return;
        }
        throw new Exception("Cross-origin POST exposed its body.");
    }

    private static void VerifyPositions()
    {
        var variable = new XElement("UrlVariable");
        const string html = "<ul>text<li>a</li> gap <!--ignored--><br><li>b<li>c</ul>";
        foreach (var (selector, expected) in new[]
        {
            ("ul:first-child > li:first-child", "a"), ("li:nth-child(2)", null),
            ("li:nth-child(3)", "b"), ("li:nth-child(0)", null),
            ("li:last-child", "c"), ("li:last-child, li:first-child", "a"),
            ("br + li:nth-child(3)", "b"), ("li:first-child ~ li:last-child", "c")
        })
            if (StructuredExtraction.Extract("CssSelector", variable, html, selector) != expected)
                throw new Exception($"Unexpected element position for {selector}.");

        long Measure(int count)
        {
            var page = "<ul>" + string.Concat(Enumerable.Repeat("<li>x</li>", count - 1)) + "<li>end</li></ul>";
            long start = GC.GetAllocatedBytesForCurrentThread();
            if (StructuredExtraction.Extract("CssSelector", variable, page, "li:last-child") != "end")
                throw new Exception("Wrong last sibling.");
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        Measure(10);
        long small = Measure(500), large = Measure(2000);
        Console.WriteLine($"CSS allocations at 500 and 2000 siblings: {small} and {large} bytes.");
        if (large > 8 * small) throw new Exception("Positional selector allocations grew faster than expected.");
    }

    private sealed class Fixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string result;
            if (request.Method == HttpMethod.Get)
                result = request.Headers.GetValues("X-Variant").Single();
            else
            {
                if (request.Content?.Headers.ContentType?.MediaType != "application/json"
                    || await request.Content.ReadAsStringAsync(token) != """{"version":"17"}"""
                    || request.Headers.GetValues("Origin").Single() != "https://example.invalid")
                    throw new Exception("JSON variable request differed from imported definition.");
                result = "17";
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(result) };
        }
    }

    private sealed class RedirectFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "example.invalid")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { RequestMessage = request };
                redirect.Headers.Location = new Uri("https://other.invalid/value");
                return Task.FromResult(redirect);
            }
            if (request.Content is not null || request.Headers.Contains("X-Private"))
                throw new Exception("Cross-origin custom request leaked data.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("safe") });
        }
    }

    private static async Task VerifyRandomMatches()
    {
        var resolver = JobVariables.Cached(new XElement("ApplicationJob"));
        resolver.SetVariableValue("sample", "ab12");
        foreach (var (expression, expected) in new[]
        {
            ("regexrandom:ab(12):1", "12"), ("regexrandom:ab(12):7", "ab12"),
            ("regexrandom:ab(12):0", "ab12"), ("regexrandom:ab(x)?12:1", ""),
            ("regexrandom:(?=(ab)):1", "ab"), ("regexrandom:.", null),
            ("regexrandom:z", ""), ("regexrandom:[", ""), ("regex:.:0", "a")
        })
        {
            var actual = await resolver.ExpandAsync("{sample:" + expression + "}", default);
            if (expected is null ? actual.Length != 1 || !"ab12".Contains(actual) : actual != expected)
                throw new Exception($"Unexpected selection for {expression}: {actual}");
        }
        // Exhaust the 2 x 3 equally likely draw sequences instead of checking random frequencies.
        var pattern = new System.Text.RegularExpressions.Regex("([abc])");
        foreach (var groupIndex in new[] { 0, 1 })
        {
            var outcomes = from second in Enumerable.Range(0, 2)
                           from third in Enumerable.Range(0, 3)
                           select JobVariables.RandomMatch(pattern, "abc", groupIndex, new Draws(second, third));
            if (string.Concat(outcomes.Order()) != "aabbcc") throw new Exception("Biased occurrence selection.");
        }
        resolver.SetVariableValue("sample", new string('a', 40000));
        long start = GC.GetAllocatedBytesForCurrentThread();
        if (await resolver.ExpandAsync("{sample:regexrandom:.}", default) != "a")
            throw new Exception("Dense random match changed.");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"regexrandom allocated {allocated} bytes for 40000 matches.");
        if (allocated > 500000) throw new Exception("Dense random selection allocated per match.");
    }

    private sealed class Draws(int second, int third) : Random
    {
        public override int Next(int maxValue) => maxValue switch
        {
            2 => second, 3 => third, _ => throw new Exception("Unexpected random draw.")
        };
    }
}
