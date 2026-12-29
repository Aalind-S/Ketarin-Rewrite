#nullable enable
using System.Net;
using System.Text.Json;
using System.Xml.Linq;

internal static class MigrationFixTests
{
    private static XElement Variable(string name, string value) => new("item", new XElement("key", new XElement("string", name)),
        new XElement("value", new XElement("UrlVariable", new XElement("VariableType", "Textual"), new XElement("TextualContent", value))));

    internal static async Task Run()
    {
        string[] tricky = ["TA_enhanced-v5.53.1-debug.zip", "TA_enhanced-v5.53.1.zip"];
        if (GitHubReleaseSource.PickByName(tricky, name => name, "TA_enhanced-v*.zip;!*-debug.zip") != tricky[1])
            throw new Exception("Release asset exclusion did not select the non-debug variant.");
        try
        {
            GitHubReleaseSource.PickByName(tricky, name => name, "TA_enhanced-v*.zip");
            throw new Exception("Ambiguous release asset selection was accepted.");
        }
        catch (InvalidDataException) { }
        string[] variants = ["image-PLUS.img", "image-Partitioned.img", "image-debug.img", "image.img"];
        if (GitHubReleaseSource.PickByName(variants, name => name, "*.img;!(plus, partition);!*-debug.img") != variants[3])
            throw new Exception("Fragment and wildcard exclusions did not select the base image.");
        try
        {
            GitHubReleaseSource.PickByName(variants, name => name, "*.img;!(plus, ,partition)");
            throw new Exception("An empty exclusion fragment was accepted.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("nonempty filename fragments")) { }
        var assetLog = new List<string>();
        try
        {
            string[] images = ["a.img", "a-debug.img", "b.img", "README", "c.img"];
            GitHubReleaseSource.PickByName(images, name => name, "*.img;!*-debug.img", assetLog.Add);
            throw new Exception("Ambiguous images must still be rejected.");
        }
        catch (InvalidDataException) { }
        if (!assetLog.SequenceEqual(new[] { "Matched release asset 1/3: a.img", "Matched release asset 2/3: b.img", "Matched release asset 3/3: c.img" }))
            throw new Exception("Expected all matching release filenames after exclusions.");
        if (VersionSuggestion.ArtifactPattern("Vector-v2.2-3120-Release") != "Vector-v*-Release"
            || VersionSuggestion.ArtifactPattern("PlayIntegrityFork-CI_#693") != "PlayIntegrityFork-CI_#*"
            || VersionSuggestion.ArtifactPattern("tool-win-x64") != "tool-win-x64")
            throw new Exception("Artifact pattern suggestion changed the wrong tokens.");
        if (SourceForgeSource.FeedUri("https://sourceforge.net/projects/ergdev/files/kernel-raphael-6.12/2026-12-24/", "").Query
            != "?path=%2Fkernel-raphael-6.12%2F2026-12-24")
            throw new Exception("Full SourceForge folder URL was not interpreted.");
        Console.WriteLine("PASS: asset exclusions, artifact pattern suggestions and SourceForge folder URL.");
        string[] translate = ["XPTranslateText-3.0.0.apk", "XPTranslateText-hook-only-3.0.0.apk", "XPTranslateText-server-only-3.0.0.apk"];
        if (GitHubReleaseSource.PickByName(translate, name => name,
                "XPTranslateText-*.apk;!XPTranslateText-hook-only-*.apk;!XPTranslateText-server-only-*.apk") != translate[0])
            throw new Exception("Multiple asset exclusions did not select the full APK.");
        await SourceForgeSourceTests.Run();
        using var handler = new ArtifactsFixture();
        using var client = new HttpClient(handler);
        var source = new XElement("GitHubArtifact", new XElement("Repository", "https://github.com/test/artifacts"),
            new XElement("Name", "Vector-v*-Release"));
        var asset = await GitHubAdditionalSources.FindArtifactAsync(client, source, default);
        if (asset.FileName != "Vector-v2.2-3120-Release.zip" || asset.Tag != "3" || handler.Last!.Query.Contains("name="))
            throw new Exception("Wildcard artifact selection used the pattern as the filename or selected the wrong artifact.");
        source.SetElementValue("Name", "PlayIntegrityFork-CI_#*");
        asset = await GitHubAdditionalSources.FindArtifactAsync(client, source, default);
        if (asset.FileName != "PlayIntegrityFork-CI_#693.zip" || asset.Tag != "5")
            throw new Exception("Build-number pattern did not match.");
        source.SetElementValue("Repository", "https://github.com/test/artifacts/actions?query=is%3Asuccess%20branch%3Amain");
        asset = await GitHubAdditionalSources.FindArtifactAsync(client, source, default);
        if (asset.Tag != "5" || !handler.Requests.Any(uri => uri.AbsolutePath.EndsWith("/runs/12/artifacts"))
            || !handler.Requests.Any(uri => uri.Query.Contains("status=success") && uri.Query.Contains("branch=main")))
            throw new Exception("Artifact wildcard did not preserve Actions filters.");
        source.SetElementValue("Repository", "https://github.com/test/artifacts");
        source.SetElementValue("Name", "Vector-v2.2-3120-Release");
        asset = await GitHubAdditionalSources.FindArtifactAsync(client, source, default);
        if (!handler.Last!.Query.Contains("name=") || asset.Tag != "3")
            throw new Exception("Exact artifact name behavior changed.");

        var job = new XElement("ApplicationJob", new XElement("Name", "fixture"), new XElement("SourceType", "GitHubRelease"),
            new XElement("Variables", Variable("version", "2.3.4"), Variable("date", "20261226")));
        var workspace = new XDocument(new XElement("Jobs", job, new XElement("ProfileVariables", Variable("android", "16"), Variable("version", "global"))));
        var variables = new JobVariables(client, job);
        variables.SetSourceVersion("native-tag");
        if (await variables.ResolveValueAsync("version", default) != "2.3.4" || variables.SourceVersion != "native-tag")
            throw new Exception("Explicit version did not take priority over the source tag.");
        var address = await variables.ResolveReleaseSelectionAsync("https://github.com/test/{android}.0-{date}", "TWRP_*", default);
        if (!address.AbsolutePath.StartsWith("/test/16.0-20261226/releases/"))
            throw new Exception("Job and inherited repository variables were not resolved.");
        job.Element("Variables")!.Elements("item").First().Remove();
        variables = new JobVariables(client, job);
        variables.SetSourceVersion("native-tag");
        if (await variables.ResolveValueAsync("version", default) != "global")
            throw new Exception("Inherited version was ignored.");
        workspace.Root!.Element("ProfileVariables")!.Elements("item").Last().Remove();
        variables = new JobVariables(client, job);
        variables.SetSourceVersion("native-tag");
        if (await variables.ResolveValueAsync("version", default) != "native-tag")
            throw new Exception("Native version fallback was lost.");
        if (!ArchiveSetup.WantsTarContainer("Windows_x86-64_ffms2.tar", "*.tar", "")
            || ArchiveSetup.WantsTarContainer("Windows_x86-64_ffms2.tar", "*", "")
            || ArchiveSetup.WantsTarContainer("Windows_x86-64_ffms2.tar", "*.tar", "Windows*"))
            throw new Exception("Explicit TAR-container filtering was incorrect.");
        Console.WriteLine("PASS: wildcard artifacts, workflow filters, exact names, repository variables, preferred version and explicit TAR container.");
        await VerifyTarContainerAsync();

        var edited = new XElement("ApplicationJob", new XElement("Name", "Fixture"), new XElement("TargetPath", @"C:\bins\"),
            new XElement("ExecuteCommand", @"7z x -oC:\bins {file}"),
            new XElement("SetupInstructions", new XElement("SetupInstruction", new XElement("Destination", @"C:\bins"))),
            new XElement("Variables", Variable("path", @"C:\bins"), Variable("token", @"C:\bins")),
            new XElement("DownloadedVersions", new XElement("Version", @"C:\bins")), new XElement("PreviousLocation", @"C:\bins"));
        var categories = JobFindReplace.Categories.ToHashSet();
        var auditLog = new List<string>();
        var duplicate = Guid.NewGuid();
        BackupAudit.Run(new[] { duplicate.ToString("D"), duplicate.ToString("B").ToUpperInvariant() }
            .Select(value => new XElement("ApplicationJob", new XAttribute("Guid", value), new XElement("Name", "Shared"))).ToArray(), auditLog.Add);
        if (auditLog.Count(line => line.Contains("GUID is shared")) != 2 || auditLog.Any(line => line.Contains("Select by GUID")))
            throw new Exception("Duplicate job identity audit was ambiguous.");
        auditLog.Clear();
        BackupAudit.Run([
            new XElement("ApplicationJob", new XElement("Name", "Imported"), new XElement("SourceType", "Unknown / source")),
            new XElement("ApplicationJob", new XElement("Name", "Later"), new XElement("FixedDownloadUrl", "{url}"))
        ], auditLog.Add);
        if (!auditLog.Contains("Imported") || !auditLog.Contains("Later")
            || !auditLog.Any(line => line.Contains("undefined variable 'url'")))
            throw new Exception("An invalid imported source interrupted audit or hid an undefined URL.");

        var stale = new XElement("ApplicationJob", new XElement("Name", "Test"));
        var preview = JobFindReplace.Search([stale], categories, "Test", "Done", false, true).Single();
        preview.Field.ReplaceNodes(new XElement("Nested", "Test"));
        if (JobFindReplace.IsCurrent(preview, false)) throw new Exception("Structured field accepted for replacement.");
        preview.Field.Value = "Done";
        preview.Field.Name = "UserNotes";
        if (JobFindReplace.IsCurrent(preview, true)) throw new Exception("Renamed field accepted for undo.");
        preview.Field.Name = "Name";
        preview.Field.Remove();
        stale.Add(new XElement("Container", preview.Field));
        if (JobFindReplace.IsCurrent(preview, true)) throw new Exception("Moved field accepted for undo.");

        var large = new XElement("ApplicationJob", new XElement("UserNotes", "x" + new string('y', 2097151)));
        try
        {
            JobFindReplace.Search([large], categories, "x", "xx", false, true);
            throw new Exception("Replacement ignored the unchanged suffix.");
        }
        catch (InvalidDataException) { }
        large.Element("UserNotes")!.Value = "xx" + new string('y', 750000);
        var mixed = JobFindReplace.Search([large], categories, "x|y+", "$0", true, true).Single();
        if (mixed.After != mixed.Before) throw new Exception("Valid variable-length matches changed text.");
        Console.WriteLine("PASS: imported source audit, stale XML edits and cumulative replacement bounds.");
        var original = new XElement(edited);
        var matches = JobFindReplace.Search([edited], categories, @"C:\bins", @"D:\Tools$1", false, false);
        if (matches.Length != 4 || matches.Any(match => !match.After.Contains(@"D:\Tools$1")) || !XNode.DeepEquals(edited, original))
            throw new Exception("Find and Replace touched protected data, didn't match expected fields, or mutated before confirmation.");
        JobFindReplace.Validate(matches);
        foreach (var match in matches) match.Field.Value = match.After;
        if (matches.Any(match => !JobFindReplace.IsCurrent(match, true))) throw new Exception("Undo validation failed.");
        foreach (var match in matches) match.Field.Value = match.Before;
        if (!XNode.DeepEquals(edited, original)) throw new Exception("Undo did not restore the definition.");
        var regex = JobFindReplace.Search([edited], categories, @"(?i)C:\\(bins)", @"D:\$1", true, false);
        if (regex.Length != 4 || regex.Any(match => !match.After.Contains(@"D:\bins"))) throw new Exception("Regex replacement groups were not expanded.");
        try
        {
            JobFindReplace.Validate(JobFindReplace.Search([edited], categories, "Fixture", "", false, true));
            throw new Exception("Empty job name was accepted.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS: Find and Replace scopes, literal/regex replacement, non-mutating preview, protected fields, validation and undo.");
    }

    private static async Task VerifyTarContainerAsync()
    {
        if (!OperatingSystem.IsWindows() || SevenZipTool.FindExecutable() is not { } tool)
        {
            Console.WriteLine("SKIP: 7-Zip not available for nested TAR test.");
            return;
        }
        var directory = Directory.CreateTempSubdirectory("ketarin-tar-test-").FullName;
        try
        {
            // On newer 7-Zip releases even a completely ordinary TAR member
            // has empty Symbolic Link and Hard Link properties in its listing.
            var regular = Path.Combine(directory, "regular.tar");
            using (var writer = new System.Formats.Tar.TarWriter(File.Create(regular), System.Formats.Tar.TarEntryFormat.Ustar))
                writer.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "SvtAv1EncApp.exe")
                    { DataStream = new MemoryStream([1, 2, 3]) });
            var regularOutput = Path.Combine(directory, "regular");
            await ArchiveSetup.ExtractAsync(regular, regularOutput, "SvtAv1EncApp.exe", "", true, true, false,
                new XElement("ApplicationJob"), default, _ => { });
            if (!File.ReadAllBytes(Path.Combine(regularOutput, "SvtAv1EncApp.exe")).SequenceEqual(new byte[] { 1, 2, 3 }))
                throw new Exception("Regular TAR extraction failed.");
            // A genuine hard link must still be rejected even when an include
            // filter would select only the regular executable.
            var hard = Path.Combine(directory, "hardlink.tar");
            using (var writer = new System.Formats.Tar.TarWriter(File.Create(hard), System.Formats.Tar.TarEntryFormat.Ustar))
            {
                writer.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "SvtAv1EncApp.exe")
                    { DataStream = new MemoryStream([1, 2, 3]) });
                writer.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.HardLink, "link.exe")
                    { LinkName = "SvtAv1EncApp.exe" });
            }
            var hardOutput = Path.Combine(directory, "hard");
            try
            {
                await ArchiveSetup.ExtractAsync(hard, hardOutput, "SvtAv1EncApp.exe", "", true, true, false,
                    new XElement("ApplicationJob"), default, _ => { });
                throw new Exception("Hard link unexpectedly accepted.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("symbolic or hard link")) { }
            if (Directory.Exists(hardOutput)) throw new Exception("Hard link rejection wrote to the destination.");
            Console.WriteLine("PASS: ordinary TAR entries with empty link fields extract; real hard links remain blocked.");

            var tar = Path.Combine(directory, "package.tar");
            var compressed = tar + ".xz";
            var output = Path.Combine(directory, "output");
            using (var writer = new System.Formats.Tar.TarWriter(File.Create(tar), System.Formats.Tar.TarEntryFormat.Ustar))
            {
                writer.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "payload.txt")
                    { DataStream = new MemoryStream([1, 2, 3]) });
                writer.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.SymbolicLink, "link.txt")
                    { LinkName = "payload.txt" });
            }
            var start = new System.Diagnostics.ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "a", "-txz", compressed, tar }) start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new Exception($"Could not create fixture: {await stdout} {await stderr}");
            await ArchiveSetup.ExtractAsync(compressed, output, "package.tar", "", true, true, false, new XElement("ApplicationJob"), default, _ => { });
            if (!File.ReadAllBytes(tar).SequenceEqual(File.ReadAllBytes(Path.Combine(output, "package.tar"))))
                throw new Exception("Explicit TAR extraction did not preserve the container.");
            try
            {
                await ArchiveSetup.ExtractAsync(compressed, Path.Combine(directory, "nested"), "*", "", true, true, false,
                    new XElement("ApplicationJob"), default, _ => { });
                throw new Exception("Nested TAR symlink unexpectedly extracted.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("symbolic or hard link")) { }
            Console.WriteLine("PASS: 7-Zip TAR.XZ extraction preserves requested TAR and still rejects links when unpacking it.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class ArtifactsFixture : HttpMessageHandler
    {
        internal Uri? Last;
        internal readonly List<Uri> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Last = request.RequestUri!;
            Requests.Add(Last);
            object Artifact(string name, long id, bool expired = false) => new { name, id, expired, created_at = $"2026-12-{id:00}T12:00:00Z", size_in_bytes = 100 };
            object result = Last.AbsolutePath.EndsWith("/runs") ? new { workflow_runs = new[] { new { id = 12 } } } :
                new { artifacts = new[] { Artifact("Vector-v2.1-3000-Release", 2), Artifact("Vector-v2.2-3120-Release", 3),
                    Artifact("Vector-v3-Release", 8, true), Artifact("PlayIntegrityFork-CI_#693", 5), Artifact("PlayIntegrityFork-CI_#694", 9, true),
                    Artifact("Vector/docs-Release", 10) } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result)), RequestMessage = request });
        }
    }
}
