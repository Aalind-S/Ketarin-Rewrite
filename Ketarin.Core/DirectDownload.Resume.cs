using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

internal static partial class DirectDownload
{
    // Keep the authenticated file open during fallback. On Windows mark that
    // exact file for deletion, even if its directory entry was replaced.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte disposition, uint size);

    private static void RemoveSupersededCheckpoint(FileStream checkpoint, Action<string> log)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                const uint deleteAccess = 0x10000;
                const int fileDispositionInfo = 4;
                using var handle = ReOpenFile(checkpoint.SafeFileHandle, deleteAccess, FileShare.ReadWrite, 0);
                byte delete = 1;
                if (handle.IsInvalid || !SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, 1))
                    log("Could not retire the completed download's checkpoint. It was left in place.");
            }
            else if (OperatingSystem.IsLinux() && !HasReparsePoint(checkpoint.Name))
            {
                // A renamed or unlinked descriptor must not authorize deleting its replacement.
                var link = new FileInfo($"/proc/self/fd/{checkpoint.SafeFileHandle.DangerousGetHandle()}");
                if (link.LinkTarget == checkpoint.Name) File.Delete(checkpoint.Name);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("Could not retire the completed download's checkpoint. It was left in place.");
        }
    }

    // One checkpoint per job and destination. Never persist URLs, headers or credentials.
    // The trailer contains the representation fingerprint and a digest binding it
    // and the owner to the exact prefix. Unrecognized files are left untouched.
    private sealed class PartialDownload(string path, byte[] owner, byte[] identity, long length,
        EntityTagHeaderValue tag, Uri final, bool canResume) : IDisposable
    {
        internal bool CanResume => canResume;
        internal string CheckpointPath => path;
        internal const int TrailerSize = 64;
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal IncrementalHash Hash => hash;
        public void Dispose() => hash.Dispose();

        internal static PartialDownload? Create(HttpResponseMessage response, Guid? job, Uri source,
            string output, string temporary, bool force)
        {
            if (job is not { } id || id == Guid.Empty || source.Scheme is not ("http" or "https")
                || response.RequestMessage?.RequestUri is not { Scheme: "http" or "https" } effective
                || response.Headers.ETag is not { IsWeak: false } strong || strong.Tag == "*"
                || response.Content.Headers.ContentLength is not long size || size < 1024 * 1024
                || response.Content.Headers.ContentRange is not null || response.Content.Headers.ContentEncoding.Count != 0)
                return null;
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"Ketarin-v1\n{id}\n{Path.GetFullPath(output)}"));
            var remote = SHA256.HashData(Encoding.UTF8.GetBytes($"{source.AbsoluteUri}\n{effective.AbsoluteUri}\n{strong}\n{size}"));
            var name = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(temporary))!, $"Ketarin-{Convert.ToHexString(key)}.partial");
            var ranges = !force && response.Headers.AcceptRanges.Any(x => x.Equals("bytes", StringComparison.OrdinalIgnoreCase));
            return ranges || File.Exists(name) ? new(name, key, remote, size, strong, effective, ranges) : null;
        }

        // A shared download directory must not be able to supply its own proof.
        // Keep the authentication key in local user storage, even in portable mode.
        private static byte[] LocalKey(bool create)
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(root)) throw new IOException("No local user storage.");
            var folder = Path.Combine(root, "Ketarin");
            var keyPath = Path.Combine(folder, "resume-v1.key");
            if (create && !File.Exists(keyPath))
            {
                Directory.CreateDirectory(folder);
                var key = RandomNumberGenerator.GetBytes(32);
                try
                {
                    using var writer = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    writer.Write(key);
                    return key;
                }
                catch (IOException) when (File.Exists(keyPath)) { } // A concurrent job may have created it.
            }
            using var reader = File.OpenRead(keyPath);
            if (reader.Length != 32) throw new IOException("Invalid local resume key.");
            var stored = new byte[32];
            reader.ReadExactly(stored);
            return stored;
        }

        private byte[] Digest(byte[] remote, bool create) =>
            HMACSHA256.HashData(LocalKey(create), (byte[])[.. owner, .. remote, .. hash.GetCurrentHash()]);

        internal async Task<bool> SaveAsync(FileStream stream, string temporary, Action<string> log)
        {
            if (stream.Position <= 0 || stream.Position >= length || File.Exists(path)) return false;
            try
            {
                var offset = stream.Position;
                await stream.WriteAsync(identity);
                await stream.WriteAsync(Digest(identity, create: true));
                await stream.FlushAsync();
                File.Move(temporary, path, overwrite: false);
                log($"Saved {offset:N0} bytes for the next download attempt.");
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log("Could not save the interrupted transfer. The next attempt will start from scratch.");
                return false;
            }
        }

        internal async Task<(FileStream? File, HttpResponseMessage? Response)> TryResumeAsync(
            HttpClient client, Func<HttpRequestMessage> create, string temporary, CancellationToken token, Action<string> log,
            Action<TransferStatus>? statusProgress, Action<FileStream> deferCleanup)
        {
            if (!File.Exists(path)) return default;
            FileStream? file = null;
            HttpResponseMessage? range = null;
            try
            {
                if (HasReparsePoint(path)) return default;
                file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                    OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None, 65536,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var offset = file.Length - TrailerSize;
                if (offset <= 0) return default;
                statusProgress?.Invoke(new(TransferPhase.Resuming));
                var buffer = new byte[65536];
                while (file.Position < offset)
                {
                    var count = (int)Math.Min(buffer.Length, offset - file.Position);
                    await file.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                    hash.AppendData(buffer, 0, count);
                }
                var remote = new byte[32];
                var digest = new byte[32];
                await file.ReadExactlyAsync(remote, token);
                await file.ReadExactlyAsync(digest, token);
                if (!CryptographicOperations.FixedTimeEquals(digest, Digest(remote, create: false)))
                {
                    log("Unrecognized or damaged partial file. Leaving it untouched and restarting.");
                    return default;
                }
                if (!canResume || !remote.AsSpan().SequenceEqual(identity) || offset >= length)
                {
                    deferCleanup(file);
                    file = null;
                    log("Using a full download. Keeping the checkpoint until the new file is saved.");
                    return default;
                }
                using var request = create();
                request.Headers.IfNoneMatch.Clear();
                request.Headers.IfModifiedSince = null;
                request.Headers.Range = new RangeHeaderValue(offset, length - 1);
                request.Headers.IfRange = new RangeConditionHeaderValue(tag);
                request.Headers.AcceptEncoding.Clear();
                request.Headers.AcceptEncoding.ParseAdd("identity");
                range = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                var headers = range.Content.Headers;
                if (range.StatusCode != HttpStatusCode.PartialContent || !tag.Equals(range.Headers.ETag)
                    || range.RequestMessage?.RequestUri?.AbsoluteUri != final.AbsoluteUri
                    || headers.ContentRange is not { } bytes || !bytes.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                    || bytes.From != offset || bytes.To != length - 1 || bytes.Length != length
                    || headers.ContentLength != length - offset || headers.ContentEncoding.Count != 0)
                {
                    deferCleanup(file);
                    file = null;
                    log("Server did not confirm the requested range. Restarting from the full response.");
                    return default;
                }
                token.ThrowIfCancellationRequested();
                CheckSpace(temporary, length - offset);
                File.Move(path, temporary, overwrite: false);
                log($"Resuming download at byte {offset:N0} of {length:N0}.");
                var result = (file, range);
                file = null;
                range = null;
                return result;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
            {
                log("Resume unavailable. Continuing with the full response.");
                return default;
            }
            finally
            {
                range?.Dispose();
                if (file is not null) await file.DisposeAsync();
                if (file is not null || range is not null) hash.GetHashAndReset();
            }
        }
    }
}
