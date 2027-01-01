using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

internal static partial class JobDatabase
{
    private const string ReadSnapshot = "SELECT hex(xml) FROM ketarin_workspace_v1 WHERE id=1";
    private sealed record LoadedSnapshot(string Path, string Fingerprint, HashSet<Guid> Owners);
    internal static bool IsDatabase(string path) => Path.GetExtension(path).Equals(".db", StringComparison.OrdinalIgnoreCase);

    internal enum WorkspaceFormat { Rewrite, Legacy }

    internal static WorkspaceFormat DetectFormat(string path)
    {
        WorkspaceFormat? format = null;
        WithDatabase(path, 1, db =>
        {
            var names = ReadRows(db, "SELECT name FROM sqlite_master WHERE type='table'")
                .Select(row => row.GetValueOrDefault("name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Contains("ketarin_workspace_v1"))
                format = WorkspaceFormat.Rewrite;
            else if (names.Contains("jobs") && names.Contains("variables"))
                format = WorkspaceFormat.Legacy;
        });
        return format ?? throw new InvalidDataException("This file is not a Ketarin workspace database.");
    }

    private const string DownloadStateSchema = "CREATE TABLE IF NOT EXISTS ketarin_download_state (path TEXT PRIMARY KEY, payload TEXT NOT NULL);";
    private static string StateKey(string path) => Convert.ToHexString(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
    internal static string? ReadDownloadState(XElement job, string path)
    {
        if (job.Document?.Annotation<LoadedSnapshot>() is not { } dbPath)
            return job.Elements("DownloadState").FirstOrDefault(e => (string?)e.Attribute("key") == StateKey(path))?.Value;
        string? result = null;
        WithDatabase(dbPath.Path, 1, db =>
        {
            if (ReadRows(db, "SELECT name FROM sqlite_master WHERE type='table' AND name='ketarin_download_state'").Count == 0) return;
            result = ReadRows(db, $"SELECT payload FROM ketarin_download_state WHERE path='{StateKey(path)}'").FirstOrDefault()?.GetValueOrDefault("payload");
        });
        return result;
    }
    internal static bool WriteDownloadState(XElement job, string path, string? payload)
    {
        var key = StateKey(path);
        if (job.Document?.Annotation<LoadedSnapshot>() is not { } dbPath)
        {
            job.Elements("DownloadState").Where(e => (string?)e.Attribute("key") == key).Remove();
            if (payload is not null) job.Add(new XElement("DownloadState", new XAttribute("key", key), payload));
            return false;
        }
        WithDatabase(dbPath.Path, 2, db =>
        {
            Execute(db, DownloadStateSchema);
            if (payload is null) Execute(db, $"DELETE FROM ketarin_download_state WHERE path='{key}'");
            else Execute(db, $"INSERT OR REPLACE INTO ketarin_download_state(path,payload) VALUES('{key}',CAST(X'{Convert.ToHexString(Encoding.UTF8.GetBytes(payload))}' AS TEXT))");
        });
        return true;
    }

    internal static XDocument Open(string path)
    {
        string? payload = null;
        WithDatabase(path, 1, db => payload = ReadPayload(db));
        if (string.IsNullOrEmpty(payload))
            throw new InvalidDataException("This database has no Ketarin rewrite job collection.");
        var document = DecodeWorkspace(payload);
        RememberSnapshot(document, path, payload);
        return document;
    }

    internal static bool CompressDatabases { get; set; }
    private const int MaxCompressedWorkspaceBytes = 64 * 1024 * 1024;
    private static ReadOnlySpan<byte> Signature => "KDB1"u8;
    // Version marker, uncompressed byte count, SHA-256 of the XML, then Brotli data.
    private const int HeaderBytes = 4 + sizeof(int) + SHA256.HashSizeInBytes;

    private static byte[] EncodeWorkspace(byte[] xml)
    {
        if (!CompressDatabases || xml.Length > MaxCompressedWorkspaceBytes) return xml;
        using var buffer = new MemoryStream();
        buffer.Write(Signature);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, xml.Length);
        buffer.Write(length);
        buffer.Write(SHA256.HashData(xml));
        using (var writer = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            writer.Write(xml);
        return buffer.Length < xml.Length ? buffer.ToArray() : xml;
    }

    private static XDocument DecodeWorkspace(string payload)
    {
        var bytes = Convert.FromHexString(payload);
        if (bytes.AsSpan().StartsWith(Signature))
        {
            var length = bytes.Length > HeaderBytes ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) : 0;
            if (length is <= 0 or > MaxCompressedWorkspaceBytes)
                throw new InvalidDataException("Invalid compressed profile length.");
            var xml = new byte[length];
            using var decoder = new BrotliDecoder();
            if (decoder.Decompress(bytes.AsSpan(HeaderBytes), xml, out var read, out var written)
                    != System.Buffers.OperationStatus.Done || written != length || read != bytes.Length - HeaderBytes
                || !bytes.AsSpan(8, SHA256.HashSizeInBytes).SequenceEqual(SHA256.HashData(xml)))
                throw new InvalidDataException("Compressed profile verification failed. Restore a backup.");
            bytes = xml;
        }
        using var stream = new MemoryStream(bytes, writable: false);
        return BackupFile.ReadXml(stream);
    }

    private static string? ReadPayload(IntPtr db)
    {
        string? payload = null;
        Execute(db, ReadSnapshot, (_, count, columns, _) =>
        {
            if (count == 1)
                payload = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(columns));
            return 0;
        });
        return payload;
    }

    // Hash the canonical SQLite hex representation directly, without allocating
    // another copy of the XML. This value lives only for the open session.
    private static string Fingerprint(string payload) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(MemoryMarshal.AsBytes(payload.AsSpan())));

