using System.Text.RegularExpressions;

static void Check(string page, string selected, string future, string expected)
{
    var start = page.IndexOf(selected, StringComparison.Ordinal);
    var expression = RegexSuggestion.Create(page, start, selected.Length);
    var match = Regex.Match(page.Replace(selected, future, StringComparison.Ordinal), expression);
    if (!match.Success || match.Groups.Count < 2 || match.Groups[1].Value != future)
        throw new Exception($"{selected}: {expression} did not extract {future}.");
    if (!Regex.IsMatch(expression, expected))
        throw new Exception($"{selected}: unexpected expression {expression}.");
}

Check("<title>Release r4.1-AC · VapourSynth-Bwdif</title>", "4.1-AC", "5.20-RC", @"\\d\+");
Check("date=2026-12-11; stable", "2026-12-11", "2027-01-09", @"\\d\{4\}");
Check("commit: 4a9f02bc", "4a9f02bc", "a81DE209", "0-9A-Fa-f");
Check("href=\"aria2-1.37.0-win-64bit.zip\"", "aria2-1.37.0-win-64bit.zip", "aria3-2.0.1-win-32bit.zip", @"\\d\+");
Check("build 12580 ready", "12580", "12601", @"\\d\+");
Check("Telegram (web version) 13.4.6 ", "Telegram (web version) 13.4.6 ", "Telegram (web version) 14.0.12.2 ", @"\\d\+");
const string aurora = "https://www.auroraoss.com/downloads/AuroraStore/Nightly/AuroraStore-4.8.6-nightly-signed-2026-12-27.apk";
Check($"<a href=\"{aurora}\">APK</a>", aurora, aurora.Replace("4.8.6", "5.0.0.1").Replace("2026-12-27", "2027-01-02"), @"\\d\{4\}-\\d\{2\}-\\d\{2\}");
Check("<a href=\"tool-4.8.6-2026-12-27.apk\">APK</a>", "tool-4.8.6-2026-12-27.apk", "tool-5.0.0.1-2027-01-02.apk", @"\\d\{4\}-\\d\{2\}-\\d\{2\}");
Check("<a href=\"https://host.example/build/12580/20261227-1234/tool-v2.3.4-4a9f02bc.zip\">APK</a>",
    "https://host.example/build/12580/20261227-1234/tool-v2.3.4-4a9f02bc.zip",
    "https://host.example/build/12609/20270101-2300/tool-v3.0.1.5-c71b01de.zip", @"\\d\{8\}-\\d\{4\}");
var mind = "Release MindTheGapps-17.0.0-arm64-20261127_104311 | MindTheGapps/17.0.0";
var stamp = "20261127_104311 ";
var mindRegex = RegexSuggestion.Create(mind, mind.IndexOf(stamp), stamp.Length);
var futureMind = "Release MindTheGapps-18.0.0-arm64-20270102_152209 | MindTheGapps/18.0.0";
if (Regex.Match(futureMind, mindRegex).Groups[1].Value != "20270102_152209 ")
    throw new Exception("MindTheGapps date/time or adjacent Android version was hardcoded: " + mindRegex);
Console.WriteLine("MindTheGapps timestamp regex: " + mindRegex);
var patman = "<title>Release x264-0.165.3223+44-518da5b-[Mod-by-Patman] · Patman86/x264-Mod-by-Patman · GitHub</title>";
var selected = "0.165.3223+44";
var suggestion = RegexSuggestion.Create(patman, patman.IndexOf(selected), selected.Length);
var next = patman.Replace(selected, "0.166.3300+45").Replace("518da5b", "9bf847c");
if (suggestion.Contains("518da5b") || Regex.Match(next, suggestion).Groups[1].Value != "0.166.3300+45")
    throw new Exception("Suggestion is anchored to a changing commit hash: " + suggestion);
Console.WriteLine("Patman version regex: " + suggestion);
Console.WriteLine("PASS: selection-to-regex suggestions for versions, dates, hashes, filenames, and build numbers.");
await ConversionTests.Run();
