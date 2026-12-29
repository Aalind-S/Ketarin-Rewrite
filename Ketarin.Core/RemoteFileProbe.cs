using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;


internal static class RemoteFileProbe
{
    internal static Func<Uri, TimeSpan, CancellationToken, Task<HttpResponseMessage>>? BrowserProbe { get; set; }
    private sealed class FeedResponse : HttpResponseMessage;
    private sealed class UnknownLengthContent : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;
    }

    internal static Task<(Uri Url, HttpResponseMessage Response)> ResolveConfiguredPackageAsync(
        HttpClient client, XElement job, JobVariables variables, Uri url, Uri? referer, CancellationToken token,
        Action<string>? log, int retries)
    {
        if (MegaTransfer.IsMega(url)) return ResolveMegaPackageAsync(client, url, token, job, variables, log);
        if (variables.ReleaseAsset is { } asset)
            return Task.FromResult((url, (HttpResponseMessage)CreateGitHubResponse(asset)));
        if (variables.SourceForgeAsset is { } sourceForge)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent() };
            response.Content.Headers.ContentLength = sourceForge.Size;
            response.Content.Headers.LastModified = sourceForge.Published;
            response.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = sourceForge.Name };
            return Task.FromResult((url, response));
        }
        if (variables.SourceChecksum is not null)
            return Task.FromResult((url, (HttpResponseMessage)new FeedResponse()));
        if (JobVariables.UseBrowserForJob(job)) return ResolveBrowserPackageAsync(client, url, token);
        return ResolvePackageAsync(client, job, url, referer, token, log, retries);
    }

    internal static async Task<(Uri, HttpResponseMessage)> ResolveMegaPackageAsync(HttpClient client, Uri url, CancellationToken token, XElement? job = null, JobVariables? variables = null, Action<string>? log = null)
    {
        async Task<string?> Hint()
        {
            if (job is null || string.IsNullOrWhiteSpace((string?)job.Element("TargetPath"))) return null;
            variables ??= new JobVariables(client, job, forUpdate: true);
            string path;
            try { path = await variables.ExpandAsync(Environment.ExpandEnvironmentVariables((string)job.Element("TargetPath")!), token); }
            catch (InvalidDataException) { return null; }
            if (string.IsNullOrWhiteSpace(path) || path.Contains('{') || path.Contains('}') || Path.EndsInDirectorySeparator(path)) return null;
            path = Path.GetFullPath(DriveMappings.Apply(job, path), AppContext.BaseDirectory);
            return Directory.Exists(path) ? null : Path.GetFileName(path);
        }
        var metadata = await MegaTransfer.ProbeAsync(client, url, token, log);
        var name = metadata?.FileName ?? await MegaTransfer.FileNameAsync(url, client.Timeout, token, Hint);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent() };
        response.Content.Headers.ContentLength = metadata?.Size;
        response.Headers.ETag = metadata?.Identity;
        response.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = name };
        return (url, response);
    }
    private static async Task<(Uri, HttpResponseMessage)> ResolveBrowserPackageAsync(HttpClient client, Uri url, CancellationToken token)
    {
        var probe = BrowserProbe ?? throw new InvalidOperationException("Browser metadata requires Ketarin Desktop.");
        var response = await probe(url, client.Timeout, token);
        return (response.RequestMessage?.RequestUri ?? url, response);
    }

    private static GitHubReleaseSource.AssetResponse CreateGitHubResponse(GitHubReleaseSource.Asset asset)
    {
        var response = new GitHubReleaseSource.AssetResponse(asset) { Content = asset.Size.HasValue ? new ByteArrayContent([]) : new UnknownLengthContent() };
        response.Content.Headers.ContentLength = asset.Size;
        response.Content.Headers.LastModified = asset.Modified;
        if (asset.FileName is { } name)
            response.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = name };
        return response;
    }
    internal static async Task<(Uri Url, HttpResponseMessage Response)> ResolvePackageAsync(
        HttpClient client, XElement job, Uri url, Uri? referer, CancellationToken token, Action<string>? log, int retries)
    {
        if (MegaTransfer.IsMega(url)) return await ResolveMegaPackageAsync(client, url, token, job, log: log);
        if (GitHubReleaseSource.Enabled(job) && GitHubReleaseSource.TryParse(url, out _, out _, out _, out _))
        {
            if (await GitHubReleaseSource.FindAsync(client, url, token, log) is { } asset)
            {
                GitHubReleaseSource.ObserveRepository(job, url, asset.Download, log);
                return (asset.Download, CreateGitHubResponse(asset));
            }
            log?.Invoke("GitHub Releases API metadata unavailable. Using the regular download URL.");
        }
        else if (GitHubReleaseSource.Enabled(job))
            log?.Invoke("The resolved URL is not a supported GitHub release asset. Using regular metadata.");
        var visited = new HashSet<Uri>();
        while (visited.Count < 8 && visited.Add(url))
        {
            var response = await RequestAsync(client, url, referer, token, log, retries);
            var settings = DownloadOptions.ForJob(job);
            if (response.IsSuccessStatusCode && IsRejectedHtmlPackage(response, settings))
            {
                // HEAD can return a landing page, or label a legitimate small
                // ZIP package as HTML. Inspect an ordinary GET instead of
                // trusting the HEAD Content-Type/length in either case.
                response.Dispose();
                log?.Invoke("Package metadata reported HTML. Inspecting the download response.");
                HttpRequestMessage CreatePackage()
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Referrer = referer;
                    return request;
                }
                response = await DownloadRequest.SendAsync(client, CreatePackage, retries, token, log, "metadata");
                try
                {
                    await RecognizeMislabeledZipAsync(response, settings, client.Timeout, token, log);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
            if (!response.IsSuccessStatusCode || !PadImport.IsDownloadDocument(response.Content))
                return (url, response);

            try
            {
                HttpRequestMessage Create()
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Referrer = referer;
                    return request;
                }
                using var document = await DownloadRequest.SendAsync(client, Create, retries, token, log, "PAD document");
                if (!document.IsSuccessStatusCode
                    || (await PadImport.InspectDownloadAsync(document.Content, client.Timeout, token)).Package is not { } pad)
                    return (url, response);

                job.SetElementValue("CachedPadFileVersion", pad.Version);
                log?.Invoke($"Resolved a PAD download on {pad.Url.Host}.");
                url = pad.Url;
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
        }
        throw new InvalidDataException("The PAD documents point to a download loop or too many nested documents.");
    }

    internal static async Task<HttpResponseMessage> RequestAsync(
        HttpClient client, Uri url, Uri? referer, CancellationToken token, Action<string>? log, int retries)
    {
        if (MegaTransfer.IsMega(url)) return (await ResolveMegaPackageAsync(client, url, token, log: log)).Item2;
        HttpRequestMessage Create(HttpMethod method)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Referrer = referer;
            return request;
        }

        if (FileTransferHandler.Supports(url))
        {
            return await DownloadRequest.SendAsync(client, () => Create(HttpMethod.Head), retries, token, log, "metadata");
        }
        var response = await DownloadRequest.SendAsync(client, () => Create(HttpMethod.Head), retries, token, log, "metadata");
        if (response.StatusCode == HttpStatusCode.OK && GetFileSize(response) is null
            && response.Content.Headers.LastModified is null)
        {
            // HEAD can succeed with only an ETag. Keep its filename and validators
            // even when the optional range request fails or returns encoded bytes.
            try
            {
                log?.Invoke("HEAD omitted size and modification date. Trying a one-byte range request.");
                using var probe = await DownloadRequest.SendAsync(client, CreateRange, 0, token, log, "metadata");
                var headers = probe.Content.Headers;
                if (probe.StatusCode == HttpStatusCode.PartialContent && headers.ContentLength == 1
                    && headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range
                    && !headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    && (response.Headers.ETag is null || probe.Headers.ETag is null || response.Headers.ETag.Equals(probe.Headers.ETag)))
                    response.Content.Headers.ContentLength = range.Length;
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or TimeoutException)
            {
                log?.Invoke("Optional range request failed. Keeping HEAD metadata.");
            }
            catch
            {
                response.Dispose();
                throw;
            }
            return response;
        }
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
            return response;

        response.Dispose();
        log?.Invoke("Server rejected HEAD. Trying a one-byte range request.");
        HttpRequestMessage CreateRange()
        {
            var range = Create(HttpMethod.Get);
            range.Headers.Range = new RangeHeaderValue(0, 0);
            return range;
        }
        response = await DownloadRequest.SendAsync(client, CreateRange, retries, token, log, "metadata");
        // Automatic decompression clears Content-Length but leaves the encoded Content-Range total.
        var ambiguousRange = response.StatusCode == HttpStatusCode.PartialContent
            && (response.Content.Headers.ContentLength != 1
                || response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)));
        if (!ambiguousRange && response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
            or HttpStatusCode.RequestedRangeNotSatisfiable))
            return response;

        response.Dispose();
        log?.Invoke("Range probe was inconclusive. Reading metadata from an ordinary GET.");
        return await DownloadRequest.SendAsync(client, () => Create(HttpMethod.Get), retries, token, log, "metadata");
    }

    internal static long? GetFileSize(HttpResponseMessage response) => response is FeedResponse ? null : response.StatusCode == HttpStatusCode.PartialContent
        ? response.Content.Headers.ContentRange?.Length
        : response.Content.Headers.ContentLength;

    // Some download servers label large packages as HTML. Legacy Ketarin accepts those.
    internal static bool IsRejectedHtmlPackage(HttpResponseMessage response, XElement? settings) =>
        DownloadOptions.ReadFlag(settings, "AvoidDownloadingNonBinaryFiles", fallback: true)
        && GetFileSize(response) is null or < 500_000
        && string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);

    // Only inspect the small/unknown-length HTML responses that would
    // otherwise be rejected. Normalize a recognized ZIP signature (including
    // APK/JAR/MiXplorer themes) for validation, keeping the consumed bytes for
    // the download writer. Ordinary responses remain completely untouched.
    internal static async Task<ReadOnlyMemory<byte>> RecognizeMislabeledZipAsync(HttpResponseMessage response,
        XElement? settings, TimeSpan timeout, CancellationToken token, Action<string>? log)
    {
        if (response.StatusCode != HttpStatusCode.OK || !IsRejectedHtmlPackage(response, settings))
            return default;
        var buffer = new byte[4];
        var stream = await response.Content.ReadAsStreamAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        int count;
        try { count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new HttpRequestException("Timed out reading the package signature.", error);
        }
        if (count == 4 && buffer[0] == 0x50 && buffer[1] == 0x4b
            && ((buffer[2] == 0x03 && buffer[3] == 0x04) || (buffer[2] == 0x05 && buffer[3] == 0x06)))
        {
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            log?.Invoke("Server labelled the package as HTML, but its contents have a ZIP signature.");
        }
        return buffer.AsMemory(0, count);
    }

    internal static void RejectHtmlPackage(HttpResponseMessage response, XElement? settings)
    {
        if (IsRejectedHtmlPackage(response, settings))
            throw new InvalidDataException("The server returned an HTML page instead of a package. The existing file was preserved.");
    }

    internal static void ValidatePackage(HttpResponseMessage response, XElement? settings)
    {
        RejectHtmlPackage(response, settings);
        if (GetFileSize(response) == 0)
            throw new InvalidDataException("The source package is empty. The existing file was preserved.");
    }
}
