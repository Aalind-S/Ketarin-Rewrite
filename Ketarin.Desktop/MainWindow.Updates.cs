using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    private static readonly string InstalledTag = typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "Unknown";
    private bool Candidates => preferences.UpdateCandidates ?? InstalledTag.Contains("-rc.", StringComparison.Ordinal);
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(1) };
    private readonly CancellationTokenSource updateLifetime = new();
    private bool checkingUpdates;

    internal void StartUpdateChecks()
    {
        Closed += (_, _) =>
        {
            updateTimer.Stop();
            updateLifetime.Cancel();
        };
        updateTimer.Tick += (_, _) => CheckAutomatically();
        updateTimer.Start();
        RefreshUpdateBar();
        CheckAutomatically();
    }

    private void RefreshUpdateBar()
    {
        UpdateBar.Visibility = Visibility.Collapsed;
        if (!preferences.CheckUpdates || preferences.LatestRelease is not { Tag: not null } release) return;
        try
        {
            if (!ApplicationUpdates.Offer(release, ReleaseVersion.Parse(InstalledTag), preferences.SkippedUpdate, false)
                || (!Candidates && ReleaseVersion.Parse(release.Tag).Candidate.HasValue)) return;
            UpdateLink.Content = $"Ketarin {release.Tag} is available. View changes…";
            UpdateBar.Visibility = Visibility.Visible;
        }
        catch (Exception e) when (e is FormatException or OverflowException) { /* Ignore invalid cached versions. */ }
    }

    private void CheckAutomatically()
    {
        if (preferences.CheckUpdates && !checkingUpdates &&
            ApplicationUpdates.Due(preferences.LastUpdateCheck, DateTimeOffset.UtcNow, preferences.UpdateFrequency))
            _ = CheckReleaseAsync(Candidates, null);
    }

    private Action ConfigureUpdates(StackPanel panel)
    {
        var enabled = new CheckBox { Content = "Automatically check for updates", IsChecked = preferences.CheckUpdates };
        panel.Children.Add(enabled);
        ComboBox Choice(string label, string[] options, int index)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 14, 0, 4) });
            var choice = new ComboBox { ItemsSource = options, SelectedIndex = index, Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(choice);
            return choice;
        }
        var frequency = Choice("Check frequency", ["Daily", "Weekly", "Monthly"], Math.Clamp(preferences.UpdateFrequency, 0, 2));
        var channel = Choice("Update channel", ["Stable", "Release Candidate"], Candidates ? 1 : 0);
        panel.Children.Add(new TextBlock { Text = "Current version  " + InstalledTag, Margin = new Thickness(0, 16, 0, 6) });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        (bool Candidates, DateTimeOffset Checked, ApplicationRelease? Release)? preview = null;
        void DisplayLatest()
        {
            var selected = channel.SelectedIndex == 1;
            var latest = preview is { } result && result.Candidates == selected ? result.Release
                : selected == Candidates ? preferences.LatestRelease : null;
            status.Text = "Latest available version  " + (latest?.Tag ?? "Not checked");
        }
        DisplayLatest();
        panel.Children.Add(status);
        channel.SelectionChanged += (_, _) => DisplayLatest();
        var check = new Button { Content = "Check now", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
        panel.Children.Add(check);
        check.Click += async (_, _) =>
        {
            if (checkingUpdates) { status.Text = "An update check is already running. Try again shortly."; return; }
            channel.IsEnabled = check.IsEnabled = false;
            status.Text = "Checking GitHub…";
            try
            {
                var selected = channel.SelectedIndex == 1;
                await CheckReleaseAsync(selected, status, release => preview = (selected, DateTimeOffset.UtcNow, release));
            }
            finally { channel.IsEnabled = check.IsEnabled = true; }
        };
        return () =>
        {
            if (Candidates != (channel.SelectedIndex == 1))
            {
                var matching = preview?.Candidates == (channel.SelectedIndex == 1) ? preview : null;
                preferences.LastUpdateCheck = matching?.Checked;
                preferences.LatestRelease = matching?.Release;
            }
            preferences.UpdateCandidates = channel.SelectedIndex == 1;
            preferences.UpdateFrequency = frequency.SelectedIndex;
            preferences.CheckUpdates = enabled.IsChecked == true;
            RefreshUpdateBar();
        };
    }

    private async Task CheckReleaseAsync(bool candidates, TextBlock? status, Action<ApplicationRelease?>? onSuccess = null)
    {
        checkingUpdates = true;
        try
        {
            var installed = ReleaseVersion.Parse(InstalledTag);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var release = await Task.Run(async () =>
            {
                // DesktopProxy applies the user's global proxy through HttpClient.DefaultProxy.
                using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
                return await ApplicationUpdates.LatestAsync(client, candidates, timeout.Token);
            });
            if (updateLifetime.IsCancellationRequested) return;
            onSuccess?.Invoke(release);
            if (Candidates == candidates)
            {
                preferences.LastUpdateCheck = DateTimeOffset.UtcNow;
                preferences.LatestRelease = release;
                SavePreferences();
                RefreshUpdateBar();
            }
            if (status is not null && status.IsLoaded)
            {
                status.Text = "Latest available version  " + (release?.Tag ?? "No published release");
                if (ApplicationUpdates.Offer(release, installed, preferences.SkippedUpdate, true))
                    ShowRelease(Window.GetWindow(status), release!);
                else if (release is not null) status.Text += " (up to date)";
            }
        }
        catch (Exception error)
        {
            if (status is not null)
                status.Text = error is HttpRequestException ? error.Message : "Unable to check for updates. Please try again later.";
        }
        finally { checkingUpdates = false; }
    }

    private void ShowAvailableUpdate(object sender, RoutedEventArgs e)
    {
        if (preferences.LatestRelease is { } release) ShowRelease(this, release);
    }

    private void ShowRelease(Window owner, ApplicationRelease release)
    {
        var layout = new DockPanel { Margin = new Thickness(14) };
        var dialog = new Window { Owner = owner, Title = "Ketarin update", Content = layout,
            Width = 680, Height = 460, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var heading = new TextBlock { Text = $"Installed  {InstalledTag}     Available  {release.Tag}", Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        var actions = new WrapPanel();
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        layout.Children.Add(new TextBox { IsReadOnly = true, Text = release.Notes, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        void Add(string title, Action action)
        {
            var button = new Button { Content = title, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 10, 6, 0) };
            button.Click += (_, _) => action();
            actions.Children.Add(button);
        }
        void View()
        {
            try { Process.Start(new ProcessStartInfo(release.Url) { UseShellExecute = true }); }
            catch (Exception) { MessageBox.Show(dialog, release.Url, "Open this address in a browser"); }
        }
        Add("Download and install…", () =>
        {
            if (MessageBox.Show(dialog, "Installation is manual. Open the official release, download the Windows x64 ZIP and verify SHA256SUMS.txt. Extract to a new folder and back up portable data before switching versions.",
                "Open GitHub releases?", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) View();
        });
        Add("Remind me later", () => { UpdateBar.Visibility = Visibility.Collapsed; dialog.Close(); });
        Add("Skip this version", () => { preferences.SkippedUpdate = release.Tag; SavePreferences(); RefreshUpdateBar(); dialog.Close(); });
        Add("View release", View);
        dialog.ShowDialog();
    }
}
