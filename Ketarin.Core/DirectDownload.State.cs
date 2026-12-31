using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

internal static partial class DirectDownload
{
    private sealed record DownloadState(string UrlHash, string? ETag, string FileHash, DateTimeOffset? LastModified, Guid? JobId,
        string? GitHubAsset = null, MirrorStamp[]? Mirrors = null);

    // The source hash separates jobs/URLs sharing a CDN. Never store redirect paths or signed queries.
    private sealed record MirrorStamp(string Source, string Origin, string? Tag, DateTimeOffset? Modified);
    private static string OriginOf(Uri uri) => uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    private static MirrorStamp[] RememberMirror(DownloadState? previous, DownloadState current, Uri final)
    {
        var latest = new MirrorStamp(current.UrlHash, OriginOf(final), current.ETag, current.LastModified);
        if (previous?.Mirrors is not { } history || previous.JobId != current.JobId || previous.FileHash != current.FileHash)
            return [latest];
        return [latest, .. history.Where(m => m is not null && (m.Source != latest.Source || m.Origin != latest.Origin)).Take(7)];
    }

    private static (int? Comparison, string Message)? CompareMirror(XElement job, string path, Uri source,
        HttpResponseMessage response, DownloadState state, Action<string>? log)
    {
        if (response.RequestMessage?.RequestUri is not { Scheme: "http" or "https" } final
            || BackupFile.SourceType(job) != "FixedUrl") return null;
        var origin = OriginOf(final);
        var key = GetUrlHash(source);
        var known = state.Mirrors?.FirstOrDefault(m => m is not null && m.Source == key && m.Origin == origin);
        var redirected = origin != OriginOf(source);
        var multiple = MirrorSources.Templates(job).Length > 1;
        if (!redirected && !multiple && (state.UrlHash != key || state.Mirrors is null
            || state.Mirrors.All(m => m is null || m.Source != key || m.Origin == origin))) return null;

        var size = RemoteFileProbe.GetFileSize(response);
        var date = response.Content.Headers.LastModified;
        log?.Invoke($"{response.RequestMessage.Method} on {origin}, size {size}, Last-Modified {date:O}, verified mirror: {known is not null}.");
        if (size.HasValue && size != new FileInfo(path).Length)
            return (1, "Update available. Remote file size differs.");
        if (known is null)
        {
            // Older downloads recorded the requested URL and GET validators but no final origin.
            // Use positive evidence only. A differing tag may simply belong to another mirror.
            if (state.Mirrors is null && state.UrlHash == key && size is > 0)
            {
                const string unknown = "Update status unknown. Saved metadata predates mirror tracking. Size matches but ";
                if (DownloadOptions.UseETagsForJob(job) && response.Headers.ETag is { } current && current != EntityTagHeaderValue.Any
                    && EntityTagHeaderValue.TryParse(state.ETag, out var previous) && previous != EntityTagHeaderValue.Any)
                {
                    if (current.Tag == previous.Tag)
                        return (0, "No change found. Size and ETag match the previous download without mirror history.");
                    return (null, unknown + "ETags differ.");
                }
                if (date.HasValue && date == state.LastModified)
                    return (0, "No change found. Size and Last-Modified match the previous download without mirror history.");
                if (!date.HasValue || !state.LastModified.HasValue)
                    return (null, unknown + "no comparable ETag or Last-Modified pair is available.");
                return (null, unknown + $"Last-Modified differs (saved {state.LastModified:O}, remote {date:O}).");
            }
            return (null, "Update status unknown. This mirror has no verified metadata for the saved file.");
        }
        if (DownloadOptions.UseETagsForJob(job) && response.Headers.ETag is { } tag && tag != EntityTagHeaderValue.Any
            && EntityTagHeaderValue.TryParse(known.Tag, out var saved) && saved != EntityTagHeaderValue.Any)
            return saved.Tag == tag.Tag
                ? (0, "No change found. The remote ETag matches this verified mirror.")
                : (1, "Update available. The remote ETag changed on this verified mirror.");
        if (date.HasValue && known.Modified.HasValue)
            return FileUpdateCheck.CompareMetadata(job, path, size, date, TimeSpan.Zero, savedRemoteDate: known.Modified);
        return (null, "Update status unknown. No comparable validator on this mirror.");
    }

