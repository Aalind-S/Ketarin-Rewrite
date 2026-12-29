using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Ketarin.Desktop;

internal static class JobListViewportRegression
{
    [STAThread]
    static int Main()
    {
        var folder = Directory.CreateTempSubdirectory("ketarin-list-").FullName;
        Environment.SetEnvironmentVariable("KETARIN_UI_PREFERENCES", Path.Combine(folder, "desktop.json"));
        Environment.SetEnvironmentVariable("KETARIN_SHARED_VARIABLES", Path.Combine(folder, "globals.xml"));
        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        var profile = Path.Combine(folder, "list.xml");
        new XDocument(new XElement("Jobs", XElement.Parse("<CustomColumns><Column Name='Cached'>CacheOnly</Column></CustomColumns>"),
            Enumerable.Range(0, 1500).Select(i => new XElement("ApplicationJob",
                new XElement("Name", $"{(i % 3 == 0 ? "Other" : "Match")} {i:0000}"),
                new XElement("TargetPath", "old.zip"))))).Save(profile);
        var window = new MainWindow();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Call(string method, params object?[] args) =>
            typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, args);
        void Drain()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        }
        var failed = false;
        void Check(bool ok, string action)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {action}");
            failed |= !ok;
        }
        try
        {
            Call("LoadBackup", profile);
            window.Show();
            Drain();
            var grid = (DataGrid)window.FindName("Jobs");
            var search = (TextBox)window.FindName("Search");
            ((WrapPanel)window.FindName("FindPanel")).Visibility = Visibility.Visible;
            search.Text = "Match";
            Drain();
            var viewer = Visuals<ScrollViewer>(grid).First();
            var first = grid.Items[510];
            var second = grid.Items[511];
            grid.SelectedItem = first;
            grid.SelectedItems.Add(second);
            viewer.ScrollToVerticalOffset(500);
            Drain();
            var offset = viewer.VerticalOffset;
            Check(offset > 0 && grid.Items.Count == 1000, "filtered fixture");
            void Verify(string action)
            {
                Drain();
                Check(grid.SelectedItems.Count == 2 && grid.SelectedItems.Contains(first)
                    && grid.SelectedItems.Contains(second) && Math.Abs(viewer.VerticalOffset - offset) < .01,
                    $"{action} selected={grid.SelectedItems.Count} offset={offset}->{viewer.VerticalOffset}");
                // Keep subsequent actions independently reproducible on a broken build.
                if (grid.SelectedItems.Count != 2)
                {
                    grid.UnselectAll();
                    grid.SelectedItems.Add(first);
                    grid.SelectedItems.Add(second);
                }
            }
            Verify("initial");
            Call("RefreshCustomColumns", window, new RoutedEventArgs());
            Verify("cached columns");
            Call("SortJobs", grid, new DataGridSortingEventArgs(grid.Columns[0]));
            Verify("sort");
            search.Focus();
            search.Text = "Mat";
            Verify("search");
            Check(search.IsKeyboardFocusWithin, "search focus");
            window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.Cast<Window>().Single(w => w.Title.StartsWith("Edit "));
                Visuals<CheckBox>(dialog).First(c => Equals(c.Content, "Category")).IsChecked = true;
                Visuals<ComboBox>(dialog).First().Text = "Changed";
                Click(Visuals<Button>(dialog).Single(b => b.IsDefault));
            }, DispatcherPriority.ApplicationIdle);
            Call("BulkEditJobs", window, new RoutedEventArgs());
            Verify("bulk edit");
            var xml = (XElement)first.GetType().GetProperty("Xml")!.GetValue(first)!;
            Check((string?)xml.Element("Category") == "Changed", "bulk applied");
            Func<CancellationToken, Task<string>> update = async token =>
            {
                await Task.Yield();
                Check(typeof(MainWindow).GetField("operation", flags)!.GetValue(window) != null, "active operation");
                first.GetType().GetMethod("Report")!.Invoke(first, ["Updated", null]);
                xml.Parent!.Add(new XElement("ApplicationJob", new XElement("Name", "Match added")));
                return "Complete";
            };
            var task = (Task)Call("RunAsync", update)!;
            while (!task.IsCompleted) Drain();
            task.GetAwaiter().GetResult();
            Verify("operation completion with new job");
            Check(grid.Items.Count == 1001, "new result visible");
            var next = grid.Items[Math.Min(grid.Items.IndexOf(first), grid.Items.IndexOf(second)) + 2];
            window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.Cast<Window>().Single(w => w.Title == "Delete jobs");
                Click(Visuals<Button>(dialog).Single(b => b.IsDefault));
            }, DispatcherPriority.ApplicationIdle);
            Call("RemoveJob", window, new RoutedEventArgs());
            Drain();
            Check(grid.SelectedItem == next && viewer.VerticalOffset == offset, "delete adjacent rows");
            grid.CurrentCell = new DataGridCellInfo(next, grid.Columns[0]);
            grid.Focus();
            Drain();
            window.WindowState = WindowState.Normal;
            Drain();
            offset = viewer.VerticalOffset;
            var state = window.WindowState;
            var bounds = window.RestoreBounds;
            var changes = 0;
            window.StateChanged += (_, _) => changes++;
            window.Activated += (_, _) => Console.WriteLine("owner activated");
            window.Deactivated += (_, _) => Console.WriteLine("owner deactivated");
            foreach (var button in new[] { "CancelEdit", "ApplyJobButton" })
            {
                Call("EditJobFor", next);
                Drain();
                var editor = window.OwnedWindows.OfType<JobEditor>().Single();
                if (button == "ApplyJobButton") ((TextBox)editor.FindName("JobName")).Text = "Match ZZZ";
                Click((Button)editor.FindName(button));
                Drain();
                Check(!editor.IsVisible && window.WindowState == state && changes == 0 && bounds == window.RestoreBounds
                    && grid.SelectedItem == next && viewer.VerticalOffset == offset, button);
            }
            window.WindowState = WindowState.Maximized;
            Drain();
            changes = 0;
            bounds = window.RestoreBounds;
            offset = viewer.VerticalOffset;
            window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.OfType<JobEditor>().Single();
                ((TextBox)dialog.FindName("JobName")).Text = "Match new";
                Click((Button)dialog.FindName("ApplyJobButton"));
            }, DispatcherPriority.ApplicationIdle);
            Call("AddJob", window, new RoutedEventArgs());
            Drain();
            Check(window.WindowState == WindowState.Maximized && bounds == window.RestoreBounds && changes == 0
                && viewer.VerticalOffset == offset && grid.Items.Count == 1000
                && grid.SelectedItems.Count == 1 && grid.SelectedItem != next, "modal add on maximized owner");
            search.Text = "Match 0";
            Drain();
            Check(!grid.Items.Contains(next) && grid.SelectedItems.Count == 0, "filtered selection removed");
        }
        finally
        {
            typeof(MainWindow).GetField("dirty", flags)!.SetValue(window, false);
            window.Close();
            Directory.Delete(folder, recursive: true);
            app.Dispatcher.InvokeShutdown();
        }
        return failed ? 1 : 0;
    }

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    static IEnumerable<T> Visuals<T>(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Visuals<T>(child)) yield return descendant;
        }
    }
}