    private static void RememberSnapshot(XDocument document, string path, string payload)
    {
        document.RemoveAnnotations<LoadedSnapshot>();
        document.AddAnnotation(new LoadedSnapshot(Path.GetFullPath(path), Fingerprint(payload), Owners(document)));
    }

    internal static XDocument ImportLegacyWorkspace(string path)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string?>>>(StringComparer.OrdinalIgnoreCase);
        WithDatabase(path, 1, db =>
        {
            Execute(db, "BEGIN;");
            var names = ReadRows(db, "SELECT name FROM sqlite_master WHERE type='table'")
                .Select(row => row.GetValueOrDefault("name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains("jobs") || !names.Contains("variables"))
                throw new InvalidDataException("Expected a legacy Ketarin database containing jobs and variables.");
            foreach (var table in new[] { "jobs", "variables", "setupinstructions", "setuplists",
                         "setuplists_applications", "snippets", "settings" })
                tables[table] = names.Contains(table) ? ReadRows(db, $"SELECT * FROM {table} ORDER BY rowid") : [];
            Execute(db, "COMMIT;");
        });
        return LegacyWorkspaceImport.Create(tables);
    }

    private static List<Dictionary<string, string?>> ReadRows(IntPtr db, string sql)
    {
        var rows = new List<Dictionary<string, string?>>();
        Execute(db, sql, (_, count, values, names) =>
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < count; index++)
            {
                var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(names, index * IntPtr.Size))!;
                var value = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values, index * IntPtr.Size));
                row[name] = value;
            }
            rows.Add(row);
            return 0;
        });
        return rows;
    }

    internal static int ImportLegacyGlobals(IEnumerable<string> paths, Action<string> log)
    {
        var entries = new List<XElement>();
        foreach (var path in paths)
        {
            List<Dictionary<string, string?>> rows = [];
            WithDatabase(path, 1, db => rows = ReadRows(db, "SELECT * FROM variables ORDER BY VariableName, rowid"));
            foreach (var row in rows)
            {
                if (!LegacyWorkspaceImport.IsGlobalVariable(row) || string.IsNullOrWhiteSpace(row.GetValueOrDefault("VariableName")))
                    continue;
                var entry = LegacyWorkspaceImport.Variable(row);
                var variable = entry.Element("value")!.Element("UrlVariable")!;
                if ((string?)variable.Element("VariableType") == "Textual"
                    || !string.IsNullOrWhiteSpace((string?)variable.Element("Url")))
                    entries.Add(entry);
            }
        }
        return SharedVariables.ImportMissing(entries, log);
    }

    internal static void Save(XDocument document, string path, Action<string>? log = null) =>
        SaveCore(document, path, log, createNew: false);

    internal static void Create(XDocument document, string path) =>
        SaveCore(document, path, log: null, createNew: true);

    private static void SaveCore(XDocument document, string path, Action<string>? log, bool createNew)
    {
        path = Path.GetFullPath(path);
        // Match the workspace reader before touching the destination or its backups.
        if (document.DocumentType is not null || (document.Root?.Name != "Jobs" && document.Root?.Name != "ApplicationJob"))
            throw new InvalidDataException("Expected a Ketarin workspace without a document type.");
        var existing = File.Exists(path);
        if (createNew && existing)
            throw new IOException("Choose a new database filename.");
        var loaded = document.Annotation<LoadedSnapshot>();
        var expected = loaded is not null && string.Equals(loaded.Path, path, StringComparison.OrdinalIgnoreCase)
            ? loaded.Fingerprint : null;
        if (expected is not null && !existing)
            throw new IOException("This database was removed after it was opened. Use Save as to keep your changes.");
        var payload = Convert.ToHexString(EncodeWorkspace(Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting))));
        var destination = existing ? path : path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WithDatabase(destination, existing ? 2 : 6, db =>
            {
                if (existing && DownloadOptions.ReadFlag(WorkspaceDefaults.Section(document.Root, "DownloadSettings"),
                    "CreateDatabaseBackups", fallback: true))
                {
                    // Keep schema errors on the save path.
                    Execute(db, "SELECT length(xml) FROM ketarin_workspace_v1 WHERE id=1");
                    try { CreateDailyBackup(db, destination); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
                    {
                        log?.Invoke($"Creating database backup failed: {error.Message}");
                    }
                }

                Execute(db, "BEGIN IMMEDIATE;");
                if (expected is not null && (ReadPayload(db) is not { } current || Fingerprint(current) != expected))
                    throw new IOException("This database changed in another window or process. Use Save as to keep your changes.");
                if (expected is not null && !loaded!.Owners.IsSubsetOf(Owners(document)))
                    DeleteMetadata(db, Orphans(db, document, loaded.Owners));
                var schema = existing ? "" :
                    "CREATE TABLE ketarin_workspace_v1 (id INTEGER PRIMARY KEY CHECK(id=1), xml BLOB NOT NULL);";
                // The payload is hex encoded, so XML content cannot change the SQL statement.
                Execute(db, $"{schema} INSERT INTO ketarin_workspace_v1 VALUES (1,X'{payload}') " +
                    "ON CONFLICT(id) DO UPDATE SET xml=excluded.xml; COMMIT;");
            });

            if (!existing)
                File.Move(destination, path);
            RememberSnapshot(document, path, payload);
        }
        finally
        {
            if (!existing)
                File.Delete(destination);
        }
    }

    internal static int BackupCopies { get; set; } = 7;
    internal static bool HourlyBackups { get; set; }

    private static void VerifyDatabase(IntPtr db)
    {
        var rows = ReadRows(db, "PRAGMA integrity_check;");
        if (rows.Count != 1 || rows[0].Values.SingleOrDefault() != "ok")
            throw new InvalidDataException("SQLite integrity check failed. Keep the original and recover a backup to a new file.");
        _ = DecodeWorkspace(ReadPayload(db) ?? throw new InvalidDataException("Missing profile data."));
    }

    internal static void CheckIntegrity(string path) => WithDatabase(path, 1, VerifyDatabase);

    internal static long Compact(string path)
    {
        if (!IsDatabase(path) || DetectFormat(path) != WorkspaceFormat.Rewrite)
            throw new InvalidDataException("Select a Ketarin Rewrite .db profile.");
        WithDatabase(path, 2, db =>
        {
            // Keep the exclusive lock across validation and SQLite's own journalled rebuild.
            sqlite3_busy_timeout(db, 0);
            Execute(db, "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; COMMIT;");
            VerifyDatabase(db);
            Execute(db, "VACUUM;");
            VerifyDatabase(db);
        });
        return new FileInfo(path).Length;
    }

    internal static void Recover(string source, string target)
    {
        if (!IsDatabase(target) || File.Exists(target)) throw new IOException("Choose a new .db filename.");
        CheckIntegrity(source);
        var temp = Path.GetFullPath(target) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WithDatabase(source, 1, db => Execute(db, $"VACUUM INTO '{temp.Replace("'", "''", StringComparison.Ordinal)}';"));
            CheckIntegrity(temp);
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }

    private static void CreateDailyBackup(IntPtr db, string path)
    {
        var format = HourlyBackups ? "yyyy-MM-dd-HH" : "yyyy-MM-dd";
        var daily = path + "_" + DateTime.Now.ToString(format, System.Globalization.CultureInfo.InvariantCulture) + ".bak";
        if (!File.Exists(daily))
        {
            var temp = daily + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Execute(db, $"VACUUM INTO '{temp.Replace("'", "''", StringComparison.Ordinal)}';");
                CheckIntegrity(temp);
                try { File.Move(temp, daily); }
                catch (IOException) when (File.Exists(daily)) { }
            }
            finally { File.Delete(temp); }
        }

        var prefix = Path.GetFileName(path) + "_";
        var directory = Path.GetDirectoryName(path)!;
        // A clock rollback must not make today's recovery point a pruning candidate.
        var history = Directory.EnumerateFiles(directory, "*.bak")
            .Where(file => Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file)[prefix.Length..],
                    format, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
            .Where(file => StringComparer.OrdinalIgnoreCase.Compare(file, daily) < 0)
            .OrderDescending(StringComparer.OrdinalIgnoreCase).ToArray();
        var keepPrevious = Math.Clamp(BackupCopies, 1, 365) - 1;
        if (history.Length <= keepPrevious) return;
        // Only validate when pruning. An interrupted earlier backup must not
        // count toward retention and displace an older, usable recovery point.
        CheckIntegrity(daily);
        foreach (var retained in history.Take(keepPrevious))
            CheckIntegrity(retained);
        foreach (var old in history.Skip(keepPrevious))
            File.Delete(old);
    }

    private static void WithDatabase(string path, int flags, Action<IntPtr> action)
    {
        var result = sqlite3_open_v2(Path.GetFullPath(path), out var db, flags, IntPtr.Zero);
        try
        {
            if (result != 0)
                throw new IOException("Could not open SQLite database.");
            sqlite3_busy_timeout(db, 3000);
            action(db);
        }
        finally
        {
            if (db != IntPtr.Zero)
                sqlite3_close(db);
        }
    }

    private static void Execute(IntPtr db, string sql, SqlCallback? callback = null)
    {
        var result = sqlite3_exec(db, sql, callback, IntPtr.Zero, out var error);
        if (result == 0)
            return;
        try
        {
            if ((result & 0xff) is 5 or 6) // SQLITE_BUSY or SQLITE_LOCKED
                throw new IOException("SQLite database is locked. Wait for the other operation to finish and retry.");
            var message = Marshal.PtrToStringUTF8(error);
            if (message?.Contains("no such table", StringComparison.Ordinal) == true)
                throw new InvalidDataException("This is not a Ketarin rewrite database. Import an XML export from legacy Ketarin.");
            throw new IOException($"SQLite: {message ?? "operation failed"}");
        }
        finally
        {
            sqlite3_free(error);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SqlCallback(IntPtr context, int columns, IntPtr values, IntPtr names);

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        SqlCallback? callback, IntPtr context, out IntPtr error);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_free(IntPtr memory);
}
