using System.Xml.Linq;

internal static class BrowserStagingFixture
{
    internal static async Task Run()
    {
        var previous = DirectDownload.BrowserDownload;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var scenario in new[] { "cancel", "occupied", "partial", "late", "edited", "normal" })
            {
                var output = Path.Combine(folder.FullName, scenario + ".bin");
                if (scenario != "late") await File.WriteAllTextAsync(output, "saved");
                var job = new XElement("ApplicationJob", new XElement("Name", "Browser staging"),
                    new XElement("FixedDownloadUrl", "https://example.invalid/package.bin"), new XElement("UseWebView2", true));
                using var stop = new CancellationTokenSource();
                var stage = "";
                bool other = scenario is "cancel" or "occupied";
                DirectDownload.BrowserDownload = async (_, path, token, _, reserve) =>
                {
                    stage = path;
                    if (other) await File.WriteAllTextAsync(path, "other");
                    if (scenario != "cancel") reserve();
                    if (!other) await File.WriteAllTextAsync(path, "download");
                    if (scenario is "cancel" or "partial") stop.Cancel();
                    token.ThrowIfCancellationRequested();
                    if (scenario == "late") await File.WriteAllTextAsync(output, "other writer");
                    if (scenario == "edited") await File.WriteAllTextAsync(output, "edits");
                    return (null, null);
                };
                try
                {
                    var result = await DirectDownload.RunAsync(job, output, false, stop.Token, force: true);
                    if (scenario != "normal" || result != DownloadResult.Updated)
                        throw new Exception("Unexpected transfer result: " + scenario);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (IOException) when (scenario is "occupied" or "late" or "edited") { }
                if (stage == "" || File.Exists(stage) != other || other && await File.ReadAllTextAsync(stage) != "other")
                    throw new Exception("Incorrect staging cleanup: " + scenario);
                var expected = scenario switch { "late" => "other writer", "edited" => "edits", "normal" => "download", _ => "saved" };
                if (await File.ReadAllTextAsync(output) != expected)
                    throw new Exception("Destination changed: " + scenario);
            }
        }
        finally
        {
            DirectDownload.BrowserDownload = previous;
            folder.Delete(true);
        }
    }
}
