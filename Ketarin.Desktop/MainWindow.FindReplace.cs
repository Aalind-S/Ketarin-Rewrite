using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Xml.Linq;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    private JobFindReplace.MatchRow[] lastReplacement = [];

    private void FindReplaceJobs(object sender, RoutedEventArgs e) => ShowFindReplace((dialog, message) =>
        MessageBox.Show(dialog, message, "Find and Replace", MessageBoxButton.YesNo) == MessageBoxResult.Yes);

    private void ShowFindReplace(Func<Window, string, bool> confirm)
    {
        if (operation is not null) { Status.Text = "Wait for the current operation to finish."; return; }
        var selected = SelectedJobsInSortOrder().Select(row => row.Xml).ToArray();
        var document = backup;
        if (lastReplacement.Any(row => row.Job.Document != document)) lastReplacement = [];
        var scope = new ComboBox { ItemsSource = new[] { "Current profile", "Selected jobs" }, SelectedIndex = selected.Length > 1 ? 1 : 0, MinWidth = 160 };
        var find = new TextBox { MinWidth = 240 };
        var replacement = new TextBox { MinWidth = 240 };
        var regex = new CheckBox { Content = "Regular expression", Margin = new Thickness(0, 0, 12, 0) };
        var matchCase = new CheckBox { Content = "Match case" };
        var categories = JobFindReplace.Categories.Select(name => new CheckBox
            { Content = name, IsChecked = true, Margin = new Thickness(0, 3, 16, 3) }).ToArray();
        var status = new TextBlock { Text = "Enter text to find. Preview before replacing.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false, SelectionMode = DataGridSelectionMode.Single,
            SelectionUnit = DataGridSelectionUnit.FullRow, HeadersVisibility = DataGridHeadersVisibility.Column, MinHeight = 160, RowHeight = 30, EnableRowVirtualization = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        // A DataGridCheckBoxColumn requires entering edit mode before toggling.
        // Keep the preview read-only and bind a live checkbox in its display cell.
        var checkTemplate = new FrameworkElementFactory(typeof(CheckBox));
        checkTemplate.SetBinding(CheckBox.IsCheckedProperty, new Binding("Apply") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        checkTemplate.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        checkTemplate.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        checkTemplate.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "Apply replacement");
        grid.Columns.Add(new DataGridTemplateColumn { Header = "Apply", Width = 64, SortMemberPath = "Apply",
            CellTemplate = new DataTemplate { VisualTree = checkTemplate } });
        void Column(string label, string binding, double width, double minimum) => grid.Columns.Add(new DataGridTextColumn
            { Header = label, Binding = new Binding(binding), IsReadOnly = true, MinWidth = minimum, Width = new DataGridLength(width, DataGridLengthUnitType.Star) });
        Column("Job", "JobName", 1.2, 140);
        Column("Field", "Label", 1.45, 155);
        Column("Matches", "Count", .55, 75);
        Column("Before", "Before", 1.8, 230);
        Column("After", "After", 1.8, 230);
        TextBox Detail() => new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MinHeight = 90, Height = 110, VerticalContentAlignment = VerticalAlignment.Top };
        var before = Detail(); var after = Detail();
        var wrapLines = new CheckBox { Content = "Wrap lines", IsChecked = true, Margin = new Thickness(12, 0, 0, 0) };
        void RefreshWrapping()
        {
            foreach (var preview in new[] { before, after })
            {
                preview.TextWrapping = wrapLines.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
                preview.HorizontalScrollBarVisibility = wrapLines.IsChecked == true ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            }
        }
        wrapLines.Checked += (_, _) => RefreshWrapping(); wrapLines.Unchecked += (_, _) => RefreshWrapping();
        grid.SelectionChanged += (_, _) =>
        {
            before.Text = (grid.SelectedItem as JobFindReplace.MatchRow)?.Before ?? "";
            after.Text = (grid.SelectedItem as JobFindReplace.MatchRow)?.After ?? "";
        };
        var detail = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        detail.ColumnDefinitions.Add(new ColumnDefinition());
        detail.ColumnDefinitions.Add(new ColumnDefinition());
        void AddDetail(string title, TextBox text, int column)
        {
            var panel = new DockPanel { Margin = new Thickness(column == 0 ? 0 : 6, 0, column == 0 ? 6 : 0, 0) };
            var label = new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(label, Dock.Top); panel.Children.Add(label); panel.Children.Add(text);
            Grid.SetColumn(panel, column); detail.Children.Add(panel);
        }
        AddDetail("Before", before, 0); AddDetail("After", after, 1);
        var searchButton = new Button { Content = "Preview", IsDefault = true };
        var apply = new Button { Content = "Replace checked", IsEnabled = false };
        var all = new Button { Content = "Check all", IsEnabled = false };
        var none = new Button { Content = "Uncheck all", IsEnabled = false };
        var undo = new Button { Content = "Undo last replacement", IsEnabled = lastReplacement.Length != 0 };
        var close = new Button { Content = "Close", IsCancel = true };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var button in new[] { searchButton, all, none, apply, undo, close })
        { button.Margin = new Thickness(6, 0, 0, 0); actions.Children.Add(button); }
        var inputs = new Grid();
        inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputs.ColumnDefinitions.Add(new ColumnDefinition());
        void Input(string name, FrameworkElement control, int row)
        {
            inputs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4) };
            control.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(label, row); Grid.SetRow(control, row); Grid.SetColumn(control, 1);
            inputs.Children.Add(label); inputs.Children.Add(control);
        }
        Input("Find", find, 0); Input("Replace with", replacement, 1); Input("Scope", scope, 2);
        var options = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) }; options.Children.Add(regex); options.Children.Add(matchCase); options.Children.Add(wrapLines);
        var types = new WrapPanel(); foreach (var box in categories) types.Children.Add(box);
        var top = new StackPanel(); top.Children.Add(inputs); top.Children.Add(options); top.Children.Add(types); top.Children.Add(status);
        var layout = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(top, Dock.Top); layout.Children.Add(top);
        DockPanel.SetDock(actions, Dock.Bottom); layout.Children.Add(actions);
        DockPanel.SetDock(detail, Dock.Bottom); layout.Children.Add(detail);
        layout.Children.Add(grid);
        var dialog = new Window { Title = "Find and Replace", Owner = UiOwner, Content = layout, Width = 1100, Height = 690,
            MinWidth = 720, MinHeight = 500, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        DialogLayout.RememberSize(dialog, "FindReplace");
        JobFindReplace.MatchRow[] rows = [];
        void Invalidate()
        {
            rows = []; grid.ItemsSource = null; before.Clear(); after.Clear();
            apply.IsEnabled = all.IsEnabled = none.IsEnabled = false;
            status.Text = "Preview to see matches.";
        }
        find.TextChanged += (_, _) => Invalidate();
        replacement.TextChanged += (_, _) => Invalidate();
        scope.SelectionChanged += (_, _) => Invalidate();
        foreach (var check in categories.Append(regex).Append(matchCase))
        { check.Checked += (_, _) => Invalidate(); check.Unchecked += (_, _) => Invalidate(); }
        bool CanChange(IEnumerable<JobFindReplace.MatchRow> changes, bool isUndo)
        {
            if (operation is not null || backup != document)
            { status.Text = "The profile is busy or has changed. Try again later."; return false; }
            if (changes.Any(row => jobEditors.ContainsKey(row.Job)))
            { status.Text = "Close the matching job editors before making changes."; return false; }
            if (changes.Any(row => row.Job.Document != backup || !JobFindReplace.IsCurrent(row, isUndo)))
            { status.Text = isUndo ? "The changed fields are no longer in their replaced state. Undo was blocked." : "A matching field changed. Preview again."; return false; }
            return true;
        }
        bool Commit(JobFindReplace.MatchRow[] changes, bool isUndo)
        {
            var wasDirty = dirty;
            var affected = changes.Select(change => change.Job).ToHashSet();
            var viewState = CaptureEditedRowStates(Jobs.ItemsSource is ListCollectionView view
                ? view.SourceCollection.Cast<JobRow>().Where(row => affected.Contains(row.Xml)) : []);
            foreach (var row in changes) row.Field.Value = isUndo ? row.Before : row.After;
            SetDirty();
            if (dirty && backupPath is not null && JobDatabase.IsDatabase(backupPath))
            {
                foreach (var row in changes) row.Field.Value = isUndo ? row.After : row.Before;
                dirty = wasDirty; SetFileLabel();
                status.Text = "The database could not save the replacement. No changes were applied.";
                return false;
            }
            RefreshEditedRows(viewState);
            Status.Text = $"{(isUndo ? "Restored" : "Updated")} {changes.Length} fields in {affected.Count} jobs.";
            return true;
        }
        void Preview()
        {
            Invalidate();
            try
            {
                var fields = categories.Where(box => box.IsChecked == true).Select(box => (string)box.Content).ToHashSet(StringComparer.Ordinal);
                var jobs = scope.SelectedIndex == 1 ? selected.Where(job => job.Document == document) : JobElements;
                rows = JobFindReplace.Search(jobs, fields, find.Text, replacement.Text, regex.IsChecked == true, matchCase.IsChecked == true);
                grid.ItemsSource = rows;
                if (rows.Length > 0) grid.SelectedIndex = 0;
                status.Text = $"{rows.Sum(row => row.Count)} matches in {rows.Length} fields across {rows.Select(row => row.Job).Distinct().Count()} jobs.";
                apply.IsEnabled = all.IsEnabled = none.IsEnabled = rows.Any(row => row.Before != row.After);
            }
            catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException or InvalidDataException)
            { status.Text = error.Message; }
        }
        searchButton.Click += (_, _) => Preview();
        void CheckRows(bool value)
        {
            foreach (var row in rows) row.Apply = value && row.Before != row.After;
        }
        all.Click += (_, _) => CheckRows(true);
        none.Click += (_, _) => CheckRows(false);
        apply.Click += (_, _) =>
        {
            var changes = rows.Where(row => row.Apply && row.Before != row.After).ToArray();
            if (changes.Length == 0 || !CanChange(changes, false)) return;
            try { JobFindReplace.Validate(changes); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or RegexMatchTimeoutException)
            { status.Text = error.Message; return; }
            if (!confirm(dialog, $"Replace text in {changes.Length} checked fields across {changes.Select(row => row.Job).Distinct().Count()} jobs?")
                || !CanChange(changes, false)) return;
            if (!Commit(changes, false)) return;
            lastReplacement = changes; undo.IsEnabled = true; Invalidate();
            status.Text = $"Replaced {changes.Sum(row => row.Count)} matches. Undo is available.";
        };
        undo.Click += (_, _) =>
        {
            if (lastReplacement.Length == 0 || !CanChange(lastReplacement, true)) return;
            if (!Commit(lastReplacement, true)) return;
            lastReplacement = []; undo.IsEnabled = false; Invalidate();
            status.Text = "Last replacement undone.";
        };
        find.Focus();
        dialog.ShowDialog();
    }
}
