#nullable enable
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

internal static class MegaMetadataTests
{
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(v => (byte)(v + 1)).ToArray();
    private const string Handle = "QUJDREVG";
    private static string Base64(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static readonly Uri Link = new($"https://mega.nz/file/{Handle}#{Base64(Key)}");

    private static string Attributes(string name, string? fingerprint)
    {
        var json = fingerprint is null ? JsonSerializer.Serialize(new { n = name }) : JsonSerializer.Serialize(new { n = name, c = fingerprint });
        var plain = Encoding.UTF8.GetBytes("MEGA" + json);
        Array.Resize(ref plain, (plain.Length + 15) / 16 * 16);
        using var aes = Aes.Create();
        aes.Key = Enumerable.Range(0, 16).Select(i => (byte)(Key[i] ^ Key[i + 16])).ToArray();
        return Base64(aes.EncryptCbc(plain, new byte[16], PaddingMode.None));
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal string Reply = JsonSerializer.Serialize(new[] { new { s = 4, at = Attributes("fixture.exe", "fingerprint1") } });
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.Method != HttpMethod.Post || request.RequestUri?.Scheme != "https"
                || request.RequestUri.Host != "g.api.mega.co.nz" || request.RequestUri.AbsolutePath != "/cs")
                throw new Exception("Unexpected MEGA metadata endpoint.");
            var body = await request.Content!.ReadAsStringAsync(token);
            using var json = JsonDocument.Parse(body);
            var command = json.RootElement[0];
            if (command.GetProperty("a").GetString() != "g" || command.GetProperty("p").GetString() != Handle
                || command.EnumerateObject().Count() != 2 || body.Contains(Base64(Key), StringComparison.Ordinal)
                || request.RequestUri.AbsoluteUri.Contains(Base64(Key), StringComparison.Ordinal))
                throw new Exception("MEGA request exposed the key or requested a transfer URL.");
            return new HttpResponseMessage(Status) { Content = new StringContent(Reply) };
        }
    }

    internal static async Task Run()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var log = new List<string>();
        var metadata = await MegaTransfer.ProbeAsync(client, Link, default, log.Add)
            ?? throw new Exception("MEGA metadata was not parsed.");
        if (metadata.Size != 4 || metadata.FileName != "fixture.exe" || !MegaTransfer.IsMetadataTag(metadata.Identity))
            throw new Exception("MEGA metadata did not resolve the size, name and fingerprint.");
        var legacy = await MegaTransfer.ProbeAsync(client, new Uri($"https://mega.co.nz/#!{Handle}!{Base64(Key)}"), default);
        if (legacy?.Identity?.Tag != metadata.Identity?.Tag)
            throw new Exception("MEGA legacy file links did not resolve.");
        var (_, package) = await RemoteFileProbe.ResolveMegaPackageAsync(client, Link, default);
        using (package)
        {
            if (RemoteFileProbe.GetFileSize(package) != 4 || package.Headers.ETag?.Tag != metadata.Identity?.Tag
                || package.Content.Headers.ContentDisposition?.FileNameStar != "fixture.exe")
                throw new Exception("MEGA metadata was not propagated to the download plan.");
        }
        handler.Reply = JsonSerializer.Serialize(new[] { new { s = 4, at = Attributes("fixture.exe", "fingerprint2") } });
        var changed = await MegaTransfer.ProbeAsync(client, Link, default)
            ?? throw new Exception("MEGA changed metadata was not parsed.");
        if (changed.Identity?.Tag == metadata.Identity?.Tag) throw new Exception("Same-size fingerprint change missed.");
        handler.Reply = JsonSerializer.Serialize(new[] { new { s = 4, at = Attributes("fixture.exe", null) } });
        var noFingerprint = await MegaTransfer.ProbeAsync(client, Link, default);
        if (noFingerprint?.Size != 4 || noFingerprint.Identity is not null) throw new Exception("Missing fingerprint invented an identity.");
        handler.Reply = JsonSerializer.Serialize(new[] { new { s = 4, at = Attributes("../unsafe.exe", "x") } });
        if ((await MegaTransfer.ProbeAsync(client, Link, default))?.FileName is not null)
            throw new Exception("Unsafe MEGA metadata filename accepted.");
        handler.Reply = "[-9]";
        if (await MegaTransfer.ProbeAsync(client, Link, default) is not null) throw new Exception("API error treated as metadata.");
        handler.Reply = JsonSerializer.Serialize(new[] { new { s = 4, at = Attributes("fixture.exe", "fingerprint1") } });
        var wrongKey = new byte[32];
        if (await MegaTransfer.ProbeAsync(client, new Uri($"https://mega.nz/file/{Handle}#{Base64(wrongKey)}"), default) is not null)
            throw new Exception("Invalid decryption key produced trusted metadata.");
        handler.Status = HttpStatusCode.ServiceUnavailable;
        if (await MegaTransfer.ProbeAsync(client, Link, default) is not null) throw new Exception("HTTP failure did not fall back.");
        if (log.Any(line => line.Contains(Base64(Key), StringComparison.Ordinal) || line.Contains(Handle, StringComparison.Ordinal)))
            throw new Exception("MEGA metadata log leaked the public link.");

        var folder = Directory.CreateTempSubdirectory("ketarin-mega-fixture-").FullName;
        try
        {
            var path = Path.Combine(folder, "fixture.exe");
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            var id = Guid.NewGuid();
            var job = new XElement("ApplicationJob", new XAttribute("Guid", id), new XElement("Name", "MEGA fixture"),
                new XElement("PreviousLocation", path), new XElement("FixedDownloadUrl", Link.AbsoluteUri), new XElement("TargetPath", path));
            var originalHash = await DirectDownload.HashFileAsync(path, default);
            void Save(EntityTagHeaderValue? tag, Guid? owner = null)
            {
                JobDatabase.WriteDownloadState(job, path, JsonSerializer.Serialize(new
                {
                    UrlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Link.AbsoluteUri))),
                    ETag = tag?.ToString(), FileHash = originalHash, LastModified = (string?)null, JobId = owner ?? id
                }));
            }
            async Task Expect(int? expected, Uri link, long? size, EntityTagHeaderValue? tag)
            {
                var result = await DirectDownload.CompareSavedMegaAsync(job, path, link, size, tag, default);
                if (result.Comparison != expected) throw new Exception($"Expected {expected}, got {result.Comparison}: {result.Message}");
            }
            Save(null);
            await Expect(null, Link, 4, metadata.Identity); // RC74 baseline needs one verified Update.
            await Expect(1, new Uri($"https://mega.nz/file/RkVEQ0JB#{Base64(Key)}"), null, null);
            Save(metadata.Identity);
            await Expect(0, Link, 4, metadata.Identity);
            File.Delete(path);
            await Expect(1, Link, 4, metadata.Identity);
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            await Expect(1, Link, 4, changed.Identity);
            await Expect(1, Link, 5, null);
            await Expect(null, Link, 4, null);
            await File.WriteAllBytesAsync(path, [4, 3, 2, 1]);
            await Expect(1, Link, 4, metadata.Identity);
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            Save(metadata.Identity, Guid.NewGuid());
            await Expect(null, Link, 4, metadata.Identity);
            Save(metadata.Identity);

            // Verify normal Update recognizes the saved metadata before invoking
            // an external transfer. Do not permit an actual Megatools process.
            var oldPath = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", "");
                if (MegaTransfer.FindExecutable() is null)
                {
                    var occupied = Path.Combine(folder, "existing.tmp");
                    await File.WriteAllTextAsync(occupied, "other writer");
                    try
                    {
                        await MegaTransfer.DownloadAsync(Link, occupied, TimeSpan.FromSeconds(1), default, null);
                        throw new Exception("An occupied staging path was accepted.");
                    }
                    catch (IOException) { }
                    if (await File.ReadAllTextAsync(occupied) != "other writer")
                        throw new Exception("MEGA changed an existing staging file.");
                    var result = await DirectDownload.RunAsync(job, path, false, default, log.Add, Link,
                        requireOwnership: true, plannedMetadata: new FileMetadata(4, null, metadata.Identity, FileName: "fixture.exe"));
                    if (result != DownloadResult.Unchanged)
                        throw new Exception("Normal Update redownloaded unchanged MEGA file.");
                    try
                    {
                        await DirectDownload.RunAsync(job, path, false, default, log.Add, Link,
                            requireOwnership: true, plannedMetadata: new FileMetadata(4, null, changed.Identity, FileName: "fixture.exe"));
                        throw new Exception("Normal Update skipped a changed MEGA fingerprint.");
                    }
                    catch (InvalidDataException error) when (error.Message.Contains("Megatools is not installed", StringComparison.Ordinal)) { }
                    try
                    {
                        await DirectDownload.RunAsync(job, path, false, default, log.Add, Link,
                            requireOwnership: true, force: true, plannedMetadata: new FileMetadata(4, null, metadata.Identity, FileName: "fixture.exe"));
                        throw new Exception("Force download did not bypass MEGA metadata reuse.");
                    }
                    catch (InvalidDataException error) when (error.Message.Contains("Megatools is not installed", StringComparison.Ordinal)) { }
                    if (!Directory.EnumerateFiles(folder, "*.tmp").SequenceEqual([occupied]))
                        throw new Exception("Failed MEGA startup leaked a partial file or removed another writer's file.");
                    if (await DirectDownload.HashFileAsync(path, default) != originalHash)
                        throw new Exception("Failed MEGA update changed the saved file.");
                }
            }
            finally { Environment.SetEnvironmentVariable("PATH", oldPath); }
        }
        finally { Directory.Delete(folder, recursive: true); }

        using var input = new MemoryStream([1, 2, 3, 4]);
        using var output = new MemoryStream();
        using var idle = new CancellationTokenSource();
        var progress = new List<TransferStatus>();
        await MegaTransfer.CopyPayloadAsync(input, output, 4, TimeSpan.FromSeconds(1), idle, default, progress.Add);
        if (progress.Count != 2 || progress.Any(update => update.Total != 4 || update.Phase != TransferPhase.Downloading)
            || progress[^1].Received != 4 || !output.ToArray().SequenceEqual(new byte[] { 1, 2, 3, 4 }))
            throw new Exception("MEGA download progress did not carry its total size.");
        input.Position = 0;
        try
        {
            var received = await MegaTransfer.CopyPayloadAsync(input, output, 5, TimeSpan.FromSeconds(1), idle, default, null);
            MegaTransfer.ValidateReceivedSize(received, 5);
            throw new Exception("Short MEGA payload was accepted.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("reported file size", StringComparison.Ordinal)) { }
        Console.WriteLine("PASS: MEGA metadata request, encrypted attributes, link/fingerprint/size comparison, update skip, transfer progress and fallback.");
    }
}
