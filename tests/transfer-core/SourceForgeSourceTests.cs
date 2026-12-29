#nullable enable
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

internal static class SourceForgeSourceTests
{
    // Reduced fixture based on the live ergdev RSS response: its actual UT dates,
    // names, nested folder links and media namespace, with representative checksums.
    private const string Feed = """
        <rss xmlns:media="http://video.search.yahoo.com/mrss/" version="2.0">
          <channel>
            <item>
              <link>https://sourceforge.net/projects/ergdev/files/kernel-raphael-6.12/2026-12-24/RaphGhost-6.12.123-NoRoot-geaa29e62dc63-20261224-1937.zip.md5/download</link>
              <pubDate>Thu, 24 Dec 2026 15:19:21 UT</pubDate>
              <media:content filesize="33"><media:hash algo="md5">916140ccd8d0c75de72bb83833d19f92</media:hash></media:content>
            </item>
            <item>
              <link>https://sourceforge.net/projects/ergdev/files/kernel-raphael-6.12/2026-12-24/RaphGhost-6.12.123-NoRoot-geaa29e62dc63-20261224-1937.zip/download</link>
              <pubDate>Thu, 24 Dec 2026 15:19:20 UT</pubDate>
              <media:content filesize="28523294"><media:hash algo="md5">0123456789abcdef0123456789abcdef</media:hash></media:content>
            </item>
            <item>
              <link>https://sourceforge.net/projects/ergdev/files/kernel-raphael-6.12/2026-12-23/RaphGhost-6.12.123-NoRoot-g4eef292ee94a-20261223-0924.zip/download</link>
              <pubDate>Wed, 23 Dec 2026 03:55:12 UT</pubDate>
              <media:content filesize="24777692"/>
            </item>
            <item>
              <link>https://sourceforge.net/projects/ergdev/files/kernel-raphael-6.12/2026-12-24/RaphGhost-6.12.123-KSUN-v3.4.2-SUSFS-geaa29e62dc63-20261224-1932.zip/download</link>
              <pubDate>Thu, 24 Dec 2026 15:19:07 UT</pubDate>
              <media:content filesize="30466116"/>
            </item>
            <item>
              <link>https://sourceforge.net/projects/ergdev/files/unrelated/file.zip/download</link>
              <pubDate>Fri, 25 Dec 2026 15:19:20 UT</pubDate>
            </item>
          </channel>
        </rss>
        """;

