using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class MegaTransfer
{
    internal static string ToolDirectory => Path.Combine(AppContext.BaseDirectory, "Tools", "Megatools");
    internal static string Executable => Path.Combine(ToolDirectory, "megatools.exe");
    internal static string? FindExecutable()
    {
        if (File.Exists(Executable)) return Executable;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(directory)) continue;
            try
            {
                var path = Path.Combine(directory, "megatools.exe");
                if (File.Exists(path)) return Path.GetFullPath(path);
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ListingSupport = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<bool> SupportsListingAsync(string executable, TimeSpan timeout, CancellationToken token)
    {
        if (ListingSupport.TryGetValue(executable, out var supports)) return supports;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var start = StartExecutable(executable);
        start.ArgumentList.Add("dl"); start.ArgumentList.Add("--help");
        using var process = Process.Start(start) ?? throw new IOException("Could not start Megatools.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var help = await output + await error;
            if (process.ExitCode != 0) throw new InvalidDataException("Could not determine Megatools capabilities.");
            supports = System.Text.RegularExpressions.Regex.IsMatch(help, @"(?m)^\s*--list(?:[\s=]|$)");
            if (supports) ListingSupport[executable] = true;
            return supports;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        { throw new TimeoutException("Megatools help command timed out.", ex); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    internal const string OfficialDownload = "https://xff.cz/megatools/builds/builds/megatools-1.12.3.20261204-win64.zip";
    internal const string LatestVersionUrl = "https://xff.cz/megatools/builds/LATEST";

    internal static Uri OfficialBuildUri(string? latest)
    {
        var name = latest?.Trim();
        if (name is not null && System.Text.RegularExpressions.Regex.IsMatch(name, @"^megatools-[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{8}$")
            && Version.TryParse(name["megatools-".Length..], out var version)
            && version >= new Version(1, 12, 3, 20261204))
            return new Uri("https://xff.cz/megatools/builds/builds/" + name + "-win64.zip");
        return new Uri(OfficialDownload);
    }

    internal static bool IsMega(Uri url) => url.Scheme == "https" &&
        url.IdnHost.ToLowerInvariant() is "mega.nz" or "www.mega.nz" or "mega.co.nz" or "www.mega.co.nz" or "mega.app" or "www.mega.app";

    internal static Uri Validate(Uri url)
    {
        if (!IsMega(url) || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            !(url.AbsolutePath.StartsWith("/file/", StringComparison.Ordinal) && url.Fragment.Length > 1 ||
              url.AbsolutePath == "/" && url.Fragment.StartsWith("#!", StringComparison.Ordinal)))
            throw new InvalidDataException("MEGA jobs require a public single-file HTTPS link, including its decryption key. Folder links are not supported.");
        return url;
    }

    internal sealed record Metadata(long Size, string? FileName, EntityTagHeaderValue? Identity);

    private const int MaxMetadataBytes = 64 * 1024;

    private static bool TryLinkParts(Uri url, out string handle, out byte[] key)
    {
        handle = ""; key = [];
        Validate(url);
        string encodedKey;
        if (url.AbsolutePath.StartsWith("/file/", StringComparison.Ordinal))
        {
            handle = url.AbsolutePath["/file/".Length..].TrimEnd('/');
            encodedKey = url.Fragment[1..];
        }
        else
        {
            var parts = url.Fragment[2..].Split('!');
            if (parts.Length != 2) return false;
            handle = parts[0]; encodedKey = parts[1];
        }
        if (handle.Length != 8 || !IsBase64Url(handle) || encodedKey.Length != 43 || !IsBase64Url(encodedKey))
            return false;
        try { key = DecodeBase64Url(encodedKey); return key.Length == 32; }
        catch (FormatException) { return false; }
    }

    private static bool IsBase64Url(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static byte[] DecodeBase64Url(string value) =>
        Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));

    // The public-file "g" request without a download-URL flag supplies size and
    // encrypted attributes only. Never transmit the decryption key to the API.
    // A failed metadata lookup must not prevent an ordinary Megatools transfer.
    internal static async Task<Metadata?> ProbeAsync(HttpClient client, Uri url, CancellationToken token, Action<string>? log = null)
    {
        if (!TryLinkParts(url, out var handle, out var key)) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Metadata is optional; do not spend the entire connection timeout
        // on a failed lookup before starting the existing Megatools path.
        deadline.CancelAfter(client.Timeout == Timeout.InfiniteTimeSpan || client.Timeout > TimeSpan.FromSeconds(15)
            ? TimeSpan.FromSeconds(15) : client.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri($"https://g.api.mega.co.nz/cs?id={RandomNumberGenerator.GetInt32(int.MaxValue)}"))
            {
                Content = new StringContent(JsonSerializer.Serialize(new[] { new { a = "g", p = handle } }), Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxMetadataBytes)
                throw new InvalidDataException("MEGA metadata response unavailable.");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var count = await stream.ReadAsync(chunk, deadline.Token);
                if (count == 0) break;
                if (buffer.Length + count > MaxMetadataBytes)
                    throw new InvalidDataException("MEGA metadata response is too large.");
                buffer.Write(chunk, 0, count);
            }
            using var document = JsonDocument.Parse(buffer.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1
                || root[0].ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("MEGA metadata response unavailable.");
            var item = root[0];
            if (item.TryGetProperty("e", out var error) && error.ValueKind == JsonValueKind.Number &&
                error.TryGetInt32(out var code) && code < 0)
                throw new InvalidDataException("MEGA returned a public-file error.");
            if (!item.TryGetProperty("s", out var sizeValue) || sizeValue.ValueKind != JsonValueKind.Number
                || !sizeValue.TryGetInt64(out var size) || size < 0)
                throw new InvalidDataException("MEGA metadata did not contain a valid size.");

            string? name = null;
            EntityTagHeaderValue? identity = null;
            if (item.TryGetProperty("at", out var attrValue) && attrValue.ValueKind == JsonValueKind.String
                && attrValue.GetString() is { Length: > 0 } encoded)
            {
                // Public file keys contain both halves of the attribute cipher key.
                // Decrypt AES-CBC locally and validate the MEGA marker before using
                // the name or the content fingerprint returned in the attributes.
                if (!IsBase64Url(encoded)) throw new InvalidDataException("Invalid MEGA attributes.");
                var encrypted = DecodeBase64Url(encoded);
                using var aes = Aes.Create();
                aes.Key = Enumerable.Range(0, 16).Select(i => (byte)(key[i] ^ key[i + 16])).ToArray();
                var plain = aes.DecryptCbc(encrypted, new byte[16], PaddingMode.None);
                var length = plain.Length;
                while (length > 0 && plain[length - 1] == 0) length--;
                if (length < 6 || !plain.AsSpan(0, 4).SequenceEqual("MEGA"u8))
                    throw new InvalidDataException("Could not decrypt MEGA file attributes.");
                using var attributes = JsonDocument.Parse(plain.AsMemory(4, length - 4));
                if (attributes.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid MEGA attributes.");
                if (attributes.RootElement.TryGetProperty("n", out var fileName) && fileName.ValueKind == JsonValueKind.String
                    && fileName.GetString() is { } candidate && BatchDownload.IsSafeFileName(candidate)
                    && !candidate.Contains('/') && !candidate.Contains('\\'))
                    name = candidate;
                if (attributes.RootElement.TryGetProperty("c", out var fingerprint) && fingerprint.ValueKind == JsonValueKind.String
                    && fingerprint.GetString() is { Length: > 0 })
                {
                    // Not an HTTP ETag or cryptographic package checksum: this
                    // namespaced tag represents the MEGA file's metadata fingerprint.
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                        size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + encoded)));
                    identity = new EntityTagHeaderValue($"\"mega-{hash}\"");
                }
            }
            log?.Invoke($"MEGA metadata: {size:N0} bytes{(identity is null ? " (no file fingerprint)" : "")}.");
            return new Metadata(size, name, identity);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is
            HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException or CryptographicException or FormatException)
        {
            log?.Invoke("MEGA metadata unavailable. Falling back to Megatools.");
            return null;
        }
    }

    internal static bool IsMetadataTag(EntityTagHeaderValue? tag) => tag?.Tag is { Length: 71 } value
        && value.StartsWith("\"mega-", StringComparison.Ordinal) && value[^1] == '"' && value[6..^1].All(char.IsAsciiHexDigit);

    private static ProcessStartInfo StartInfo(Uri url, params string[] args)
    {
        Validate(url);
        var executable = FindExecutable() ?? throw new InvalidDataException("Megatools is not installed. Use Preferences > Global settings > Plugins or install megatools.exe on PATH.");
        var start = StartExecutable(executable);
        foreach (var arg in new[] { "dl", "--ignore-config-file", "--no-ask-password" }.Concat(args).Append(url.AbsoluteUri))
            start.ArgumentList.Add(arg);
        return start;
    }

    private static ProcessStartInfo StartExecutable(string executable) => new(executable)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
    };

    internal static async Task<string> FileNameAsync(Uri url, TimeSpan timeout, CancellationToken token, Func<Task<string?>>? filenameHint = null)
    {
        Validate(url);
        var executable = FindExecutable() ?? throw new InvalidDataException("Megatools is not installed. Use Preferences > Global settings > Plugins or install it on PATH.");
        if (!await SupportsListingAsync(executable, timeout, token))
        {
            var nameHint = filenameHint is null ? null : await filenameHint();
            if (nameHint is not null && BatchDownload.IsSafeFileName(nameHint)) return nameHint;
            throw new InvalidDataException("This Megatools version cannot list filenames. Select Save to file and enter a filename, or update Megatools to a version with --list support.");
        }
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(timeout);
        using var process = Process.Start(StartInfo(url, "--list")) ?? throw new IOException("Could not start Megatools.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(idle.Token);
        var error = process.StandardError.ReadToEndAsync(idle.Token);
        try
        {
            await process.WaitForExitAsync(idle.Token);
            var text = await output; _ = await error;
            if (process.ExitCode != 0) throw new HttpRequestException($"Megatools could not list the public file (exit {process.ExitCode}). Check access and transfer quota.");
            var rows = text.Split(['\r','\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (rows.Length != 1) throw new InvalidDataException("Megatools did not return exactly one file.");
            var split = rows[0].IndexOf(' ');
            if (split < 0 || !Uri.TryCreate(rows[0][..split], UriKind.Absolute, out var listed) || !IsMega(listed))
                throw new InvalidDataException("Invalid Megatools file listing. Use a current Megatools build.");
            var name = rows[0][(split + 1)..].Trim();
            if (!BatchDownload.IsSafeFileName(name) || name.Contains('/') || name.Contains('\\'))
                throw new InvalidDataException("MEGA returned an unsafe filename.");
            return name;
        }
        catch (OperationCanceledException errorCancellation) when (!token.IsCancellationRequested)
        { throw new TimeoutException("Megatools file listing timed out.", errorCancellation); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    internal static async Task DownloadAsync(Uri url, string output, TimeSpan timeout, CancellationToken token, Action<TransferStatus>? progress, long? total = null, Action<string>? log = null)
    {
        token.ThrowIfCancellationRequested();
        var file = File.Open(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (file)
                await DownloadToStreamAsync(url, file, timeout, token, progress, total);
        }
        catch
        {
            await DirectDownload.CleanupPartialAsync(output, log ?? Console.WriteLine);
            throw;
        }
    }

    private static async Task DownloadToStreamAsync(Uri url, Stream file, TimeSpan timeout, CancellationToken token,
        Action<TransferStatus>? progress, long? total)
    {
        using var process = Process.Start(StartInfo(url, "--path", "-")) ?? throw new IOException("Could not start Megatools.");
        process.StandardInput.Close();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stderr = process.StandardError.ReadToEndAsync(idle.Token);
        try
        {
            var received = await CopyPayloadAsync(process.StandardOutput.BaseStream, file, total, timeout, idle, token, progress);
            idle.CancelAfter(timeout);
            await process.WaitForExitAsync(idle.Token);
            _ = await stderr;
            if (process.ExitCode != 0) throw new HttpRequestException($"Megatools download failed (exit {process.ExitCode}). Check file availability and transfer quota.");
            ValidateReceivedSize(received, total);
        }
        catch (OperationCanceledException errorCancellation) when (!token.IsCancellationRequested)
        { throw new TimeoutException("Megatools download stopped responding.", errorCancellation); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    internal static async Task<long> CopyPayloadAsync(Stream input, Stream output, long? total, TimeSpan timeout,
        CancellationTokenSource idle, CancellationToken token, Action<TransferStatus>? progress)
    {
        var buffer = new byte[64 * 1024];
        long received = 0;
        progress?.Invoke(new(TransferPhase.Downloading, 0, total) { Restarted = true });
        while (true)
        {
            idle.CancelAfter(timeout);
            var count = await input.ReadAsync(buffer, idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (count == 0) break;
            if (total is { } expected && received + count > expected)
                throw new InvalidDataException("MEGA file size changed during download. The existing file was preserved.");
            await BandwidthLimiter.WaitAsync(count, token);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            received += count;
            progress?.Invoke(new(TransferPhase.Downloading, received, total));
        }
        return received;
    }

    internal static void ValidateReceivedSize(long received, long? total)
    {
        // Only after Megatools reports success: preserve its specific failure
        // (for example, transfer quota) if it did not complete the download.
        if (total is { } size && received != size)
            throw new InvalidDataException("MEGA download did not match the reported file size. The existing file was preserved.");
    }
}
