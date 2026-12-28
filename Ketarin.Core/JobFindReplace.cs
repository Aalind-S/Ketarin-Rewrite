using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static class JobFindReplace
{
    internal static readonly string[] Categories = ["Setup instructions", "Before/after commands", "Variables", "Download URLs and paths", "Download sources", "Names and notes"];
    private static readonly string[] SetupFields = ["Description", "Archive", "Destination", "Include", "Exclude", "Source", "Target",
        "FileName", "Parameters", "ProcessName", "TaskName", "ServiceName", "Code", "RegistryFile", "RegistryKey", "ValueName",
        "ValueData", "ShortcutName", "WorkingDirectory", "IconPath", "IconIndex"];
    private static readonly string[] VariableFields = ["TextualContent", "Url", "Regex", "StartText", "EndText", "SelectorExpression",
        "JsonPathExpression", "SelectorAttribute"];

    internal sealed class MatchRow(XElement job, XElement field, string label, string after, int count) : INotifyPropertyChanged
    {
        internal XElement Job { get; } = job;
        internal XElement Field { get; } = field;
        internal XElement? OriginalParent { get; } = field.Parent;
        internal XName OriginalName { get; } = field.Name;
        public string JobName { get; } = (string?)job.Element("Name") ?? "(unnamed)";
        public string Label { get; } = label;
        public string Before { get; } = field.Value;
        public string After { get; } = after;
        public int Count { get; } = count;
        private bool apply = field.Value != after;
        public bool Apply
        {
            get => apply;
            set
            {
                if (apply == value) return;
                apply = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Apply)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    internal static MatchRow[] Search(IEnumerable<XElement> jobs, IReadOnlySet<string> categories,
        string find, string replacement, bool regex, bool matchCase)
    {
        if (string.IsNullOrEmpty(find)) throw new ArgumentException("Enter text to find.");
        var matcher = new Regex(regex ? find : Regex.Escape(find),
            RegexOptions.CultureInvariant | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromMilliseconds(250));
        var results = new List<MatchRow>();
        foreach (var job in jobs)
        foreach (var (field, label) in Fields(job, categories))
        {
            if (field.HasElements) continue;
            var count = 0;
            var before = field.Value;
            var limit = Math.Max(2 * 1024 * 1024, before.Length);
            long outputLength = 0;
            var cursor = 0;
            var after = matcher.Replace(before, match =>
            {
                count++;
                if (count > 100000) throw new InvalidDataException("Too many matches in a single field. Narrow the search.");
                var value = regex ? match.Result(replacement) : replacement;
                outputLength += match.Index - cursor + (long)value.Length;
                cursor = match.Index + match.Length;
                if (outputLength > limit)
                    throw new InvalidDataException("Replacement is too large. Narrow the search.");
                return value;
            });
            if (after.Length > limit)
                throw new InvalidDataException("Replacement is too large. Narrow the search.");
            if (count != 0) results.Add(new(job, field, label, after, count));
            if (results.Count > 10000) throw new InvalidDataException("More than 10,000 fields matched. Narrow the search.");
        }
        return results.ToArray();
    }

    private static IEnumerable<(XElement Field, string Label)> Fields(XElement job, IReadOnlySet<string> categories)
    {
        if (categories.Contains(Categories[0]))
        {
            var index = 0;
            foreach (var step in job.Element("SetupInstructions")?.Elements("SetupInstruction") ?? [])
            {
                index++;
                foreach (var field in step.Elements().Where(field => SetupFields.Contains(field.Name.LocalName) && !field.HasElements))
                    yield return (field, $"Setup {index}: {field.Name.LocalName}");
            }
        }
        if (categories.Contains(Categories[1]))
            foreach (var field in job.Elements().Where(field => field.Name.LocalName is "ExecutePreCommand" or "ExecuteCommand"))
                yield return (field, field.Name.LocalName == "ExecutePreCommand" ? "Before download" : "After download");
        if (categories.Contains(Categories[2]))
            foreach (var item in job.Element("Variables")?.Elements("item") ?? [])
            {
                var name = SharedVariables.Name(item) ?? "";
                // Never search explicit credential variables or cached values.
                if (Regex.IsMatch(name, @"password|passwd|secret|token|credential|api[_ -]?key|private[_ -]?key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    continue;
                foreach (var field in item.Element("value")?.Element("UrlVariable")?.Elements() ?? [])
                    if (VariableFields.Contains(field.Name.LocalName) && !field.HasElements)
                        yield return (field, $"Variable {name}: {field.Name.LocalName}");
            }
        if (categories.Contains(Categories[3]))
            foreach (var field in job.Elements().Where(field => field.Name.LocalName is "FixedDownloadUrl" or "TargetPath" or "HttpReferer" or "UserAgent" or "ChecksumUrl"))
                yield return (field, field.Name.LocalName);
        if (categories.Contains(Categories[4]))
            foreach (var source in job.Elements().Where(source => source.Name.LocalName is GitHubReleaseSource.Kind or GitHubAdditionalSources.Artifacts
                or GitHubAdditionalSources.Archive or GitHubAdditionalSources.RawFile or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo or SourceForgeSource.Kind))
                foreach (var field in source.Elements().Where(field => field.Name.LocalName is "Repository" or "Tag" or "Asset" or "Name"
                    or "Ref" or "Path" or "Project" or "Folder" or "Pattern" or "Fallback" or "Branch"))
                    yield return (field, $"{source.Name.LocalName}: {field.Name.LocalName}");
        if (categories.Contains(Categories[5]))
            foreach (var field in job.Elements().Where(field => field.Name.LocalName is "Name" or "Category" or "WebsiteUrl" or "UserNotes"))
                yield return (field, field.Name.LocalName);
    }

    internal static bool IsCurrent(MatchRow row, bool undo) =>
        !row.Field.HasElements && row.Field.Parent == row.OriginalParent && row.Field.Name == row.OriginalName
        && row.Field.Ancestors().Contains(row.Job) && row.Field.Value == (undo ? row.After : row.Before);

    internal static void Validate(IReadOnlyList<MatchRow> changes)
    {
        foreach (var group in changes.GroupBy(change => change.Job))
        {
            var job = group.Key;
            var draft = new XElement(job);
            // Pair original and draft elements once for the whole selection.
            var copies = job.Descendants().Zip(draft.Descendants())
                .ToDictionary(pair => pair.First, pair => pair.Second);
            var changedSources = new HashSet<XElement>();
            foreach (var change in group)
            {
                if (!IsCurrent(change, false)) throw new InvalidDataException("A job changed since the preview. Search again.");
                var field = copies[change.Field];
                field.Value = change.After;
                if (field.Parent == draft && (field.Name.LocalName == "Name" || field.Name.LocalName == "TargetPath"
                    && (bool?)draft.Element("CheckForUpdatesOnly") != true) && string.IsNullOrWhiteSpace(field.Value))
                    throw new InvalidDataException($"{change.JobName}: {change.Label} cannot be empty.");
                if (field.Name == "Regex" && !JobVariables.Placeholder.IsMatch(field.Value))
                    _ = new Regex(field.Value, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
                if (field.Parent?.Parent == draft && field.Parent.Name.LocalName == BackupFile.SourceType(draft))
                    changedSources.Add(field.Parent);
            }
            foreach (var source in changedSources) NativeSourceTemplates.Validate(source);
        }
    }
}
