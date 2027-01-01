using System.Text.Json;
using System.Xml.Linq;

internal static partial class JobDatabase
{
    private static HashSet<Guid> Owners(XDocument document) => document.Descendants("ApplicationJob")
        .Select(job => Guid.TryParse((string?)job.Attribute("Guid"), out var id) ? id : Guid.Empty)
        .Where(id => id != Guid.Empty).ToHashSet();

    internal sealed record CleanupPreview(string Path, string Snapshot, IReadOnlyList<(string Key, string Hash)> Records)
    {
        internal int Count => Records.Count;
    }

    // Download state is private to this database. Never infer ownership from a missing
    // file: the drive may be offline or the job may use a variable destination.
    private static List<(string Key, string Hash)> Orphans(IntPtr db, XDocument document, HashSet<Guid>? formerOwners)
    {
        var records = new List<(string, string)>();
        if (ReadRows(db, "SELECT name FROM sqlite_master WHERE type='table' AND name='ketarin_download_state'").Count == 0)
            return records;
        var owners = Owners(document);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Protect(XElement job, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var expanded = Environment.ExpandEnvironmentVariables(value);
            foreach (var path in new[] { value, expanded, DriveMappings.Apply(job, expanded) })
                reserved.Add(StateKey(Path.GetFullPath(path, AppContext.BaseDirectory)));
        }
        try
        {
            foreach (var job in document.Descendants("ApplicationJob"))
            {
                Protect(job, (string?)job.Element("PreviousLocation"));
                Protect(job, (string?)job.Element("PreviousRelativeLocation"));
                Protect(job, (string?)job.Element("PriorDownloadFile"));
                Protect(job, (string?)job.Element("TargetPath"));
                foreach (var file in job.Element(DownloadVersions.HistoryName)?.Elements("File") ?? [])
                    Protect(job, (string?)file.Attribute("path"));
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return records; // An ambiguous path must not make a shared record disposable.
        }

        const string query = "SELECT path, hex(payload) AS data FROM ketarin_download_state " +
            "WHERE typeof(path)='text' AND typeof(payload)='text' AND instr(path,char(0))=0 ORDER BY path";
        foreach (var row in ReadRows(db, query))
        {
            if (row["path"] is not { Length: > 0 } key || key.Length % 2 != 0 || !key.All(char.IsAsciiHexDigit)
                || reserved.Contains(key) || row["data"] is not { Length: > 0 } data) continue;
            try
            {
                using var json = JsonDocument.Parse(Convert.FromHexString(data));
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("JobId", out var field)
                    || field.ValueKind != JsonValueKind.String || !field.TryGetGuid(out var owner) || owner == Guid.Empty
                    || owners.Contains(owner) || formerOwners is not null && !formerOwners.Contains(owner)) continue;
                records.Add((key, Fingerprint(data)));
            }
            catch (JsonException) { } // Preserve unknown or damaged state.
        }
        return records;
    }

    private static void DeleteMetadata(IntPtr db, IEnumerable<(string Key, string Hash)> records)
    {
        foreach (var (key, _) in records)
            Execute(db, $"DELETE FROM ketarin_download_state WHERE path='{key}'");
    }

    internal static CleanupPreview ScanMetadata(string path, CleanupPreview? confirmed = null)
    {
        path = Path.GetFullPath(path);
        if (!IsDatabase(path) || DetectFormat(path) != WorkspaceFormat.Rewrite)
            throw new InvalidDataException("Select a Ketarin Rewrite .db profile.");
        CleanupPreview? preview = null;
        WithDatabase(path, confirmed is null ? 1 : 2, db =>
        {
            sqlite3_busy_timeout(db, 0);
            Execute(db, confirmed is null ? "BEGIN;" : "BEGIN IMMEDIATE;");
            var payload = ReadPayload(db) ?? throw new InvalidDataException("Missing profile data.");
            var records = Orphans(db, DecodeWorkspace(payload), null);
            preview = new(path, Fingerprint(payload), records);
            if (confirmed is not null)
            {
                if (confirmed.Path != path || confirmed.Snapshot != preview.Snapshot || !confirmed.Records.SequenceEqual(records))
                    throw new IOException("The profile or its download records changed. Scan again.");
                DeleteMetadata(db, records);
            }
            Execute(db, "COMMIT;");
        });
        return preview!;
    }
}
