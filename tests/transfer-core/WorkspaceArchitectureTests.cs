#nullable enable
using System.Xml.Linq;

internal static class WorkspaceArchitectureTests
{
    internal static async Task VerifyRetentionTarget()
    {
        var folder = Directory.CreateTempSubdirectory("ketarin-retention-target-");
        var key = "KETARIN_FIXTURE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(key, folder.FullName);
        try
        {
            foreach (var kind in new[] { "environment", "profile", "relative", "drive" })
            {
                if (kind == "drive" && (!OperatingSystem.IsWindows() || folder.FullName[1] != ':')) continue;
                var owner = new XElement("ApplicationJob", new XElement("VersionRetention", "Count"),
                    new XElement("VersionRetentionCount", 1));
                var doc = new XDocument(new XElement("Jobs", owner));
                var old = Path.Combine(folder.FullName, "release-1.bin");
                var current = Path.Combine(folder.FullName, "release-2.bin");
                var unused = Path.Combine(folder.FullName, "release-0.bin");
                foreach (var path in new[] { old, current, unused })
                {
                    File.WriteAllText(path, Path.GetFileName(path));
                    DownloadVersions.RegisterExisting(owner, path, await DirectDownload.HashFileAsync(path, default));
                }
                BackupFile.RememberPreviousPath(owner, current);
                var other = new XElement("ApplicationJob",
                    new XElement("TargetPath", Path.Combine($"%{key}%", "release-1.bin")));
                if (kind == "relative")
                    other.SetElementValue("TargetPath", Path.GetRelativePath(AppContext.BaseDirectory, old));
                if (kind is "profile" or "drive")
                {
                    var profile = Path.Combine(folder.FullName, "other.xml");
                    var otherDoc = new XDocument(new XElement("Jobs", other));
                    if (kind == "drive")
                    {
                        var from = char.ToUpperInvariant(old[0]) == 'Z' ? 'Y' : 'Z';
                        other.SetElementValue("TargetPath", from + old[1..]);
                        otherDoc.Root!.Add(new XElement("DriveMappings", new XElement("Map",
                            new XAttribute("From", from), new XAttribute("To", old[0]))));
                    }
                    otherDoc.Save(profile);
                    doc.AddAnnotation(new DirectDownload.OtherProfileFiles([profile]));
                }
                else doc.Root!.Add(other);
                using var client = new HttpClient();
                var resolved = await TargetPathPreview.ResolveOutputAsync(other, new JobVariables(client, other),
                    "package.bin", null, AppContext.BaseDirectory, default);
                if (!DownloadVersions.SamePath(resolved, old)) throw new Exception("Fixture target did not resolve to the prior file.");
                var prune = typeof(DirectDownload).GetMethod("FinishRetentionAsync",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)prune.Invoke(null, [owner, old, null, current, true, CancellationToken.None,
                    (Action<string>)Console.WriteLine, null])!;
                if (!File.Exists(old) || File.ReadAllText(old) != "release-1.bin" || DownloadVersions.Find(owner, old) is null)
                    throw new Exception($"Count pruning lost another job's resolved target ({kind}).");
                if (!File.Exists(current) || File.Exists(unused) || DownloadVersions.Find(owner, unused) is not null)
                    throw new Exception("Count pruning did not preserve only the current and shared packages.");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            folder.Delete(true);
        }
    }

    internal static async Task VerifyLegacyCleanup(string legacyDb)
    {
        var folder = Directory.CreateTempSubdirectory("ketarin-legacy-cleanup-").FullName;
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(folder, "app")).FullName;
            var roaming = Path.Combine(folder, "roaming");
            var legacy = Path.Combine(folder, "legacy.json");
            foreach (var name in new[] { "desktop.json", "GlobalVariables.xml" })
            {
                string Resolve(string? configured = null) => SettingsStorage.Resolve(name, configured, app, roaming,
                    name == "desktop.json" ? legacy : null);
                var expected = Path.Combine(roaming, "Ketarin.Rewrite", name);
                if (Resolve() != expected) throw new Exception("New settings did not default to Roaming.");
                if (name == "desktop.json")
                {
                    File.WriteAllText(legacy, "{}");
                    if (Resolve() != legacy) throw new Exception("Existing preferences were lost.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(expected)!);
                File.WriteAllText(expected, "user");
                var portable = Path.Combine(app, name);
                File.WriteAllText(portable, "portable");
                if (Resolve() != portable || Resolve(expected) != expected)
                    throw new Exception("Portable or explicit settings path lost priority.");
            }
            var portableFiles = SettingsStorage.Migrate(Path.Combine(app, "desktop.json"),
                Path.Combine(app, "GlobalVariables.xml"), roaming, app);
            if (File.Exists(Path.Combine(app, "desktop.json")) || File.ReadAllText(portableFiles.Variables) != "portable")
                throw new Exception("Storage migration left an active portable file.");
            var moved = SettingsStorage.Migrate(portableFiles.Preferences, portableFiles.Variables, app, null);
            File.WriteAllText(moved.Preferences, "preserve");
            try
            {
                SettingsStorage.Migrate(portableFiles.Preferences, Path.Combine(folder, "missing.xml"), app, null);
                throw new Exception("Incomplete settings migration was accepted.");
            }
            catch (IOException) { }
            if (File.ReadAllText(moved.Preferences) != "preserve") throw new Exception("Migration did not roll back.");
            if (DownloadRequest.RetryDelay(2) != TimeSpan.FromSeconds(2)) throw new Exception("Default retry interval changed.");
            DownloadRequest.RetrySeconds = 15;
            if (DownloadRequest.RetryDelay(2) != TimeSpan.FromSeconds(15)) throw new Exception("Custom retry ignored.");
            DownloadRequest.RetrySeconds = 0;
            using var limited = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            if (!DownloadRequest.ApiHint(limited).Contains("45")) throw new Exception("Rate-limit delay omitted.");
            if (OperatingSystem.IsWindows() && Path.GetPathRoot(folder)?.Length == 3)
            {
                try { DirectDownload.CheckSpace(folder, long.MaxValue); throw new Exception("Insufficient space accepted."); }
                catch (IOException) { }
            }
            var previous = Path.Combine(folder, "old.bin");
            var output = Path.Combine(folder, "new.bin");
            var owner = Guid.NewGuid();
            var job = new XElement("ApplicationJob", new XAttribute("Guid", owner),
                new XElement("PreviousLocation", output), new XElement("DeletePreviousFile", true));
            var doc = new XDocument(new XElement("Jobs", job));
            File.WriteAllText(output, "new");
            File.WriteAllText(previous, "legacy");
            var cleanup = typeof(DirectDownload).GetMethod("CleanPreviousAsync",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var messages = new List<string>();
            async Task Clean(params string[] profiles)
            {
                doc.RemoveAnnotations<DirectDownload.OtherProfileFiles>();
                doc.AddAnnotation(new DirectDownload.OtherProfileFiles(profiles));
                await (Task)cleanup.Invoke(null, [job, previous, owner, output, CancellationToken.None, (Action<string>)messages.Add, null])!;
            }
            JobDatabase.Create(doc, Path.Combine(folder, "cleanup.db"));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(previous)));
            JobDatabase.WriteDownloadState(job, previous, System.Text.Json.JsonSerializer.Serialize(new { JobId = owner, FileHash = hash }));
            File.WriteAllText(previous, "edited");
            await Clean(legacyDb);
            if (File.ReadAllText(previous) != "edited" || JobDatabase.ReadDownloadState(job, previous) is null)
                throw new Exception("Cleanup lost a modified package or its saved metadata.");
            File.WriteAllText(previous, "legacy");
            await Clean(legacyDb);
            if (File.Exists(previous) || JobDatabase.ReadDownloadState(job, previous) is not null)
                throw new Exception("Verified package cleanup left stale data.");
            File.WriteAllText(previous, "legacy");
            await Clean(legacyDb);
            if (File.Exists(previous)) throw new Exception("Inactive legacy DB prevented deleting a previous download.");
            File.WriteAllText(previous, "legacy");
            var active = Path.Combine(folder, "active.db");
            JobDatabase.Create(new XDocument(new XElement("Jobs", new XElement("ApplicationJob",
                new XElement("PreviousLocation", previous)))), active);
            foreach (var invalid in new[] { new XDocument(new XElement("Other")),
                new XDocument(new XDocumentType("Jobs", null, null, null), new XElement("Jobs")) })
            {
                try { JobDatabase.Save(invalid, active); throw new Exception("Unreadable database payload accepted."); }
                catch (InvalidDataException) { }
                if (JobDatabase.Open(active).Root!.Element("ApplicationJob")!.Element("PreviousLocation")!.Value != previous)
                    throw new Exception("Rejected save damaged the profile.");
            }
            await Clean(legacyDb, active);
            if (!File.Exists(previous) || !messages.Any(message => message.Contains("active.db")))
                throw new Exception("Cleanup did not protect another rewrite profile's file or explain why.");
            Console.WriteLine("PASS: legacy source database does not block cleanup, active rewrite profile ownership still does.");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    internal static void VerifySettingsInheritance()
    {
        var root = new XElement("Jobs", new XElement("DownloadSettings", new XElement("RetryCount", 7)),
            new XElement("GlobalHooks"));
        var doc = new XDocument(root);
        var defaults = new XElement("WorkspaceSettings", new XElement("DownloadSettings",
            new XElement("RetryCount", 2), new XElement("ThreadCount", 3)), new XElement("GlobalHooks", new XElement("ExecuteCommand", "echo example")));
        WorkspaceDefaults.Attach(doc, defaults);
        WorkspaceDefaults.SetIndividualOverrides(root);
        var effective = WorkspaceDefaults.Section(root, "DownloadSettings")!;
        if ((int?)effective.Element("RetryCount") != 7 || (int?)effective.Element("ThreadCount") != 3
            || WorkspaceDefaults.Section(root, "GlobalHooks")!.HasElements)
            throw new Exception("Independent field and empty-collection overrides failed.");
        defaults.Element("DownloadSettings")!.SetElementValue("ThreadCount", 5);
        root.Element("DownloadSettings")!.Element("RetryCount")!.Remove();
        effective = WorkspaceDefaults.Section(root, "DownloadSettings")!;
        if ((int?)effective.Element("RetryCount") != 2 || (int?)effective.Element("ThreadCount") != 5)
            throw new Exception("Reset field did not follow global values.");
        root.Element("GlobalHooks")!.Remove();
        if (!WorkspaceDefaults.Section(root, "GlobalHooks")!.HasElements)
            throw new Exception("Reset command collection did not inherit.");
        Console.WriteLine("PASS: individual field inheritance, reset, global changes and empty collection override.");
    }

    internal static void Run()
    {
        VerifySettingsInheritance();
        var original = XElement.Parse("<ApplicationJob Guid='same' cached='old' remove='yes'><Name>Before</Name><PreviousLocation>old.zip</PreviousLocation><Notes>remove</Notes><Tag>a</Tag><Tag>b</Tag></ApplicationJob>");
        var live = new XElement(original);
        live.SetElementValue("PreviousLocation", "new.zip");
        live.SetElementValue("Name", "Changed by hook");
        live.SetAttributeValue("cached", "new");
        live.Add(new XElement("JobHealth", "current"));
        var draft = new XElement(original);
        draft.SetElementValue("Name", "User edit");
        draft.Element("Notes")!.Remove();
        draft.Attribute("remove")!.Remove();
        draft.Elements("Tag").Remove();
        draft.Add(new XElement("Tag", "updated"), new XElement("Tag", "second"));
        var merged = JobDraftMerge.Merge(original, live, draft);
        if ((string?)merged.Element("Name") != "User edit" || (string?)merged.Element("PreviousLocation") != "new.zip"
            || (string?)merged.Attribute("cached") != "new" || merged.Attribute("remove") is not null
            || merged.Element("Notes") is not null || (string?)merged.Element("JobHealth") != "current"
            || !merged.Elements("Tag").Select(e => e.Value).SequenceEqual(new[] { "updated", "second" }))
            throw new Exception("Job draft merge lost live or edited fields.");
        if ((string?)live.Element("Name") != "Changed by hook" || (string?)original.Element("Name") != "Before"
            || !XNode.DeepEquals(JobDraftMerge.Merge(original, original, draft), draft))
            throw new Exception("Job draft merge mutated an input or failed the unchanged-live case.");

        var first = new XDocument(new XElement("Jobs", new XElement(original)));
        var second = new XDocument(first);
        var firstChanges = new WorkspaceChangeTracker();
        var secondChanges = new WorkspaceChangeTracker();
        firstChanges.Begin(first);
        secondChanges.Begin(second);
        try
        {
            if (firstChanges.Checkpoint(first) || secondChanges.Checkpoint(second)) throw new Exception("Initial checkpoint not clean.");
            var name = first.Root!.Element("ApplicationJob")!.Element("Name")!;
            name.Value = "Temporary"; name.Value = "Before";
            if (firstChanges.Checkpoint(first)) throw new Exception("Reverted edit marked changed.");
            name.Value = "Saved";
            if (!firstChanges.Checkpoint(first) || firstChanges.Checkpoint(first) || secondChanges.Checkpoint(second))
                throw new Exception("Checkpoint missed an edit, repeated it or affected another profile.");
        }
        finally { firstChanges.End(); secondChanges.End(); }
        firstChanges.Begin(second);
        try
        {
            if (firstChanges.Checkpoint(second)) throw new Exception("New operation reused previous snapshot.");
            second.Root!.Add(new XElement("ApplicationJob", new XElement("Name", "New")));
            if (!firstChanges.Checkpoint(second)) throw new Exception("New operation missed a change.");
        }
        finally { firstChanges.End(); }

        var folder = Directory.CreateTempSubdirectory("ketarin-xml-ownership-").FullName;
        try
        {
            var a = Path.Combine(folder, "first.xml");
            var b = Path.Combine(folder, "second.xml");
            first.Save(a); second.Save(b);
            var loaded = XmlProfileSnapshot.Open(a);
            // Simulate opening another XML and canceling before switching to its document.
            var canceled = XmlProfileSnapshot.Open(b);
            if (!XmlProfileSnapshot.Matches(loaded, a) || !XmlProfileSnapshot.Matches(canceled, b)
                || XmlProfileSnapshot.HasSnapshot(new XDocument(loaded))) throw new Exception("Snapshot is not tied to its loaded document.");
            File.AppendAllText(a, "\n");
            if (XmlProfileSnapshot.Matches(loaded, a) || !XmlProfileSnapshot.Matches(canceled, b))
                throw new Exception("External XML edit not isolated/detected.");
            BackupFile.Save(loaded, a);
            XmlProfileSnapshot.RememberSaved(loaded, a);
            if (!XmlProfileSnapshot.Matches(loaded, a)) throw new Exception("Saved XML snapshot did not refresh.");
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS: independent workspace tracking, live/draft merge, and document-owned XML fingerprints.");
    }
}
