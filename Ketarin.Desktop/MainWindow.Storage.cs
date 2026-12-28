using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    private void AddRecoveryTools(StackPanel panel)
    {
        var tools = new WrapPanel();
        var check = new Button { Content = "Check database…" };
        var recover = new Button { Content = "Recover to new database…" };
        tools.Children.Add(check);
        tools.Children.Add(recover);
        panel.Children.Add(tools);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(result);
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
