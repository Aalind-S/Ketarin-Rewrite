using System.Text;
using System.Text.RegularExpressions;

internal static class RegexSuggestion
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    // Classify complete tokens before their individual numeric components. Apply
    // the same grammar to selections, URL paths and surrounding response text.
    private static readonly Regex Tokens = new(
        @"(?<date>\b\d{4}(?<separator>[-/.])\d{1,2}\k<separator>\d{1,2}(?!\d)(?:[T ]\d{1,2}:\d{2}(?::\d{2})?)?)|" +
        @"(?<stamp>(?<!\d)\d{8}[_-]\d{4}(?:\d{2})?(?!\d))|" +
        @"(?<compact>(?<!\d)(?:19|20)\d{6}(?!\d))|" +
        @"(?<version>(?<!\d)\d+(?:\.\d+)+(?:\+\d+)?)|" +
        @"(?<hash>(?<![A-Za-z0-9])[0-9A-Fa-f]{7,64}(?![A-Za-z0-9]))|" +
        @"(?<number>(?<![A-Za-z0-9_])\d+(?![A-Za-z0-9_]))",
        RegexOptions.CultureInvariant, Timeout);

    internal static string Create(string source, int start, int length)
    {
        if (start < 0 || length <= 0 || start > source.Length - length)
            throw new ArgumentOutOfRangeException(nameof(length), "Select some response text first.");

        var selected = source.Substring(start, length);
        var capture = Generalize(selected);
        var prefix = ContextBefore(source, start);
        var suffix = ContextAfter(source, start + length);
        var candidates = new[]
        {
            (prefix.Length == 0 ? "" : EscapeContext(prefix)) + $"({capture})",
            (prefix.Length == 0 ? "" : EscapeContext(prefix)) + $"({capture})" +
                (suffix.Length == 0 ? "" : EscapeContext(suffix)),
            $"({capture})" + (suffix.Length == 0 ? "" : EscapeContext(suffix)),
            $"({capture})",
        }.Distinct(StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            var match = new Regex(candidate, RegexOptions.CultureInvariant, Timeout).Match(source);
            if (match.Success && match.Groups.Count > 1
                    && match.Groups[1].Index == start && match.Groups[1].Length == length)
                return candidate;
        }
        return $"({Regex.Escape(selected)})";
    }

    private static string EscapeContext(string value) => GeneralizeTokens(value).Replace(@"\ ", " ", StringComparison.Ordinal);

    private static string GeneralizeTokens(string value, bool embeddedNumbers = false)
    {
        var result = new StringBuilder();
        var offset = 0;
        string EscapeLiteral(string text) => embeddedNumbers
            ? Regex.Replace(Regex.Escape(text), @"\d+", _ => @"\d+", RegexOptions.CultureInvariant, Timeout)
            : Regex.Escape(text);
        // A selected full URL has fixed routing/host but changing path/query.
        var pathStart = Regex.Match(value, @"\Ahttps?://[^/?#\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout).Length;
        foreach (Match match in Tokens.Matches(value, pathStart))
        {
            result.Append(EscapeLiteral(value[offset..match.Index]));
            if (match.Groups["date"].Success || match.Groups["stamp"].Success)
            {
                var position = 0;
                foreach (Match digits in Regex.Matches(match.Value, @"\d+", RegexOptions.CultureInvariant, Timeout))
                {
                    result.Append(Regex.Escape(match.Value[position..digits.Index]));
                    result.Append($@"\d{{{digits.Length}}}");
                    position = digits.Index + digits.Length;
                }
                result.Append(Regex.Escape(match.Value[position..]));
            }
            else if (match.Groups["compact"].Success)
                result.Append(@"\d{8}");
            else if (match.Groups["version"].Success)
            {
                result.Append(@"\d+(?:\.\d+)+");
                if (match.Value.Contains('+')) result.Append(@"\+\d+");
            }
            else if (match.Groups["hash"].Success && match.Value.Any(char.IsDigit) && match.Value.Any(char.IsLetter))
                result.Append($@"[0-9A-Fa-f]{{{match.Length}}}");
            else if (match.Groups["number"].Success || match.Value.All(char.IsDigit))
                result.Append(@"\d+");
            else result.Append(Regex.Escape(match.Value));
            offset = match.Index + match.Length;
        }
        result.Append(EscapeLiteral(value[offset..]));
        return result.ToString();
    }

    private static string Generalize(string value)
    {
        if (Regex.IsMatch(value, @"^\d{8}[_-]\d{6}$", RegexOptions.CultureInvariant, Timeout))
            return GeneralizeTokens(value);
        if (Regex.IsMatch(value, @"^\d{4}([-/.])\d{1,2}\1\d{1,2}(?:[ T]\d{1,2}:\d{2}(?::\d{2})?)?$",
                RegexOptions.CultureInvariant, Timeout))
        {
            return Regex.Replace(value, @"\d+", match => $@"\d{{{match.Length}}}", RegexOptions.CultureInvariant, Timeout);
        }

        if (value.Length >= 7 && value.Any(char.IsDigit) && value.Any(character => character is >= 'a' and <= 'f' or >= 'A' and <= 'F')
            && value.All(Uri.IsHexDigit))
            return $"[0-9A-Fa-f]{{{value.Length}}}";

        if (value.All(char.IsDigit))
            return @"\d+";

        // A dotted numeric version with optional numeric build metadata can change its component count.
        if (Regex.IsMatch(value, @"^\d+(?:\.\d+)+(?:\+\d+)?$", RegexOptions.CultureInvariant, Timeout))
            return @"\d+(?:\.\d+)+" + (value.Contains('+') ? @"\+\d+" : "");

        var version = Regex.IsMatch(value, @"^[vVrR]?\d+(?:[._-][0-9A-Za-z]+)+(?:[+._-][0-9A-Za-z]+)*$",
            RegexOptions.CultureInvariant, Timeout);
        var filename = Regex.IsMatch(value, @"^[^\r\n/\\]+\.[A-Za-z0-9]{1,10}$",
            RegexOptions.CultureInvariant, Timeout);
        if (filename && !version)
            return GeneralizeTokens(value, embeddedNumbers: true);
        if (!version && !filename)
        {
            // Generalize recognizable tokens even when the selection includes surrounding whitespace.
            return GeneralizeTokens(value);
        }

        var pattern = new StringBuilder(value.Length * 2);
        for (var index = 0; index < value.Length;)
        {
            if (char.IsDigit(value[index]))
            {
                while (index < value.Length && char.IsDigit(value[index])) index++;
                pattern.Append(@"\d+");
            }
            else if (version && char.IsAsciiLetter(value[index]) && !(index == 0 && value[index] is 'v' or 'V' or 'r' or 'R'))
            {
                while (index < value.Length && char.IsAsciiLetter(value[index])) index++;
                pattern.Append("[A-Za-z]+");
            }
            else
            {
                pattern.Append(Regex.Escape(value[index].ToString()));
                index++;
            }
        }
        return pattern.ToString();
    }

    private static string ContextBefore(string source, int start)
    {
        var from = Math.Max(0, start - 64);
        var value = source[from..start];
        var boundary = value.LastIndexOfAny(['\r', '\n', '>', '"', '\'']);
        if (boundary >= 0) value = value[(boundary + 1)..];
        return value;
    }

    private static string ContextAfter(string source, int end)
    {
        var value = source.Substring(end, Math.Min(16, source.Length - end));
        var boundary = value.IndexOfAny(['\r', '\n', '<', '"', '\'']);
        if (boundary >= 0) value = value[..boundary];
        // Do not anchor the generated regex to a neighbouring commit hash that changes every release.
        foreach (Match token in Regex.Matches(value, @"[0-9A-Za-z]+", RegexOptions.CultureInvariant, Timeout))
        {
            if (token.Length >= 7 && token.Value.All(Uri.IsHexDigit) && token.Value.Any(char.IsDigit) && token.Value.Any(char.IsLetter))
                return value[..token.Index];
        }
        return value;
    }
}
