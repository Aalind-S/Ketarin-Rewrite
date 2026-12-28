internal static class SettingsStorage
{
    // Select each file independently at startup. Keep using its chosen path
    // for the session, including while a writer replaces a file.
    internal static string Preferences { get; private set; } = Resolve("desktop.json",
        Environment.GetEnvironmentVariable("KETARIN_UI_PREFERENCES"), AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ketarin", "desktop.json"));

    internal static string Variables { get; private set; } = Resolve("GlobalVariables.xml",
        Environment.GetEnvironmentVariable("KETARIN_SHARED_VARIABLES"), AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static bool HasOverrides => Environment.GetEnvironmentVariable("KETARIN_UI_PREFERENCES") is not null
        || Environment.GetEnvironmentVariable("KETARIN_SHARED_VARIABLES") is not null;

    internal static bool? Portable
    {
        get
        {
            bool Local(string path) => string.Equals(Path.GetFullPath(path),
                Path.Combine(AppContext.BaseDirectory, Path.GetFileName(path)), StringComparison.OrdinalIgnoreCase);
            return Local(Preferences) == Local(Variables) ? Local(Preferences) : null;
        }
    }

    internal static void Switch(bool portable)
    {
        if (HasOverrides) throw new IOException("An explicit settings path is active.");
        var folder = portable ? AppContext.BaseDirectory :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ketarin.Rewrite");
        var next = Migrate(Preferences, Variables, folder, !portable ? AppContext.BaseDirectory : null);
        Preferences = next.Preferences;
        Variables = next.Variables;
    }

    internal static (string Preferences, string Variables) Migrate(string preferences, string variables,
        string folder, string? retireFolder)
    {
        Directory.CreateDirectory(folder);
        var rollback = new Stack<Action>();
        var suffix = "." + Guid.NewGuid().ToString("N") + ".bak";
        string Copy(string source)
        {
            var destination = Path.Combine(folder, Path.GetFileName(source));
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                return destination;
            var temp = destination + suffix + ".tmp";
            try
            {
                File.Copy(source, temp);
                if (File.Exists(destination))
                {
                    File.Replace(temp, destination, destination + suffix);
                    rollback.Push(() => File.Replace(destination + suffix, destination, null));
                }
                else
                {
                    File.Move(temp, destination);
                    rollback.Push(() => File.Move(destination, destination + suffix));
                }
            }
            finally { File.Delete(temp); }
            return destination;
        }
        try
        {
            var first = Copy(preferences);
            var second = Copy(variables);
            if (retireFolder is not null)
                foreach (var source in new[] { preferences, variables })
                {
                    if (!string.Equals(Path.GetFullPath(source), Path.Combine(retireFolder, Path.GetFileName(source)),
                        StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFullPath(source),
                        Path.Combine(folder, Path.GetFileName(source)), StringComparison.OrdinalIgnoreCase)) continue;
                    File.Move(source, source + suffix);
                    rollback.Push(() => File.Move(source + suffix, source));
                }
            return (first, second);
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            while (rollback.TryPop(out var undo))
            {
                try { undo(); }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count > 1)
                throw new IOException("Settings migration failed and some files could not be restored. Check the backups.", new AggregateException(errors));
            throw;
        }
    }

    internal static string Resolve(string name, string? configured, string application, string roaming, string? legacy = null)
    {
        if (configured is not null) return configured;
        var portable = Path.Combine(application, name);
        if (File.Exists(portable)) return portable;
        var user = Path.Combine(roaming, "Ketarin.Rewrite", name);
        return !File.Exists(user) && legacy is not null && File.Exists(legacy) ? legacy : user;
    }
}
