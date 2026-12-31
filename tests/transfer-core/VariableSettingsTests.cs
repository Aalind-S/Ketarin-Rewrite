using System.Xml.Linq;

internal static class VariableSettingsTests
{
    private static XElement Globals(string value) => new("GlobalVariables",
        new XElement("item", new XElement("key", new XElement("string", "channel")),
            new XElement("value", new XElement("UrlVariable", new XElement("VariableType", "Textual"),
                new XElement("TextualContent", value)))));

    private static XDocument Profile() => new(new XElement("Jobs", new XElement("ApplicationJob")));

    private static string Channel(XDocument workspace) =>
        JobVariables.Cached(workspace.Root!.Element("ApplicationJob")!).ExpandAsync("{channel}", default).GetAwaiter().GetResult();

    internal static void Run(string folder)
    {
        var settings = Path.Combine(folder, "settings.xml");
        var path = Path.Combine(folder, "profile.xml");
        File.WriteAllText(settings, """
            <Ketarin><GlobalVariables><Variable Name="channel" Content="stable"/></GlobalVariables></Ketarin>
            """);
        var workspace = Profile();
        WorkspaceSettingsFile.Import(workspace, settings);
        WorkspaceDefaults.SetCustomized(workspace.Root!, true); // Desktop profile import
        if (Channel(workspace) != "stable") throw new Exception("Legacy shared variable was not imported.");
        BackupFile.Save(workspace, path);
        SharedVariables.Save(Globals("nightly"));
        if (Channel(BackupFile.Open(path)) != "nightly")
            throw new Exception("Legacy import pinned a shared variable to the profile.");

        var customized = Profile();
        WorkspaceDefaults.SetCustomized(customized.Root!, true);
        customized.Root!.Add(Globals("private"));
        WorkspaceSettingsFile.Import(customized, settings);
        if (Channel(customized) != "private" || SharedVariables.Read().Descendants("TextualContent").Single().Value != "stable")
            throw new Exception("Importing shared settings replaced a private override.");
        Console.WriteLine("PASS: legacy shared settings follow later edits without overwriting private overrides.");

        // Portable settings deliberately omit machine-local override flags. A legacy
        // profile's explicit globals must still win on a per-setting destination.
        var before = new XDocument(customized);
        WorkspaceSettingsFile.Export(customized, settings, SharedVariables.Read());
        if (!XNode.DeepEquals(before, customized)) throw new Exception("Export changed the source profile.");
        var destination = Profile();
        WorkspaceDefaults.SetIndividualOverrides(destination.Root!);
        WorkspaceSettingsFile.Import(destination, settings);
        BackupFile.Save(destination, path);
        var reopened = BackupFile.Open(path);
        if (Channel(reopened) != "private")
            throw new Exception("Portable export lost legacy profile precedence.");
        if (SharedVariables.ReadProfile(reopened.Root!).Descendants("TextualContent").Single().Value != "private"
            || SharedVariables.Read().Descendants("TextualContent").Single().Value != "stable")
            throw new Exception("Legacy profile variable moved into the shared store.");

        var inherited = Profile();
        WorkspaceDefaults.SetCustomized(inherited.Root!, false);
        inherited.Root!.Add(Globals("fallback"));
        WorkspaceSettingsFile.Export(inherited, settings, SharedVariables.Read());
        if (XDocument.Load(settings).Root!.Element("ProfileVariables") is not null)
            throw new Exception("Inherited fallback was promoted to a profile override.");
        Console.WriteLine("PASS: portable settings keep explicit legacy variables scoped to the profile.");
    }
}
