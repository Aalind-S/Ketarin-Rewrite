using System.Xml.Linq;
using System.Text.RegularExpressions;

// Native source definitions are preserved as templates. Validation uses harmless
// stand-ins; real values are expanded only for an actual lookup or picker request.
internal static class NativeSourceTemplates
{
    internal static string[] Fields(string kind) => kind switch
    {
        GitHubReleaseSource.Kind or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo => ["Repository", "Tag", "Asset"],
        GitHubAdditionalSources.RawFile => ["Repository", "Ref", "Path"],
        GitHubAdditionalSources.Archive => ["Repository", "Ref"],
        GitHubAdditionalSources.Artifacts => ["Repository", "Name", "Branch"],
        SourceForgeSource.Kind => ["Project", "Folder", "Pattern"],
        DotNetReleaseSource.Kind => ["Channel"],
        _ => []
    };

    internal static string Sample(string kind, string field, string value)
    {
        if (field == "Repository")
            return JobVariables.Placeholder.Replace(value, match => match.Index == 0
                ? (kind is ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo ? "https://example.invalid/owner/repo" : "https://github.com/owner/repo")
                : "variable");
        if (field == "Channel")
            return JobVariables.Placeholder.Replace(value, match => match.Length == value.Length ? "8.0" : "8");
        if (field == "Project" && JobVariables.Placeholder.Match(value) is { Success: true, Index: 0 } prefix
            && prefix.Length < value.Length && value[prefix.Length] == '/')
            return "https://sourceforge.net/projects/variable" + JobVariables.Placeholder.Replace(value[prefix.Length..], "variable");
        return JobVariables.Placeholder.Replace(value, "variable");
    }

    internal static XElement SampleSource(XElement source)
    {
        var kind = source.Name.LocalName;
        var result = new XElement(source);
        if (kind == GitHubAdditionalSources.Artifacts)
        {
            var selection = GitHubAdditionalSources.ReadArtifactSelection(source, requireName: false, template: true);
            var repository = Sample(kind, "Repository", selection.Repository);
            var filters = selection.RunFilters.ToDictionary(pair => pair.Key, pair => Sample(kind, pair.Key, pair.Value));
            var workflow = selection.Workflow is { } w ? Sample(kind, "Workflow", w) : null;
            result.SetElementValue("Repository", selection.FilterRuns
                ? GitHubAdditionalSources.ArtifactTemplateAddress(repository, workflow, filters) : repository);
            result.SetElementValue("Branch", selection.FilterRuns ? null : filters.GetValueOrDefault("branch"));
            result.SetElementValue("Name", Sample(kind, "Name", (string?)source.Element("Name") ?? ""));
            return result;
        }
        foreach (var field in Fields(kind))
            if (result.Element(field) is { } element) element.Value = Sample(kind, field, element.Value);
        return result;
    }

    internal static void Validate(XElement source, bool requireAsset = true)
    {
        var sample = SampleSource(source);
        var kind = sample.Name.LocalName;
        string Value(string name) => (string?)sample.Element(name) ?? "";
        var repo = Value("Repository"); var tag = Value("Tag");
        switch (kind)
        {
            case GitHubReleaseSource.Kind: _ = GitHubReleaseSource.SelectionUrl(repo, tag); break;
            case ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo: _ = ForgeReleaseSource.ApiUri(kind, repo, tag); break;
            case GitHubAdditionalSources.Artifacts: _ = GitHubAdditionalSources.ReadArtifactSelection(sample, requireAsset); break;
            case GitHubAdditionalSources.RawFile: _ = GitHubAdditionalSources.RepositoryFile(sample); break;
            case GitHubAdditionalSources.Archive: _ = GitHubAdditionalSources.ConfigureArchive(sample); break;
            case SourceForgeSource.Kind: _ = SourceForgeSource.FeedUri(Value("Project"), Value("Folder")); break;
            case DotNetReleaseSource.Kind:
                if (!Regex.IsMatch(Value("Channel"), @"\A[0-9]{1,2}\.0\z"))
                    throw new InvalidDataException("Enter a .NET major channel such as 8.0.");
                break;
        }
        if (requireAsset && kind is GitHubReleaseSource.Kind or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo or SourceForgeSource.Kind)
        {
            var pattern = Value(kind == SourceForgeSource.Kind ? "Pattern" : "Asset");
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 255)
                throw new InvalidDataException("Choose a filename or enter a filename pattern up to 255 characters.");
        }
    }
}
