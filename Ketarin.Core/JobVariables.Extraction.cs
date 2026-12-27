using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal sealed partial class JobVariables
{
    internal readonly record struct VariableExtraction(int Start, int Length, int Prefix = 0, int Suffix = 0);

    internal static bool TryRegexMatchIndex(string? value, out int index)
    {
        if (string.IsNullOrWhiteSpace(value)) { index = 1; return true; }
        switch (value.Trim().ToLowerInvariant())
        {
            case "h" or "highest": index = 0; return true;
            case "l" or "lowest": index = -1; return true;
        }
        if (DateMatch.TryMode(value, out var newest, out _))
        {
            index = newest ? -2 : -3;
            return true;
        }
        return int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out index) && index > 0;
    }

    internal async Task<VariableExtraction?> ExtractRegexAsync(string name, XElement variable, string page,
        CancellationToken cancellationToken, bool preview = false)
    {
        var pattern = await ExpandAsync((string?)variable.Element("Regex") ?? "", cancellationToken);
        if (pattern.Length == 0)
            throw new InvalidDataException($"Variable '{name}' has an empty regex.");

        var matchMode = (string?)variable.Element("RegexMatchIndex");
        if (!TryRegexMatchIndex(matchMode, out var matchIndex))
            throw new InvalidDataException($"Invalid regex match selector for variable '{name}'. Use a positive number, h/highest, l/lowest, n/newest, or o/oldest.");
        var dateMode = DateMatch.TryMode(matchMode, out var newest, out var dateFormat);

        var options = RegexOptions.Singleline | RegexOptions.IgnoreCase;
        if (bool.TryParse((string?)variable.Element("RegexRightToLeft"), out var rightToLeft) && rightToLeft)
            options |= RegexOptions.RightToLeft;

        Match match;
        var found = 0;
        try
        {
            var timer = Stopwatch.StartNew();
            match = Regex.Match(page, pattern, options, TimeSpan.FromSeconds(2));
            if (match.Success) found = 1;
            if (matchIndex <= 0 && match.Success)
            {
                Match? best = null;
                string? bestValue = null;
                DateTimeOffset? bestDate = null;
                var highest = matchIndex == 0;
                for (var candidate = match; candidate.Success; candidate = candidate.NextMatch())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (timer.Elapsed >= TimeSpan.FromSeconds(2)) throw new RegexMatchTimeoutException();
                    var value = (candidate.Groups.Cast<Group>().Skip(1).FirstOrDefault(group => group.Success) ?? candidate).Value.Trim();
                    if (dateMode)
                    {
                        DateTimeOffset parsed;
                        try { parsed = DateMatch.Parse(value, dateFormat); }
                        catch (InvalidDataException ex)
                        {
                            throw new InvalidDataException($"Regex for variable '{name}' must capture a comparable date: {ex.Message}", ex);
                        }
                        if (bestDate is null || (newest ? parsed > bestDate.Value : parsed < bestDate.Value))
                        {
                            best = candidate;
                            bestDate = parsed;
                        }
                        continue;
                    }
                    // Do not order unrelated strings lexically or confuse architecture with version.
                    if (!Regex.IsMatch(value, @"\A[vV]?[0-9]+(?:\.[0-9]+)*\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)))
                        throw new InvalidDataException($"Regex for variable '{name}' must capture only a numeric version when using highest or lowest.");
                    if (bestValue is null || (highest
                        ? NumericVersion.Compare(value, bestValue) > 0
                        : NumericVersion.Compare(value, bestValue) < 0))
                    {
                        best = candidate;
                        bestValue = value;
                    }
                }
                match = best ?? match;
            }
            while (match.Success && found < matchIndex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (timer.Elapsed >= TimeSpan.FromSeconds(2))
                    throw new RegexMatchTimeoutException();
                match = match.NextMatch();
                if (match.Success) found++;
            }
        }
        catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
        {
            throw new InvalidDataException($"Regex for variable '{name}' is invalid or timed out.", error);
        }

        if (!match.Success)
        {
            if (matchIndex > 1)
                throw new InvalidDataException($"Regex for variable '{name}' requested match {matchIndex}, but found only {found}.");
            writeLog($"Regex for variable '{name}' did not match the response.");
            return null;
        }

        var selected = preview && matchIndex > 0 && match.Groups.Count > 1 ? match.Groups[1]
            : match.Groups.Cast<Group>().Skip(1).FirstOrDefault(group => group.Success) ?? match;
        if (!selected.Success)
            return new(match.Index + match.Length, 0, match.Length);
        return new(selected.Index, selected.Length,
            Math.Max(0, selected.Index - match.Index),
            Math.Max(0, match.Index + match.Length - selected.Index - selected.Length));
    }

    internal static VariableExtraction? TryExtractBetween(XElement variable, string page)
    {
        var start = (string?)variable.Element("StartText");
        var end = (string?)variable.Element("EndText");
        if (string.IsNullOrEmpty(start) || string.IsNullOrEmpty(end))
            return new(0, page.Length);

        var startIndex = page.IndexOf(start, StringComparison.Ordinal);
        if (startIndex >= 0)
        {
            startIndex += start.Length;
            var endIndex = page.IndexOf(end, startIndex, StringComparison.Ordinal);
            if (endIndex >= 0)
                return new(startIndex, endIndex - startIndex, start.Length, end.Length);
        }

        return null;
    }
}
