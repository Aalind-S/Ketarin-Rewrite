using System.Xml.Linq;

internal static class VariableAuditTests
{
    internal static async Task Run()
    {
        static XElement Text(string key, string value) => new("item",
            new XElement("key", new XElement("string", key)),
            new XElement("value", new XElement("UrlVariable", new XElement("TextualContent", value))));
        var locals = new XElement("Variables", Text("build", "{channel:trim}"), Text("ignored", "{ignored}"));
        var job = new XElement("ApplicationJob", new XElement("Category", "Tools"),
            new XElement("FixedDownloadUrl", "https://example.invalid/{build}"), locals);
        var category = Text("channel", "{build}");
        var document = new XDocument(new XElement("Jobs", job,
            new XElement("ProfileVariables", Text("channel", "stable")),
            new XElement("CategoryVariables", new XElement("Category", new XAttribute("Name", "tools"), category))));
        var before = new XDocument(document);
        var cycle = VariableAudit.Inspect(job).Single();
        if (cycle.Job != job || cycle.Severity != AuditSeverity.Error || !cycle.Field.Contains("channel") ||
            !cycle.Reason.Contains("build → channel → build") || string.IsNullOrEmpty(cycle.Suggestion))
            throw new Exception("Missing cross-scope cycle.");
        var log = new List<string>();
        BackupAudit.Run([job], log.Add);
        if (!log.Any(line => line.Contains("Circular variable reference")) || !XNode.DeepEquals(before, document))
            throw new Exception("Workspace audit must report cycles without editing jobs.");
        using var client = new HttpClient();
        try
        {
            await new JobVariables(client, job).ExpandAsync("{build}", default);
            throw new Exception("Expected runtime cycle.");
        }
        catch (InvalidDataException e) when (e.Message.Contains("Circular dependency")) { }

        category.Descendants("TextualContent").Single().Value = "{notInScope}";
        if (VariableAudit.Inspect(job).Single().Severity != AuditSeverity.Warning)
            throw new Exception("Missing inherited reference warning.");
        locals.Add(Text("channel", "direct"));
        if (VariableAudit.Inspect(job).Single().Severity != AuditSeverity.Info ||
            await new JobVariables(client, job).ExpandAsync("{build}", default) != "direct")
            throw new Exception("Job override should take precedence.");
        locals.Add(Text("channel", "ambiguous"));
        if (!VariableAudit.Inspect(job).Single().Reason.Contains("Multiple job variables"))
            throw new Exception("Duplicate job variable ignored.");
        locals.Elements().Skip(2).Remove();
        category.Remove();
        var build = locals.Descendants("UrlVariable").First();
        build.SetElementValue("TextualContent", "{channel:ifempty:build}");
        build.SetElementValue("CachedContent", "{build}");
        build.SetElementValue("Url", "{build}");
        build.SetElementValue("VariableType", "Textual");
        job.SetElementValue("ExecuteCommand", "if condition echo {ignored}");
        if (VariableAudit.Inspect(job).Any() ||
            await new JobVariables(client, job).ExpandAsync("{build}", default) != "stable")
            throw new Exception("Inactive fields or conditional fallback were followed.");
        build.SetElementValue("VariableType", "RegularExpression");
        if (!VariableAudit.Inspect(job).Single().Field.EndsWith("/ Url"))
            throw new Exception("Missing dynamic extraction URL cycle.");
        job.SetElementValue("SourceType", "GitHubRelease");
        if (VariableAudit.Inspect(job).Any()) throw new Exception("Inactive download URL traversed.");
        Console.WriteLine("Variable audit checks passed.");
    }
}
