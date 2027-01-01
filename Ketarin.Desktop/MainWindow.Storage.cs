using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    private void AddRecoveryTools(StackPanel panel)
    {
        var tools = new WrapPanel();
        var check = new Button { Content = "Check database…", ToolTip = "Validate SQLite and the saved job data without changing the file." };
        var recover = new Button { Content = "Recover to new database…", ToolTip = "Copy a readable profile or backup to a new database without replacing the original." };
        var compact = new Button { Content = "Compact database…",
            ToolTip = "Reclaim unused space in a Rewrite .db file. Finish all profile operations and close job editors first." };
        var cleanup = new Button { Content = "Clean up obsolete metadata…",
            ToolTip = "Preview download records left by deleted jobs. Cleanup never removes files. Finish profile operations and close editors first." };
        ToolTipService.SetShowOnDisabled(cleanup, true);
        ToolTipService.SetShowOnDisabled(compact, true);
        bool Busy() => HasRunningProfiles || UiOwner.scheduledRun || UiOwner.jobEditors.Count > 0 || UiOwner.managingVersions ||
            UiOwner.dashboardWorkers.Values.Any(s => s.jobEditors.Count > 0 || s.managingVersions || (s != this && s.editingSettings));
        compact.IsEnabled = cleanup.IsEnabled = !Busy();
        tools.Children.Add(check);
        tools.Children.Add(recover);
        tools.Children.Add(compact);
        tools.Children.Add(cleanup);
        panel.Children.Add(tools);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(result);
        compact.Click += async (_, _) => await Maintain(false);
        cleanup.Click += async (_, _) => await Maintain(true);
        async Task Maintain(bool clean)
        {
            var owner = Window.GetWindow(panel);
            var open = new Microsoft.Win32.OpenFileDialog { Title = clean ? "Scan a Rewrite profile" : "Compact a Rewrite profile", Filter = "Ketarin Rewrite database|*.db" };
            if (Busy() || open.ShowDialog(owner) != true) return;
            var path = open.FileName;
            if (!clean && MessageBox.Show(owner, $"Reclaim unused space in {path}?\n\nThis runs immediately and may require twice the database size in free space. Close other instances first.",
                "Compact database", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (Busy()) { result.Text = "Wait for all profile operations to finish."; return; }
            void PreventClose(object? sender, System.ComponentModel.CancelEventArgs args) => args.Cancel = true;
            owner.Closing += PreventClose;
            owner.IsEnabled = false;
            result.Text = clean ? "Scanning saved download records…" : "Checking and compacting database…";
            try
            {
                if (clean)
                {
                    var preview = await Task.Run(() => JobDatabase.ScanMetadata(path));
                    result.Text = $"{Path.GetFileName(path)} · {preview.Count} obsolete record(s) found.";
                    if (preview.Count == 0) return;
                    owner.IsEnabled = true;
                    if (MessageBox.Show(owner, $"Remove {preview.Count} obsolete download record(s) from {path}?\n\nThis takes effect immediately. Downloaded files are left untouched.",
                        "Clean up obsolete metadata", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                    owner.IsEnabled = false;
                    if (Busy()) { result.Text = "Wait for all profile operations to finish."; return; }
                    await Task.Run(() => JobDatabase.ScanMetadata(path, preview));
                    result.Text = $"{Path.GetFileName(path)} · Removed {preview.Count} obsolete record(s).";
                    return;
                }
                var before = new FileInfo(path).Length;
                var after = await Task.Run(() => JobDatabase.Compact(path));
                result.Text = $"{Path.GetFileName(path)} · {before:N0} → {after:N0} bytes. Reclaimed {Math.Max(0, before - after):N0} bytes.";
            }
            catch (Exception error) when (IsExpected(error)) { result.Text = error.Message; }
            finally
            {
                owner.Closing -= PreventClose;
                owner.IsEnabled = true;
            }
        }
        async Task Run(bool restore)
        {
            var owner = Window.GetWindow(panel);
            var open = new Microsoft.Win32.OpenFileDialog { Filter = "Ketarin databases and backups|*.db;*.bak" };
            if (open.ShowDialog(owner) != true) return;
            var source = open.FileName;
            string? target = null;
            if (restore)
            {
                var save = new Microsoft.Win32.SaveFileDialog { Filter = "New Ketarin database|*.db", DefaultExt = ".db",
                    FileName = "Recovered.db", Title = "Choose a new database filename" };
                if (save.ShowDialog(owner) != true) return;
                target = save.FileName;
            }
            result.Text = "Checking database…";
            tools.IsEnabled = false;
            try
            {
                await Task.Run(() =>
                {
                    if (target is null) JobDatabase.CheckIntegrity(source);
                    else JobDatabase.Recover(source, target);
                });
                result.Text = target is null ? "SQLite integrity and profile XML checks passed."
                    : $"Recovered to {target}. Use Add profiles to open the copy.";
            }
            catch (Exception error) when (IsExpected(error)) { result.Text = error.Message; }
            finally { tools.IsEnabled = true; }
        }
        check.Click += async (_, _) => await Run(false);
        recover.Click += async (_, _) => await Run(true);
    }
}