    internal static async Task Run()
    {
        await SourceForgeMirrorSpeedTests.Run();
        var feed = SourceForgeSource.FeedUri("ergdev", "kernel-raphael-6.12");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Feed));
        var assets = SourceForgeSource.Read(stream, feed);
        const string expected = "RaphGhost-6.12.123-NoRoot-geaa29e62dc63-20261224-1937.zip";
        var asset = SourceForgeSource.Pick(assets, "RaphGhost-*-NoRoot-*.zip");
        const string crDroid = "crDroidAndroid-16.0-20261224-raphael-v12.3.zip";
        const string crPattern = "crDroidAndroid-*-*-raphael-v*.zip";
        const string dotted = "tool.nightly.v2.3.4-x64-20261224.zip";
        if (VersionSuggestion.SourceForgeVersionFromFilename(dotted) != "2.3.4"
            || VersionSuggestion.SourceForgePattern(dotted) != "tool.nightly.v*-x64-*.zip"
            || VersionSuggestion.SourceForgePattern("tool.v2.3.4-nightly-20261224-x64.zip") != "tool.v*-nightly-*-x64.zip")
            throw new Exception("A dot-separated version label lost precedence over the build date.");
        if (VersionSuggestion.SourceForgePattern(crDroid) != crPattern
            || VersionSuggestion.SourceForgeVersionFromFilename(crDroid) != "12.3"
            || VersionSuggestion.SourceForgePattern("tool-v2.3.4-x86_64.zip") != "tool-v*-x86_64.zip"
            || VersionSuggestion.SourceForgeVersionFromFilename("tool-2.3-4.5.zip") is not null
            || VersionSuggestion.SourceForgeVersionFromFilename("tool-2026.12.24-x64.zip") != "2026.12.24"
            || VersionSuggestion.SourceForgeVersionFromFilename("NikGapps-Addon-17-GoogleClock-20261119-signed.zip") != "20261119"
            || VersionSuggestion.SourceForgeVersionFromFilename("tool-20260231-x64.zip") is not null
            || VersionSuggestion.SourceForgePattern("tool-{version:replace:1.0:2.0}-x64.zip") != "tool-{version:replace:1.0:2.0}-x64.zip"
            || VersionSuggestion.SourceForgePattern(crPattern) != crPattern)
            throw new Exception("SourceForge filename version/pattern inference failed.");
        var newerCrDroid = asset with { Name = "crDroidAndroid-16.0-20261225-raphael-v12.3.zip", Published = asset.Published.AddDays(1) };
        if (SourceForgeSource.Pick([asset with { Name = crDroid }, newerCrDroid], crPattern) != newerCrDroid)
            throw new Exception("SourceForge did not select the latest build across multiple wildcards.");
        if (assets.Count != 4 || asset.Name != expected || asset.Size != 28523294
            || asset.Published != new DateTimeOffset(2026, 12, 24, 15, 19, 20, TimeSpan.Zero)
            || asset.Checksum?.Algorithm != HashAlgorithmName.MD5
            || asset.Url.AbsoluteUri != $"https://downloads.sourceforge.net/project/ergdev/kernel-raphael-6.12/2026-12-24/{expected}")
            throw new Exception("SourceForge real RSS date, nested selection, checksum, size or mirror URL failed.");
        using var handler = new FeedHandler();
        using var client = new HttpClient(handler);
        var job = new XElement("ApplicationJob", new XElement("Name", "RaphGhost"),
            new XElement("SourceType", SourceForgeSource.Kind),
            new XElement("TargetPath", Path.GetTempPath()),
            new XElement(SourceForgeSource.Kind, new XElement("Project", "ergdev"),
                new XElement("Folder", "kernel-raphael-6.12"), new XElement("Pattern", "RaphGhost-*-NoRoot-*.zip"), new XElement("Fallback", "{url}")));
        var audit = new List<string>();
        job.Add(new XElement("Fallback", "{url}"), new XElement("OlderSource", new XElement("Fallback", "{url}")));
        BackupAudit.Run([job], audit.Add);
        if (audit.Count(line => line.Contains("Fallback references undefined variable 'url'")) != 3)
            throw new Exception("Audit did not flag undefined url in every saved SourceForge fallback.");
        var source = job.Element(SourceForgeSource.Kind)!;
        source.SetElementValue("Fallback", "{url}/{missingVersion}/{url2}");
        audit.Clear();
        BackupAudit.Run([job], audit.Add);
        if (!audit.Any(line => line.Contains("Fallback references undefined variable 'url'"))
            || !audit.Any(line => line.Contains("Fallback references undefined variable 'missingVersion'"))
            || !audit.Any(line => line.Contains("Fallback references undefined variable 'url2'")))
            throw new Exception("SourceForge fallback audit missed a missing variable.");
        source.SetElementValue("Fallback", "{url}");
        var fixedJob = new XElement("ApplicationJob", new XElement("Name", "Fixed fixture"), new XElement("SourceType", "FixedUrl"), new XElement("FixedDownloadUrl", "{url}"));
        audit.Clear();
        BackupAudit.Run([fixedJob], audit.Add);
        if (!audit.Any(line => line.Contains("FixedDownloadUrl references undefined variable 'url'")))
            throw new Exception("Audit stopped reporting undefined variables in actual fixed download URLs.");
        var vars = new JobVariables(client, job);
        var url = await vars.ResolveDownloadAsync(default);
        var native = vars.ConfiguredMetadata();
        if (url != asset.Url || native?.FileName != expected || native?.Size != asset.Size || native?.SourceChecksum != asset.Checksum
            || native?.SourceVersion != "6.12.123" || await vars.ResolveValueAsync("version", default) != "6.12.123")
            throw new Exception("SourceForge metadata did not survive source resolution.");
        job.SetElementValue("VariableChangeIndicator", "version");
        if (await ChangeIndicator.ResolveAsync(job, vars, default) is not null)
            throw new Exception("Inferred SourceForge version replaced file-based change detection.");
        static XElement Variable(string name, string value) => new("item", new XElement("key", new XElement("string", name)),
            new XElement("value", new XElement("UrlVariable", new XElement("VariableType", "Textual"), new XElement("TextualContent", value))));
        var template = job.Element(SourceForgeSource.Kind)!;
        template.SetElementValue("Project", "{project}");
        template.SetElementValue("Folder", "kernel-{device}-6.12");
        template.SetElementValue("Pattern", "RaphGhost-*-{variant}-*.zip");
        job.Add(new XElement("Variables", Variable("device", "raphael"), Variable("variant", "NoRoot")));
        var workspace = new XDocument(new XElement("Jobs", job, new XElement("ProfileVariables", Variable("project", "ergdev"))));
        var original = new XElement(template);
        NativeSourceTemplates.Validate(template);
        var templateVariables = new JobVariables(client, job);
        if (await templateVariables.ResolveDownloadAsync(default) != asset.Url || !XNode.DeepEquals(template, original))
            throw new Exception("SourceForge project, folder or pattern templates failed to resolve without changing the saved source.");
        job.Element("Variables")!.Add(Variable("version", "custom-version"));
        var customVersion = new JobVariables(client, job);
        await customVersion.ResolveDownloadAsync(default);
        if (await customVersion.ResolveValueAsync("version", default) != "custom-version"
            || (await ChangeIndicator.ResolveAsync(job, customVersion, default))?.Value != "custom-version")
            throw new Exception("SourceForge filename inference overrode the user's version variable.");
        var preview = await new JobVariables(client, job).ResolveNativeSourceAsync(template, default, selectionOnly: true);
        if ((string?)preview.Element("Project") != "ergdev" || (string?)preview.Element("Folder") != "kernel-raphael-6.12"
            || (string?)preview.Element("Pattern") != "RaphGhost-*-{variant}-*.zip")
            throw new Exception("SourceForge picker resolution did not preserve the draft pattern.");
        WorkspaceDefaults.SetCustomized(workspace.Root!, true);
        WorkspaceDefaults.Attach(workspace, new XElement("WorkspaceSettings", new XElement("DownloadSettings",
            new XElement(SourceForgeSource.MirrorSettings, new XAttribute("preferred", true), new XElement("Mirror", "netix"), new XElement("Mirror", "master")))));
        if (!MirrorSources.Templates(job).SequenceEqual(new[] { "netix", "master", "" })
            || !SourceForgeSource.ParseMirrorNames("NETIX\nmaster.dl.sourceforge.net; netix").SequenceEqual(new[] { "netix", "master" }))
            throw new Exception("Global SourceForge mirror order not inherited by customized profile.");
        var mirrored = new JobVariables(client, job);
        if ((await mirrored.ResolveDownloadAsync(default, 0)).Query != "?use_mirror=netix"
            || (await mirrored.ResolveDownloadAsync(default, 1)).Query != "?use_mirror=master"
            || await mirrored.ResolveDownloadAsync(default, 2) != asset.Url
            || mirrored.ConfiguredMetadata()?.SourceChecksum != asset.Checksum)
            throw new Exception("SourceForge mirror selection did not preserve package metadata.");
        var probe = await RemoteFileProbe.ResolveConfiguredPackageAsync(client, job, vars, url, null, default, null, 0);
        using var response = probe.Response;
        var output = await TargetPathPreview.ResolveResponseOutputAsync(job, vars, probe.Url, response, default);
        if (Path.GetFileName(output) != expected || RemoteFileProbe.GetFileSize(response) != asset.Size || handler.Requests != 1)
            throw new Exception("SourceForge package planning used a landing page, wrong name/size, or unnecessary HTTP request.");
        job.SetElementValue("HashType", "Sha256");
        var explicitChecksum = new JobVariables(client, job);
        await explicitChecksum.ResolveDownloadAsync(default);
        if (explicitChecksum.ConfiguredMetadata()?.SourceChecksum is not null || explicitChecksum.SourceChecksum is not null)
            throw new Exception("SourceForge feed MD5 overrode an explicitly configured checksum.");
        Console.WriteLine("PASS: real SourceForge RSS date/namespace, newest nested file, mirror URL, checksum priority, size and planned filename.");
    }
    private sealed class FeedHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (request.RequestUri?.AbsolutePath != "/projects/ergdev/rss")
                throw new Exception("Unexpected SourceForge request: " + request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed) });
        }
    }
}
