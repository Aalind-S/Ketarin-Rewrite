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
            VariableSettingsTests.Run(folder.FullName);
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
        }
        finally { folder.Delete(true); }
    }
}
