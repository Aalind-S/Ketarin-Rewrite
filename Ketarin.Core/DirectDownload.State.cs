using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

internal static partial class DirectDownload
{
    private sealed record DownloadState(string UrlHash, string? ETag, string FileHash, DateTimeOffset? LastModified, Guid? JobId,
        string? GitHubAsset = null);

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