    internal static async Task<(int? Comparison, string Message)?> CheckMirrorAsync(XElement job, string? path, Uri source,
        HttpResponseMessage response, string? localHash, Action<string>? log, CancellationToken token)
    {
        if (path is null || !File.Exists(path) || BackupFile.SourceType(job) != "FixedUrl"
            || JobVariables.UseBrowserForJob(job) || !HasState(job, path)) return null;
        try
        {
            var state = await ReadStateAsync(job, path, token);
            if (state is null || state.JobId is { } id && (!Guid.TryParse((string?)job.Attribute("Guid"), out var owner) || id != owner))
                return null;
            var decision = CompareMirror(job, path, source, response, state, log);
            if (decision is not null && DownloadOptions.VerifyDownloadIntegrity(job)
                && !string.Equals(state.FileHash, localHash ?? await HashFileAsync(path, token), StringComparison.OrdinalIgnoreCase))
                return (1, "Update available. The saved file was modified locally (SHA-256 differs).");
            return decision;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, "Update status unknown. Could not verify the saved mirror metadata.");
        }
    }

    public static string GetStatePath(string output) => output + ".ketarin-state.json";

    internal static bool HasState(XElement job, string path) =>
        JobDatabase.ReadDownloadState(job, path) is not null || Path.Exists(GetStatePath(path));

    private static async Task<DownloadState?> ReadStateAsync(XElement job, string path, CancellationToken token)
    {
        var saved = JobDatabase.ReadDownloadState(job, path);
        if (saved is not null) return JsonSerializer.Deserialize<DownloadState>(saved);
        var sidecar = GetStatePath(path);
        if (!File.Exists(sidecar) || HasReparsePoint(sidecar)) return null;
        saved = await File.ReadAllTextAsync(sidecar, token);
        var state = JsonSerializer.Deserialize<DownloadState>(saved);
        if (state?.JobId is { } owner && Guid.TryParse((string?)job.Attribute("Guid"), out var id) && owner == id
            && File.Exists(path) && !HasReparsePoint(path) && state.FileHash == await HashFileAsync(path, token))
        {
            if (JobDatabase.WriteDownloadState(job, path, saved))
            {
                // Only remove the exact imported metadata after durable storage.
                try { if (await File.ReadAllTextAsync(sidecar, token) == saved && !HasReparsePoint(sidecar)) File.Delete(sidecar); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        return state;
    }

    private static void SaveState(XElement job, string path, DownloadState state)
        => JobDatabase.WriteDownloadState(job, path, JsonSerializer.Serialize(state));

    // A cache key only, never a substitute for a checksum supplied by a publisher.
    internal static string? IntegrityStamp(XElement job, string path, string savedHash)
    {
        if (!Guid.TryParse((string?)job.Attribute("Guid"), out var id) || id == Guid.Empty) return null;
        try
        {
            var file = new FileInfo(path);
            if (HasReparsePoint(file.FullName)) return null;
            using var stream = File.OpenRead(file.FullName);
            var key = FormattableString.Invariant($"v1|{id}|{savedHash}|{stream.Length}|{file.CreationTimeUtc.Ticks}|{file.LastWriteTimeUtc.Ticks}|{file.FullName}");
            return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string GetUrlHash(Uri uri) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uri.AbsoluteUri)));

    // A saved SHA-256 is useful independently of remote ETags or version indicators.
    // It must belong to this job; an imported/unverified record is not a trusted baseline.
    internal static async Task<string?> SavedFileHashAsync(XElement job, string path, CancellationToken token)
    {
        try
        {
            var entry = DownloadVersions.Find(job, path);
            var state = await ReadStateAsync(job, path, token);
            if (state?.JobId is { } owner
                && (!Guid.TryParse((string?)job.Attribute("Guid"), out var id) || owner != id))
                return null;
            var hash = state?.JobId is not null || DownloadVersions.SamePath(BackupFile.PreviousPath(job), path)
                ? state?.FileHash : null;
            hash ??= (bool?)entry?.Attribute("unverified") != true ? (string?)entry?.Attribute("sha256") : null;
            return hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit) ? hash : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return null; }
    }

    // The filesystem timestamp can legitimately remain unchanged when a
    // subsequent download has identical bytes but newer server metadata.
    internal static async Task<DateTimeOffset?> SavedRemoteLastModifiedAsync(XElement job, string? path, Uri uri,
        CancellationToken token, string? localHash = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || !HasState(job, path))
            return null;
        try
        {
            var state = await ReadStateAsync(job, path, token);
            if (state?.LastModified is not { } modified || state.UrlHash != GetUrlHash(uri)
                || state.JobId is { } owner && (!Guid.TryParse((string?)job.Attribute("Guid"), out var id) || owner != id))
                return null;
            if (DownloadOptions.VerifyDownloadIntegrity(job)
                && !string.Equals(state.FileHash, localHash ?? await HashFileAsync(path, token), StringComparison.OrdinalIgnoreCase))
                return null;
            return modified;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool MegaMetadataMatches(DownloadState? state, EntityTagHeaderValue? tag) =>
        state is not null && MegaTransfer.IsMetadataTag(tag)
        && EntityTagHeaderValue.TryParse(state.ETag, out var saved) && MegaTransfer.IsMetadataTag(saved)
        && string.Equals(saved.Tag, tag!.Tag, StringComparison.Ordinal);

    internal static async Task<(int? Comparison, string Message)> CompareSavedMegaAsync(XElement job, string? path, Uri uri,
        long? remoteSize, EntityTagHeaderValue? remoteTag, CancellationToken token, string? localHash = null)
    {
        var sizeComparison = FileUpdateCheck.CompareMetadata(job, path, remoteSize, null, TimeSpan.Zero);
        if (sizeComparison.Comparison == 1) return sizeComparison;
        var unknown = ((int?)null, "Update status unknown. No comparable saved MEGA fingerprint; run Update to establish a baseline.");
        if (string.IsNullOrWhiteSpace(path) || !HasState(job, path)) return unknown;
        if (!File.Exists(path) && !DownloadOptions.ReadFlag(job, "CheckForUpdatesOnly", fallback: false)
            && !DownloadOptions.ReadFlag(job, "IgnoreFileInformation", fallback: false))
            return (1, "Update available. The saved MEGA file is missing.");
        try
        {
            var state = await ReadStateAsync(job, path, token);
            if (state is null || (state.JobId is { } owner
                ? !Guid.TryParse((string?)job.Attribute("Guid"), out var id) || owner != id
                : !DownloadVersions.SamePath(BackupFile.PreviousPath(job), path)))
                return unknown;
            if (state.UrlHash != GetUrlHash(uri))
                return (1, "Update available. The MEGA file link changed.");
            if (File.Exists(path) && !DownloadOptions.ReadFlag(job, "IgnoreFileInformation", fallback: false)
                && DownloadOptions.VerifyDownloadIntegrity(job)
                && !string.Equals(state.FileHash, localHash ?? await HashFileAsync(path, token), StringComparison.OrdinalIgnoreCase))
                return (1, "Update available. The saved MEGA file was modified locally (SHA-256 differs).");
            if (MegaTransfer.IsMetadataTag(remoteTag) && EntityTagHeaderValue.TryParse(state.ETag, out var saved)
                && MegaTransfer.IsMetadataTag(saved))
                return MegaMetadataMatches(state, remoteTag)
                    ? (0, "No change found in the MEGA file link and metadata.")
                    : (1, "Update available. The MEGA file metadata changed.");
            return remoteTag is null
                ? (null, "Update status unknown. MEGA did not provide a comparable file fingerprint.")
                : unknown;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return unknown;
        }
    }

    internal static async Task<bool?> MatchSavedEntityTagAsync(XElement job, string? path, Uri uri,
        EntityTagHeaderValue? remoteTag, CancellationToken token, string? githubAsset = null, string? localHash = null)
    {
        if (!DownloadOptions.UseETagsForJob(job)) remoteTag = null;
        if (string.IsNullOrWhiteSpace(path) || githubAsset is null && (remoteTag is null || remoteTag == EntityTagHeaderValue.Any))
            return null;

        var file = new FileInfo(path);
        if (!file.Exists || !HasState(job, path))
            return null;

        try
        {
            var state = await ReadStateAsync(job, path, token);
            if (state is null || (state.JobId is { } id && (!Guid.TryParse((string?)job.Attribute("Guid"), out var jobId) || id != jobId)))
                return null;

            bool matches;
            if (githubAsset is not null && state.GitHubAsset is not null)
                matches = state.UrlHash == GetUrlHash(uri) && state.GitHubAsset == githubAsset;
            else
            {
                if (remoteTag is null || remoteTag == EntityTagHeaderValue.Any || state.UrlHash != GetUrlHash(uri)
                    || !EntityTagHeaderValue.TryParse(state.ETag, out var savedTag) || savedTag == EntityTagHeaderValue.Any)
                    return null;
                matches = string.Equals(savedTag.Tag, remoteTag?.Tag, StringComparison.Ordinal);
            }
            // Matching server identity is not proof that the local package is intact.
            // Files can be edited or replaced without changing their length or timestamp.
            return matches && (!DownloadOptions.VerifyDownloadIntegrity(job)
                || string.Equals(state.FileHash, localHash ?? await HashFileAsync(path, token), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
