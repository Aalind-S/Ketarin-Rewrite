using System.Xml.Linq;

internal static class SharedMergeFixture
{
    internal static void Run()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "GlobalVariables.xml");
            Environment.SetEnvironmentVariable("KETARIN_SHARED_VARIABLES", path);
            if (SettingsStorage.Variables != path) throw new Exception("Expected an isolated variable store.");
            XElement Item(string key, string text) => new("item", new XElement("key", new XElement("string", key)),
                new XElement("value", new XElement("UrlVariable", new XElement("TextualContent", text))));
            new XElement("GlobalVariables", Item("channel", "original")).Save(path);
            var first = SharedVariables.Read();
            var second = SharedVariables.Read();
            var winner = new XElement("GlobalVariables", Item("channel", "stable"));
            SharedVariables.Merge(first, winner);
            SharedVariables.Merge(second, new XElement("GlobalVariables", second.Elements(), Item("folder", "tools")));
            var saved = File.ReadAllBytes(path);
            try
            {
                SharedVariables.Merge(second, new XElement("GlobalVariables", Item("channel", "nightly")));
                throw new Exception("A stale edit overwrote another profile's shared variable.");
            }
            catch (IOException error) when (error.Message.Contains("changed")) { }
            if (!saved.SequenceEqual(File.ReadAllBytes(path))
                || !SharedVariables.Read().Descendants("TextualContent").Select(x => x.Value).SequenceEqual(["stable", "tools"]))
                throw new Exception("A shared edit was lost.");

            // A legacy XML character reference can represent CR independently of LF.
            const string expected = "a\rb\r\nc\nd\tλ";
            var workspace = BackupFile.ReadXml("""
                <ApplicationJob><Variables><item><key><string>lines</string></key>
                <value><UrlVariable><VariableType>Textual</VariableType>
                <TextualContent>a&#13;b&#13;&#10;c&#10;d&#9;λ</TextualContent>
                </UrlVariable></value></item></Variables></ApplicationJob>
                """);
            string Expand(XDocument document) => JobVariables.Cached(document.Descendants("ApplicationJob").Single())
                .ExpandAsync("{lines}", default).GetAwaiter().GetResult();
            if (Expand(workspace) != expected) throw new Exception("Imported variable text changed.");
            var xmlPath = Path.Combine(folder.FullName, "jobs.xml");
            BackupFile.Create(workspace, xmlPath);
            if (Expand(BackupFile.Open(xmlPath)) != expected)
                throw new Exception("Saving and reopening XML changed variable line endings.");
            workspace.Declaration = new XDeclaration("1.0", "utf-16", null);
            BackupFile.Save(workspace, xmlPath);
            if (!File.ReadAllBytes(xmlPath).AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble)
                || Expand(BackupFile.Open(xmlPath)) != expected)
                throw new Exception("XML overwrite lost the declared encoding or variable value.");
            SharedVariables.Save(new XElement("GlobalVariables", Item("lines", expected)));
            if (SharedVariables.Read().Descendants("TextualContent").Single().Value != expected)
                throw new Exception("Shared variable line endings changed.");
        }
        finally { folder.Delete(true); }
    }
}
