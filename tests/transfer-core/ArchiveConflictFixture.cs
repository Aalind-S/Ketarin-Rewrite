using System.IO.Compression;
using System.Xml.Linq;

internal static class ArchiveConflictFixture
{
    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var archive = Path.Combine(root.FullName, "fixture.zip");
            var target = Path.Combine(root.FullName, "installed");
            Directory.CreateDirectory(Path.Combine(target, "plugins"));
            var existing = Path.Combine(target, "app.txt");
            File.WriteAllText(existing, "original");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
                foreach (var name in new[] { "app.txt", "plugins" })
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write("replacement");
                }
            try
            {
                await ArchiveSetup.ExtractAsync(archive, target, "*", "", false, true, true,
                    new XElement("ApplicationJob"), default, _ => { });
                throw new Exception("A file was accepted over an installed directory.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("existing directory"))
            {
                if (File.ReadAllText(existing) != "original" || !Directory.Exists(Path.Combine(target, "plugins"))
                    || !File.Exists(archive))
                    throw new Exception("A later directory conflict left a partial installation.", error);
            }

            // Cancel from the last progress event, before delete-after can remove the package.
            var job = XElement.Parse("""
                <ApplicationJob xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
                  <SetupInstructions><SetupInstruction xsi:type="ExtractArchiveInstruction">
                    <Destination>output</Destination><Include>app.txt</Include><DeleteArchive>true</DeleteArchive>
                  </SetupInstruction></SetupInstructions>
                </ApplicationJob>
                """);
            var plan = await SetupPlan.BuildAsync(job, archive, default, _ => { }, resolveAtExecution: true);
            using var stop = new CancellationTokenSource();
            try
            {
                await SetupPlan.ExecuteAsync(plan, stop.Token, message =>
                {
                    if (message.StartsWith("Extracted ", StringComparison.Ordinal)) stop.Cancel();
                });
                throw new Exception("Final extraction cancellation was ignored.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (!File.Exists(archive)) throw new Exception("Canceled extraction deleted the source archive.");
            await SetupPlan.ExecuteAsync(plan, default, _ => { });
            if (File.Exists(archive)) throw new Exception("Successful delete-after left the source archive.");
        }
        finally { root.Delete(true); }
    }
}
