using System.Text.RegularExpressions;

internal static class VersionSuggestion
{
    // SourceForge exposes filenames, not release tags. Prefer an explicitly
    // labelled version, and only infer an unlabelled dotted version when unique.
    private static readonly Regex SourceForgeVersion = new(
        @"(?:(?<![A-Za-z0-9])(?<prefix>[vV])|(?<![A-Za-z0-9.]))(?<number>(?<core>[0-9]+(?:\.[0-9]+)*)(?:[-.]?(?:alpha|beta|preview|pre|rc|dev|nightly)\.?[0-9]*)?)(?![A-Za-z0-9]|\.[0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex SourceForgeDate = new(
        @"(?<![A-Za-z0-9])20[0-9]{2}[-_.]?(?:0[1-9]|1[0-2])[-_.]?(?:0[1-9]|[12][0-9]|3[01])(?:[-_][0-9]{4}(?:[0-9]{2})?)?(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static IEnumerable<Match> SourceForgeVersions(string filename)
    {
        var dates = SourceForgeDate.Matches(filename).Cast<Match>().ToArray();
        return SourceForgeVersion.Matches(filename).Cast<Match>()
            .Where(match => (match.Groups["prefix"].Success || match.Groups["number"].Value.Contains('.'))
                && !dates.Any(date => match.Index < date.Index + date.Length && date.Index < match.Index + match.Length));
    }

    internal static string? SourceForgeVersionFromFilename(string filename)
    {
        var candidates = SourceForgeVersions(filename).ToArray();
        var labelled = candidates.Where(match => match.Groups["prefix"].Success).ToArray();
        var selected = labelled.Length > 0 ? labelled : candidates;
        if (selected.Length == 1) return selected[0].Groups["number"].Value;
        if (selected.Length != 0) return null;
        // Date-based builds (e.g. NikGapps-Addon-17-GoogleClock-20261119)
        // have no semantic version. Use the actual filename's single valid date,
        // not its Android/device number or the current time.
        var dates = SourceForgeDate.Matches(filename).Cast<Match>().Where(match =>
        {
            var digits = new string(match.Value.Where(char.IsAsciiDigit).Take(8).ToArray());
            return DateOnly.TryParseExact(digits, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _);
        }).ToArray();
        return dates.Length == 1 ? dates[0].Value : null;
    }

    internal static string SourceForgePattern(string filename)
    {
        // Keep existing patterns and variable/function expressions unchanged.
        if (filename.Contains('*') || JobVariables.Placeholder.IsMatch(filename)) return filename;
        var replacements = SourceForgeDate.Matches(filename).Cast<Match>()
            .Select(match => (Start: match.Index, Length: match.Length))
            // Newly recognized .v labels should keep any following channel suffix literal.
            .Concat(SourceForgeVersions(filename)
                .Select(match => match.Index > 0 && filename[match.Index - 1] == '.' ? match.Groups["core"] : match.Groups["number"])
                .Select(group => (Start: group.Index, Length: group.Length)))
            .OrderByDescending(span => span.Start).ToArray();
        foreach (var span in replacements)
            filename = filename.Remove(span.Start, span.Length).Insert(span.Start, "*");
        return filename;
    }
    // Keep identifying labels, architecture and flavor intact. Replace numeric versions
    // (including a numeric build suffix), CI numbers and compact build timestamps.
    internal static string ArtifactPattern(string name)
    {
        if (name.Contains('*')) return name;
        return Regex.Replace(name,
            @"(?<!\d)\d{8}[_-]\d{6}(?!\d)|(?<!\d)\d+(?:\.\d+)+(?:[-+]\d+)*(?!\d)|(?<=#)\d+",
            "*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    internal static string? FromPreviousFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var filename = Path.GetFileNameWithoutExtension(path);
        if (filename.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            filename = filename[..^4];
        var matches = Regex.Matches(filename, @"(?<![A-Za-z0-9.])[vV]?([0-9]+(?:\.[0-9]+)+)(?![A-Za-z0-9.]|[-_.]?(?:alpha|beta|rc|preview|nightly|dev)\b)", RegexOptions.IgnoreCase);
        return matches.Count == 1 ? matches[0].Groups[1].Value : null;
    }
}
