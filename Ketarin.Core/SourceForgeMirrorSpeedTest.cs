using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

// Explicit, bounded benchmark; ordinary checks and downloads never invoke it.
internal static class SourceForgeMirrorSpeedTest
{
    internal const int SampleBytes = 1024 * 1024;
    internal const int MaxMirrors = 8;
    internal const int TimeoutSeconds = 5;
    internal static readonly Uri Package = new("https://downloads.sourceforge.net/project/sevenzip/7-Zip/24.09/7z2409-x64.exe");
    internal static readonly Uri Choices = new("https://sourceforge.net/settings/mirror_choices?projectname=sevenzip&filename=7-Zip%2F24.09%2F7z2409-x64.exe");
    // Known candidate IDs, used only if the public mirror choices page cannot
    // be read. Availability is checked with the actual sample request.
    private static readonly string[] Fallback = ["excellmedia", "twds", "netix", "netactuate", "master", "pilotfiber", "psychz"];
    internal sealed record Measurement(string Mirror, long Bytes, TimeSpan Elapsed)
    {
        internal double BytesPerSecond => Bytes / Math.Max(0.001, Elapsed.TotalSeconds);
    }

    internal static string[] ParseChoices(string html)
    {
        var names = new List<string>();
        foreach (Match input in Regex.Matches(html, @"<input\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
        {
            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match a in Regex.Matches(input.Value, "(?<key>[a-zA-Z][\\w:-]*)\\s*=\\s*(?:\"(?<value>[^\"]*)\"|'(?<value>[^']*)'|(?<value>[^\\s>]+))", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                attributes[a.Groups["key"].Value] = WebUtility.HtmlDecode(a.Groups["value"].Value);
            if (!string.Equals(attributes.GetValueOrDefault("type"), "radio", StringComparison.OrdinalIgnoreCase)
                || !attributes.TryGetValue("value", out var value)) continue;
            value = value.ToLowerInvariant();
            if (value is "auto" or "automatic" or "default" or "none" or "") continue;
            if (Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9-]{0,39}\z")) names.Add(value);
        }
        foreach (Match link in Regex.Matches(WebUtility.HtmlDecode(html), @"[?&]use_mirror=([a-z0-9][a-z0-9-]{0,39})(?![a-z0-9-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
        {
            var name = link.Groups[1].Value.ToLowerInvariant();
            if (name is not ("auto" or "automatic" or "default" or "none")) names.Add(name);
        }
        return names.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool IsSourceForge(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.Host is "sourceforge.net" or "downloads.sourceforge.net" || uri.Host.EndsWith(".dl.sourceforge.net", StringComparison.Ordinal));

    private static async Task<(HttpResponseMessage Response, Uri Final)> GetAsync(HttpClient client, Uri uri, bool range, CancellationToken token)
    {
        for (var redirect = 0; redirect <= 4; redirect++)
        {
            if (!IsSourceForge(uri)) throw new InvalidDataException("Mirror test redirected outside SourceForge HTTPS hosts.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (range) request.Headers.Range = new RangeHeaderValue(0, SampleBytes - 1);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                response.Dispose();
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            return (response, uri);
        }
        throw new HttpRequestException("Too many mirror test redirects.");
    }

    private static async Task<string[]> DiscoverAsync(HttpClient client, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        try
        {
            var result = await GetAsync(client, Choices, range: false, limit.Token);
            using var response = result.Response;
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(512 * 1024, limit.Token);
            return ParseChoices(await response.Content.ReadAsStringAsync(limit.Token));
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException or RegexMatchTimeoutException)
        { return []; }
    }

    internal static async Task<Measurement?> MeasureAsync(HttpClient client, string mirror, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        var watch = Stopwatch.StartNew();
        var received = 0;
        var signature = new byte[2];
        try
        {
            var result = await GetAsync(client, SourceForgeSource.MirrorUrl(Package, mirror), range: true, limit.Token);
            using var response = result.Response;
            // SourceForge may redirect to a different mirror if the requested
            // one lacks the package. Do not attribute that speed to this mirror.
            if (result.Final.Host != mirror + ".dl.sourceforge.net" || !response.IsSuccessStatusCode
                || response.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true
                || response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From != 0) return null;
            using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[32 * 1024];
            while (received < SampleBytes)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, SampleBytes - received)), limit.Token);
                if (count == 0) break;
                if (received < 2) buffer.AsSpan(0, Math.Min(2 - received, count)).CopyTo(signature.AsSpan(received));
                received += count;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException) { return null; }
        // The sample is a Windows installer. Reject HTML/error pages and tiny
        // responses, including servers that ignore the Range request.
        return received >= 64 * 1024 && signature[0] == 'M' && signature[1] == 'Z'
            ? new Measurement(mirror, received, watch.Elapsed) : null;
    }

    internal static async Task<Measurement[]> RunAsync(HttpClient client, IEnumerable<string> preferred, IProgress<string>? progress, CancellationToken token)
    {
        progress?.Report("Loading available mirrors…");
        var discovered = await DiscoverAsync(client, token);
        var candidates = preferred.Concat(discovered.Length == 0 ? Fallback : discovered).Distinct(StringComparer.Ordinal).Take(MaxMirrors).ToArray();
        var measurements = new List<Measurement>();
        for (var i = 0; i < candidates.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Testing {i + 1}/{candidates.Length}: {candidates[i]}…");
            if (await MeasureAsync(client, candidates[i], token) is { } speed) measurements.Add(speed);
        }
        token.ThrowIfCancellationRequested();
        return measurements.OrderByDescending(m => m.BytesPerSecond).ToArray();
    }
}
