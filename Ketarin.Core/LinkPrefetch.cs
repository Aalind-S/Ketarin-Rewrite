using System.Net;
using System.Xml.Linq;

// Only warm the inputs to link resolution. The real job still plans its target,
// claims its paths, runs hooks and starts its transfer in the normal queue slot.
internal sealed class LinkPrefetch : IAsyncDisposable
{
    internal sealed record Result(CookieContainer Cookies, JobVariables Resolver);
    private readonly XElement job;
    private readonly XElement original;
    private readonly IWebProxy? proxy;
    private readonly CancellationTokenSource stop;
    private readonly Task<Result?> work;

    internal static bool Eligible(XElement job) =>
        !DownloadOptions.ReadFlag(job, "ExclusiveDownload", false)
        && !DownloadOptions.ReadFlag(job, "UseWebView2", false)
        && !string.IsNullOrWhiteSpace((string?)job.Element("TargetPath"))
        && (BackupFile.SourceType(job) switch
        {
            "FixedUrl" => JobVariables.CacheFetchedPages && ((string?)job.Element("FixedDownloadUrl"))?.Contains('{') == true,
            GitHubReleaseSource.Kind or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo or DotNetReleaseSource.Kind => true,
            _ => false
        });

    private static XElement Snapshot(XElement source) => new("Jobs", new XElement(source),
        new XElement("GlobalVariables", SharedVariables.ForJob(source)), DownloadOptions.ForJob(source));

    internal LinkPrefetch(XElement next, CancellationToken batch, CancellationToken individual)
    {
        job = next;
        original = Snapshot(next);
        proxy = next.Document?.Annotation<WorkspaceProxy>()?.Proxy;
        stop = CancellationTokenSource.CreateLinkedTokenSource(batch, individual);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        work = WarmAsync();
    }

    private async Task<Result?> WarmAsync()
    {
        try
        {
            var copy = new XDocument(new XElement(original));
            WorkspaceProxy.Attach(copy, proxy);
            var source = copy.Root!.Element("ApplicationJob")!;
            var cookies = new CookieContainer();
            using var client = JobVariables.CreateClient(source, cookies);
            var resolver = new JobVariables(client, source, _ => { }, allowVariableScripts: false, forUpdate: true)
                { PrefetchOnly = true };
            await resolver.ResolveDownloadAsync(stop.Token);
            return new(cookies, resolver);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or OperationCanceledException or TimeoutException or ArgumentException or InvalidOperationException
            or FormatException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Optional preparation must not consume a job retry or report a failure.
            return null;
        }
    }

    internal async Task<Result?> TakeAsync(XElement next)
    {
        if (!ReferenceEquals(job, next)) return null;
        var result = await work;
        return result is not null && !stop.IsCancellationRequested && ReferenceEquals(proxy, job.Document?.Annotation<WorkspaceProxy>()?.Proxy)
            && XNode.DeepEquals(original, Snapshot(job)) ? result : null;
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await work; }
        finally { stop.Dispose(); }
    }

    internal sealed class Estimate
    {
        private TransferRate rate = new();
        internal bool NearEnd(TransferStatus status, long timestamp)
        {
            lock (this)
            {
                if (status.Restarted || status.Phase != TransferPhase.Downloading) rate = new();
                if (status.Phase != TransferPhase.Downloading || status.Total is not > 0 || status.Received >= status.Total.Value)
                    return false;
                rate.Record(status.Received, timestamp);
                return TransferRate.RemainingSeconds(status.Received, status.Total, rate.BytesPerSecond(timestamp)) is > 0 and <= 5;
            }
        }
    }
}
