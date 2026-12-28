internal static class SettingsStorage
{
    // Select each file independently at startup. Keep using its chosen path
    // for the session, including while a writer replaces a file.
    internal static readonly string Preferences = Resolve("desktop.json",
        Environment.GetEnvironmentVariable("KETARIN_UI_PREFERENCES"), AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ketarin", "desktop.json"));

    internal static readonly string Variables = Resolve("GlobalVariables.xml",
        Environment.GetEnvironmentVariable("KETARIN_SHARED_VARIABLES"), AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static string Resolve(string name, string? configured, string application, string roaming, string? legacy = null)
    {
        if (configured is not null) return configured;
        var portable = Path.Combine(application, name);
        if (File.Exists(portable)) return portable;
        var user = Path.Combine(roaming, "Ketarin.Rewrite", name);
        return !File.Exists(user) && legacy is not null && File.Exists(legacy) ? legacy : user;
    }
}
