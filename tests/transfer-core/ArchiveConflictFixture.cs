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
        }
        finally { root.Delete(true); }
    }
}
