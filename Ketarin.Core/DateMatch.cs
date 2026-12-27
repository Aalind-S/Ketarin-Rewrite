using System.Globalization;
using System.Text.RegularExpressions;

// The regex must capture one complete date. Use a deterministic culture and
// offset, and never guess the order of an ambiguous numeric day/month.
internal static class DateMatch
{
    private const DateTimeStyles Styles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] CompactFormats =
        ["yyyyMMdd", "yyyyMMddHHmm", "yyyyMMddHHmmss", "yyyyMMdd_HHmm", "yyyyMMdd_HHmmss", "yyyyMMdd-HHmmss"];
    private static readonly Regex YearFirst = new(@"\A\d{4}[-/.]\d{1,2}[-/.]\d{1,2}(?:\z|[ Tt])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex NumericDate = new(@"\A(\d{1,2})[-/.](\d{1,2})[-/.](\d{4})(?:\z|[ Tt])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex NamedMonth = new(@"\b(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex FullYear = new(@"\b\d{4}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool TryMode(string? value, out bool newest, out string? format)
    {
        newest = false;
        format = null;
        var parts = (value ?? "").Trim().Split(':', 2);
        switch (parts[0].Trim().ToLowerInvariant())
        {
            case "n" or "newest": newest = true; break;
            case "o" or "oldest": break;
            default: return false;
        }
        if (parts.Length == 1) return true;
        format = parts[1].Trim();
        // Complete dates only: do not default missing parts to the current day.
        return format.Length is > 0 and <= 128 &&
            (format.Equals("unix", StringComparison.OrdinalIgnoreCase)
             || format.Equals("unixms", StringComparison.OrdinalIgnoreCase)
             || format is "o" or "O" or "r" or "R" or "s" or "u" or "d" or "D" or "f" or "F" or "g" or "G"
             || format.Contains("yy", StringComparison.Ordinal) && format.Contains('M') && format.Contains('d'));
    }

    internal static DateTimeOffset Parse(string value, string? format)
    {
        value = value.Trim();
        if (format is not null)
        {
            if (format.Equals("unix", StringComparison.OrdinalIgnoreCase) || format.Equals("unixms", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(value, NumberStyles.AllowLeadingSign, Invariant, out var epoch))
                    try
                    {
                        return format.Equals("unix", StringComparison.OrdinalIgnoreCase)
                            ? DateTimeOffset.FromUnixTimeSeconds(epoch) : DateTimeOffset.FromUnixTimeMilliseconds(epoch);
                    }
                    catch (ArgumentOutOfRangeException) { }
                throw new InvalidDataException("The capture is not a valid Unix timestamp.");
            }
            try
            {
                if (DateTimeOffset.TryParseExact(value, format, Invariant, Styles, out var exact))
                    return exact;
            }
            catch (FormatException) { }
            throw new InvalidDataException($"The capture does not match the specified date format '{format}'.");
        }

        if (value.EndsWith(" UT", StringComparison.OrdinalIgnoreCase))
            value = value[..^3] + " +0000";
        else if (value.EndsWith(" UTC", StringComparison.OrdinalIgnoreCase))
            value = value[..^4] + " +0000";
        if (DateTimeOffset.TryParseExact(value, CompactFormats, Invariant, Styles, out var compact))
            return compact;
        if (YearFirst.IsMatch(value) && DateTimeOffset.TryParse(value, Invariant, Styles, out var iso))
            return iso;
        var numeric = NumericDate.Match(value);
        if (numeric.Success)
        {
            var first = int.Parse(numeric.Groups[1].Value, Invariant);
            var second = int.Parse(numeric.Groups[2].Value, Invariant);
            if (first is >= 1 and <= 12 && second is >= 1 and <= 12 && first != second)
                throw new InvalidDataException("The date is ambiguous (day/month order). Specify the format, such as n:dd/MM/yyyy or o:MM/dd/yyyy.");
            var month = first > 12 ? second : first;
            var day = first > 12 ? first : second;
            var year = numeric.Groups[3].Value;
            var tail = value[(numeric.Groups[3].Index + numeric.Groups[3].Length)..];
            var normalized = FormattableString.Invariant($"{year}-{month:00}-{day:00}{tail}");
            if (DateTimeOffset.TryParse(normalized, Invariant, Styles, out var ordered))
                return ordered;
        }
        var monthName = NamedMonth.Match(value);
        if (monthName.Success && FullYear.IsMatch(value))
        {
            var before = value[..monthName.Index];
            var after = value[(monthName.Index + monthName.Length)..];
            var hasDay = Regex.IsMatch(before, @"(?:\A|\D)\d{1,2}[-/., ]+\z") ||
                Regex.IsMatch(after, @"\A[-/., ]+\d{1,2}(?:\z|[-/., ])");
            if (hasDay && DateTimeOffset.TryParse(value, Invariant, Styles, out var named))
                return named;
        }
        throw new InvalidDataException("The capture is not a recognized complete date. Specify a date format, such as n:yyyy-MM-dd or n:unixms.");
    }
}
