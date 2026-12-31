using System.Xml.Linq;

internal static class SharedMergeFixture
{
    private static void CheckHookScopes(string folder)
    {
        XElement Item(string text) => new("item", new XElement("key", new XElement("string", "channel")),
            new XElement("value", new XElement("UrlVariable", new XElement("VariableType", "Textual"),
                new XElement("TextualContent", text))));
        XElement Globals(string text) => new("GlobalVariables", Item(text));
        foreach (var scope in new[] { "profile", "category", "legacy" })
        foreach (var powershell in new[] { false, true })
        {
            SharedVariables.Save(Globals("shared"));
            var document = new XDocument(new XElement("Jobs",
                new XElement("ApplicationJob", new XElement("Category", "TOOLS"))));
            var root = document.Root!;
            var job = root.Element("ApplicationJob")!;
            SharedVariables.Attach(document, SharedVariables.Read());
            if (scope == "legacy")
            {
                WorkspaceDefaults.SetCustomized(root, true);
                root.Add(Globals("legacy"));
            }
            else
            {
                SharedVariables.SaveProfile(root, Globals("profile"));
                if (scope == "category") SharedVariables.SaveCategory(root, "tools", Globals("category"));
            }

            // Two hooks capture the same override. One removes it before the second saves.
            var snapshot = SharedVariables.HookSnapshot(job, false);
            if (snapshot.Descendants("TextualContent").Single().Value != scope)
                throw new Exception("Wrong initial hook scope.");
            snapshot.Save(Path.Combine(folder, "job.xml"));
            var result = Path.Combine(folder, powershell ? "powershell-globals.xml" : "result.xml.globals");
            void Apply()
            {
                if (powershell) PowerShellHookContext.ApplySavedChanges(folder, job, _ => { }, false);
                else InlineCSharp.ApplySavedJob(folder, job, _ => { }, false);
            }
            new XElement("GlobalVariables").Save(result);
            Apply();
            foreach (var stale in new[] { Globals("private-edit"), new XElement("GlobalVariables") })
            {
                stale.Save(result);
                try { Apply(); throw new Exception("A stale hook scope was silently accepted."); }
                catch (IOException e) when (e.Message.Contains("scope")) { }
            }

            string Column(XElement row) => JobVariables.Cached(row).ExpandAsync("{channel}", default).GetAwaiter().GetResult();
            var other = new XDocument(new XElement("Jobs", new XElement("ApplicationJob")));
            SharedVariables.Attach(other, SharedVariables.Read());
            if (Column(other.Root!.Element("ApplicationJob")!) != "shared"
                || Column(job) != (scope == "category" ? "profile" : "shared"))
                throw new Exception($"Stale {scope} save changed a fallback (PowerShell={powershell}).");

            // A hook that only changed another name can still save that change.
            var unrelated = Globals(scope);
            var added = Item("new");
            added.Element("key")!.Element("string")!.Value = "extra";
            unrelated.Add(added);
            unrelated.Save(result);
            Apply();
            if (SharedVariables.Read().Elements("item").Count() != 2)
                throw new Exception("An unrelated shared change was lost.");
        }
        Console.WriteLine("PASS: overlapping hook saves preserve shared and profile fallbacks.");
    }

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
            CheckHookScopes(folder.FullName);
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
