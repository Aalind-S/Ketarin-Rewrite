using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml.Linq;

namespace Ketarin.Desktop;

public partial class JobEditor
{
    private XElement CreatePreviewJob(XElement job)
    {
        var workspace = new XDocument(new XElement("Jobs", job,
            WorkspaceDefaults.Section(editorWorkspace, "DownloadSettings"),
            new XElement("GlobalVariables", SharedVariables.ForWorkspace(editorWorkspace, VariableCategory))));
        WorkspaceProxy.Attach(workspace, editorWorkspace?.Document?.Annotation<WorkspaceProxy>()?.Proxy);
        return workspace.Root!.Element("ApplicationJob")!;
    }

    private void InitializeVariableUrlSuggestions()
    {
        InitializeSuggestions(VariableUrl, VariableUrlSuggestions, SavedVariableUrls, prefix => Task.FromResult(
            (editorWorkspace?.Elements("ApplicationJob").Elements("Variables").Elements("item") ?? [])
                .Concat(SharedVariables.ForWorkspace(editorWorkspace, VariableCategory))
                .Select(item => (string?)item.Element("value")?.Element("UrlVariable")?.Element("Url"))
                .OfType<string>().Concat(variableRows.Select(row => row.Url))
                .Where(url => url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(url, prefix, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Take(30).ToArray()));
    }

    private static void InitializeSuggestions(TextBox input, Popup popup, ListBox choices,
        Func<string, Task<string[]>> match, bool debounce = false)
    {
        var revision = 0;
        void Close()
        {
            revision++;
            popup.IsOpen = false;
        }

        async Task Suggest(bool selectFirst)
        {
            Close();
            var requested = revision;
            var prefix = input.Text;
            if (prefix.Length == 0 || TryVariablePrefix(input, out _, out _))
                return;
            if (debounce && !selectFirst)
                await Task.Delay(150);
            if (requested != revision)
                return;
            var matches = await match(prefix);
            if (requested != revision)
                return;
            choices.ItemsSource = matches;
            choices.SelectedIndex = selectFirst && matches.Length > 0 ? 0 : -1;
            popup.IsOpen = matches.Length > 0;
        }

        void Choose(string value)
        {
            input.SetCurrentValue(TextBox.TextProperty, value);
            input.CaretIndex = value.Length;
            Close();
        }

        input.TextChanged += async (_, _) =>
        {
            if (input.IsKeyboardFocused)
                await Suggest(selectFirst: false);
        };
        input.LostKeyboardFocus += (_, _) => Close();
        input.Unloaded += (_, _) => Close();
        input.PreviewKeyDown += async (sender, args) =>
        {
            if (TryVariablePrefix(input, out _, out _)) { Close(); return; }
            if (!popup.IsOpen)
            {
                if (args.Key == Key.Down)
                {
                    args.Handled = true;
                    await Suggest(selectFirst: true);
                }
                return;
            }
            switch (args.Key)
            {
                case Key.Up:
                case Key.Down:
                    var step = args.Key == Key.Up ? -1 : 1;
                    choices.SelectedIndex = Math.Clamp(choices.SelectedIndex + step, 0, choices.Items.Count - 1);
                    choices.ScrollIntoView(choices.SelectedItem);
                    break;
                case Key.Enter when choices.SelectedItem is string value:
                    Choose(value);
                    break;
                case Key.Escape:
                    Close();
                    break;
                default:
                    return;
            }
            args.Handled = true;
        };
        choices.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject target &&
                ItemsControl.ContainerFromElement(choices, target) is ListBoxItem { Content: string value })
            {
                Choose(value);
                args.Handled = true;
            }
        };
    }

    private void InitializeVariablePreview()
    {
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        // Only fetched GET pages are shared; pasted text belongs to its own variable.
        var cachedPages = new Dictionary<(string Url, bool Browser, int Delay, string Headers), string>();
        var recheck = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        Closed += (_, _) =>
        {
            recheck.Stop();
            cancellation.Cancel();
            cancellation.Dispose();
            cachedPages.Clear();
        };

        var page = new TextBox
        {
            Name = "VariablePage",
            IsReadOnly = true, AcceptsReturn = true,
            IsInactiveSelectionHighlightEnabled = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        // WPF can draw selection above the glyphs; a fully opaque brush hides them.
        page.SelectionOpacity = 0.55;
        page.SelectionBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x80, 0x80, 0x80));
        page.SelectionTextBrush = System.Windows.Media.Brushes.White;
        var status = new TextBlock { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        var highlight = new VariableMatchHighlight(page);
        var matchRevision = 0;
        var selectionRevision = 0;
        void ResetMatch()
        {
            matchRevision++;
            highlight.Clear();
            VariableRegex.ClearValue(BorderBrushProperty);
        }
        page.Loaded += (_, _) =>
        {
            var layer = AdornerLayer.GetAdornerLayer(page);
            if (layer is not null && layer.GetAdorners(page)?.Contains(highlight) != true)
                layer.Add(highlight);
        };
        page.TextChanged += (_, _) => ResetMatch();
        var search = PreviewSearch;
        var toolbar = new WrapPanel();
        var layout = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        layout.Children.Add(toolbar);
        layout.Children.Add(status);
        layout.Children.Add(page);
        VariablePreviewHost.Content = layout;

        // Keep the loaded response while editing the selected variable.
        bool pageCurrent = false;
        bool busy = false;
        bool refreshingMatch = false;
        CancellationTokenSource? pageLoad = null;
        VariableRow? selected = null;
        Window? browserWindow = null;
        var browserItem = new MenuItem { Header = "Show in _browser preview", IsCheckable = true };
        void QueueMatch(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(VariableRow.Url) or nameof(VariableRow.PostData) or nameof(VariableRow.RequestFingerprint) or nameof(VariableRow.UseBrowser) or nameof(VariableRow.BrowserDelay))
            {
                selected!.PastedPreviewPage = null;
                pageCurrent = false;
                pageLoad?.Cancel();
                recheck.Stop();
                page.Clear();
                status.Text = "Load the source page or paste response text.";
                return;
            }
            if (args.PropertyName is nameof(VariableRow.Regex) or nameof(VariableRow.RightToLeft) or nameof(VariableRow.RegexMatchIndex)
                or nameof(VariableRow.Start) or nameof(VariableRow.End) or nameof(VariableRow.Type) or nameof(VariableRow.SelectorExpression) or nameof(VariableRow.JsonPathExpression) or nameof(VariableRow.SelectorAttribute))
            {
                ResetMatch();
                recheck.Stop();
                if (page.Text.Length > 0)
                    recheck.Start();
            }
        }
        void SelectionChanged()
        {
            var row = VariableList.SelectedItem as VariableRow;
            if (ReferenceEquals(selected, row))
                return;
            selectionRevision++;
            pageLoad?.Cancel();
            ResetMatch();
            if (selected is not null)
                selected.PropertyChanged -= QueueMatch;
            selected = row;
            if (selected is not null)
                selected.PropertyChanged += QueueMatch;
            recheck.Stop();
            pageCurrent = false;
            if (row?.PastedPreviewPage is { } previous && previous.Url == row.Url && previous.RequestFingerprint == row.RequestFingerprint)
            {
                pageCurrent = true;
                page.Text = previous.Text;
                status.Text = "Using pasted response text.";
                recheck.Start();
            }
            else
            {
                page.Clear();
                status.Text = row is null ? "" : "Load the source page or paste response text.";
            }
            layout.IsEnabled = row is not null;
            ScheduleAutoLoad();
        }
        void StepMatchNumber(int delta)
        {
            if (selected is not { } row) return;
            if (!JobVariables.TryRegexMatchIndex(row.RegexMatchIndex, out var index) || index <= 0)
                row.RegexMatchIndex = "1";
            else
                row.RegexMatchIndex = Math.Clamp((long)index + delta, 1, int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        RegexMatchUp.Click += (_, _) => StepMatchNumber(1);
        RegexMatchDown.Click += (_, _) => StepMatchNumber(-1);
        layout.IsEnabled = false;
        VariableList.SelectionChanged += (_, _) => SelectionChanged();
        SelectionChanged();

        XElement PreviewJob()
        {
            UpdateFields();
            return CreatePreviewJob(new XElement(Job));
        }

        async Task Run(Func<VariableRow, Task> action, bool passiveMatch = false)
        {
            if (busy || passiveMatch && refreshingMatch || selected is not { } row)
                return;
            var startingSelection = selectionRevision;
            if (passiveMatch)
                refreshingMatch = true;
            else
            {
                busy = true;
                toolbar.IsEnabled = false;
                LoadVariablePage.IsEnabled = false;
                GoToPreviewMatch.IsEnabled = false;
            }
            try { await action(row); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                or ArgumentException or OperationCanceledException or TimeoutException or InvalidOperationException or System.Runtime.InteropServices.ExternalException
                or System.ComponentModel.Win32Exception)
            {
                if (ReferenceEquals(selected, row))
                    status.Text = error.Message;
            }
            finally
            {
                if (passiveMatch)
                    refreshingMatch = false;
                else
                {
                    busy = false;
                    toolbar.IsEnabled = true;
                    LoadVariablePage.IsEnabled = true;
                    GoToPreviewMatch.IsEnabled = true;
                }
                if (startingSelection != selectionRevision)
                    ScheduleAutoLoad();
            }
        }

        void SelectText(int start, int length, bool focus = true)
        {
            page.Select(start, length);
            page.ScrollToLine(page.GetLineIndexFromCharacterIndex(start));
            if (focus)
                page.Focus();
        }

        async Task Match(VariableRow row, bool copy, bool navigate = true, bool focus = true)
        {
            ResetMatch();
            if (page.Text.Length == 0 || row.Type == "Textual")
                return;
            var response = page.Text;
            JobVariables.VariableExtraction extraction;
            if (row.Type == "StartEnd")
            {
                if (row.Start.Length == 0 || row.End.Length == 0
                    || JobVariables.TryExtractBetween(row.Variable, response) is not { } delimited)
                {
                    var marker = row.Start.Length == 0 ? -1 : response.IndexOf(row.Start, StringComparison.Ordinal);
                    if (marker >= 0)
                        highlight.Mark(marker + row.Start.Length, 0, row.Start.Length, 0);
                    status.Text = row.Start.Length == 0 || row.End.Length == 0
                        ? "Set both start and end markers."
                        : "Could not find the delimiters.";
                    return;
                }
                extraction = delimited;
            }
            else if (row.Type is "CssSelector" or "JsonPath")
            {
                if (string.IsNullOrWhiteSpace(row.StructuredExpression)) { status.Text = "Enter a selector or JSONPath expression."; return; }
                try
                {
                    var definition = new XElement(row.Variable);
                    var type = row.Type;
                    var expression = row.StructuredExpression;
                    using var client = JobVariables.CreateClient(PreviewJob());
                    expression = await new JobVariables(client, PreviewJob(), _ => { }).ExpandAsync(expression, token, keepUnknown: true);
                    var value = await Task.Run(() => StructuredExtraction.Extract(type, definition, response, expression), token);
                    status.Text = value is null ? "No match." : $"Match ({value.Length:N0} characters)  {value[..Math.Min(value.Length, 120)]}";
                    if (value is not null)
                    {
                        var index = response.IndexOf(value, StringComparison.Ordinal);
                        if (index >= 0 && value.Length > 0) { highlight.Mark(index, value.Length, 0, 0); if (navigate) SelectText(index, value.Length, focus); }
                        if (copy && value.Length > 0) Clipboard.SetText(value);
                    }
                }
                catch (InvalidDataException error) { status.Text = error.Message; }
                return;
            }
            else if (row.Type == "RegularExpression")
            {
                var job = PreviewJob();
                var revision = matchRevision;
                var name = row.Name;
                var definition = new XElement(row.Variable);
                using var client = JobVariables.CreateClient(job);
                var variables = new JobVariables(client, job, _ => { });
                bool IsCurrent() => !token.IsCancellationRequested && revision == matchRevision;
                try
                {
                    var result = await Task.Run(() => variables.ExtractRegexAsync(name, definition, response, token, preview: true), token);
                    if (!IsCurrent())
                        return;
                    if (result is not { } regexMatch)
                    {
                        status.Text = "No match.";
                        return;
                    }
                    extraction = regexMatch;
                }
                catch (InvalidDataException error)
                {
                    if (IsCurrent())
                    {
                        if (error.InnerException is RegexParseException or RegexMatchTimeoutException)
                            VariableRegex.SetCurrentValue(BorderBrushProperty, System.Windows.Media.Brushes.OrangeRed);
                        status.Text = error.Message;
                    }
                    return;
                }
            }
            else
                return;
            var (start, length, prefix, suffix) = extraction;
            highlight.Mark(start, length, prefix, suffix);
            if (navigate && length > 0)
                SelectText(start, length, focus);
            if (copy && length > 0)
                Clipboard.SetText(response.Substring(start, length));
            status.Text = length == 0 ? "Match contains no extracted text."
                : $"Match ({length:N0} characters)  {response.Substring(start, Math.Min(length, 80))}";
        }
        recheck.Tick += async (_, _) =>
        {
            if (busy || refreshingMatch)
                return;
            recheck.Stop();
            await Run(row => Match(row, copy: false, navigate: false), passiveMatch: true);
        };

        async Task Load(VariableRow row, bool focus, bool allowCache = false)
        {
            if (string.IsNullOrWhiteSpace(row.Url))
            {
                status.Text = "Enter a source URL first.";
                return;
            }
            status.Text = "Loading page…";
            pageCurrent = false;
            var job = PreviewJob();
            var (url, settings, fingerprint) = (row.Url, row.RequestSettings, row.RequestFingerprint);
            using var client = JobVariables.CreateClient(job);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            pageLoad = request;
            LoadVariablePage.Content = "_Cancel";
            LoadVariablePage.IsEnabled = true;
            try
            {
                string? diagnostic = null;
                var variables = new JobVariables(client, job, line => diagnostic = line);
                using var pageRequest = await variables.CreatePreviewRequestAsync(url, settings, request.Token);
                var window = browserWindow;
                // A load already sends the request. Never replay a POST or a custom request in the preview.
                var navigation = window is null || window.Tag is true || settings.IsPost || settings.IsCustom
                    ? null : await BrowserVariableRequest.FromAsync(pageRequest, request.Token);
                var browser = JobVariables.UseBrowserForVariable(job, row.Variable, row.Name);
                var delay = browser ? row.BrowserDelay : 0;
                var cache = JobVariables.CacheFetchedPages && pageRequest.Method == HttpMethod.Get;
                var key = (pageRequest.RequestUri!.AbsoluteUri, browser, delay, client.DefaultRequestHeaders.ToString() + pageRequest.Headers.ToString());
                if (!JobVariables.CacheFetchedPages) cachedPages.Clear();
                string? response = null;
                var reused = cache && allowCache && cachedPages.TryGetValue(key, out response);
                if (!reused)
                {
                    cachedPages.Remove(key);
                    response = browser
                        ? await variables.ReadBrowserPageAsync(pageRequest, delay, request.Token)
                        : await variables.ReadPreviewPageAsync(pageRequest, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (cache && JobVariables.CacheFetchedPages)
                    {
                        // Bound the session cache; large pages remain available in the current view.
                        if (response.Length <= 2 * 1024 * 1024)
                        {
                            if (cachedPages.Count >= 12) cachedPages.Remove(cachedPages.Keys.First());
                            cachedPages[key] = response;
                        }
                    }
                }
                request.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(selected, row) || row.Url != url || row.RequestFingerprint != fingerprint)
                    return;
                row.PastedPreviewPage = null;
                pageCurrent = true;
                page.Text = response!;
                status.Text = $"Loaded {response!.Length:N0} characters{(reused ? " (cached)" : "")}." + (!reused && diagnostic is not null ? $" {diagnostic}" : "");
                if (window is not null && ReferenceEquals(window, browserWindow) && navigation is { } target)
                    NavigateBrowser(window, target);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (!token.IsCancellationRequested && ReferenceEquals(selected, row) && row.Url == url && row.RequestFingerprint == fingerprint)
                    status.Text = "Page load canceled.";
                return;
            }
            finally
            {
                pageLoad = null;
                LoadVariablePage.Content = "_Load";
                LoadVariablePage.IsEnabled = false;
            }
            if (row.Type == "RegularExpression" && row.Regex.Length > 0
                || row.Type == "StartEnd" && row.Start.Length > 0 || row.Type is "CssSelector" or "JsonPath" && row.StructuredExpression.Length > 0)
                await Match(row, copy: false, navigate: true, focus);
        }

        void ScheduleAutoLoad()
        {
            if (!VariableList.IsVisible || !VariableList.IsEnabled || selected is not { } row
                || row.Type == "Textual" || string.IsNullOrWhiteSpace(row.Url))
                return;
            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (token.IsCancellationRequested || busy || !ReferenceEquals(selected, row)
                    || !VariableList.IsVisible || !VariableList.IsEnabled)
                    return;
                if (pageCurrent)
                {
                    if (page.Text.Length > 0 && (row.Type == "RegularExpression" && row.Regex.Length > 0
                        || row.Type == "StartEnd" && row.Start.Length > 0 || row.Type is "CssSelector" or "JsonPath" && row.StructuredExpression.Length > 0))
                        await Run(current => Match(current, copy: false, focus: false), passiveMatch: true);
                    return;
                }
                await Run(row => Load(row, focus: false, allowCache: true));
            }, DispatcherPriority.Background);
        }
        EditorTabs.SelectionChanged += (_, args) =>
        {
            if (args.Source == EditorTabs)
                ScheduleAutoLoad();
        };
        Loaded += (_, _) => ScheduleAutoLoad();
        VariableList.IsVisibleChanged += (_, _) => ScheduleAutoLoad();
        VariableList.IsEnabledChanged += (_, _) => ScheduleAutoLoad();

        void FindMatch(int direction)
        {
            if (search.Text.Length == 0) return;
            var result = FindPreviewMatch(page.Text, search.Text, page.SelectionStart, page.SelectionLength, direction);
            if (result < 0) status.Text = "Text not found.";
            else SelectText(result, search.Text.Length);
        }

        navigatePreviewSearch = (direction, origin) =>
        {
            if (search.Text.Length == 0 ||
                !(ContextNavigation.IsInside(search, origin) || ContextNavigation.IsInside(page, origin) ||
                  search.IsKeyboardFocusWithin || page.IsKeyboardFocusWithin))
                return false;
            FindMatch(direction);
            return true;
        };
        void UseMarker(bool start)
        {
            if (selected is not { } row || page.SelectionLength == 0)
                return;
            if (start)
                row.Start = page.SelectedText;
            else
                row.End = page.SelectedText;
            row.Type = "StartEnd";
            status.Text = start ? "Start marker set." : "End marker set.";
        }

        Button AddButton(string label, RoutedEventHandler handler)
        {
            var button = new Button { Content = label };
            button.Click += handler;
            toolbar.Children.Add(button);
            return button;
        }

        LoadVariablePage.Click += async (_, _) =>
        {
            if (pageLoad is { } request)
                request.Cancel();
            else
                await Run(row => Load(row, focus: true));
        };
        FindInPreview.Click += (_, _) => FindMatch(1);
        GoToPreviewMatch.Click += async (_, _) => await Run(row => Match(row, copy: false));
        foreach (var marker in new[] { AddButton("Use as start", (_, _) => UseMarker(start: true)),
                     AddButton("Use as end", (_, _) => UseMarker(start: false)) })
        {
            marker.SetBinding(DataContextProperty, new System.Windows.Data.Binding("SelectedItem") { Source = VariableList });
            var style = new Style(typeof(Button), (Style)FindResource(typeof(Button)));
            style.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
            var startEnd = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(VariableRow.Type)), Value = "StartEnd" };
            startEnd.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
            style.Triggers.Add(startEnd);
            marker.Style = style;
        }
        VariableUrl.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;
            args.Handled = true;
            await Run(row => Load(row, focus: true));
        };
        search.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;
            args.Handled = true;
            FindMatch(1);
        };
        VariableEditorBody.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None)
                return;
            if (args.Key == Key.F2 && selected is not null)
            {
                args.Handled = true;
                VariableName.Focus();
                VariableName.SelectAll();
            }
            else if (args.Key == Key.Enter && VariableList.Items.IsEmpty)
            {
                args.Handled = true;
                AddVariable(VariableList, args);
            }
        };
        var goToMatch = new RoutedCommand("GoToVariableMatch", typeof(JobEditor));
        VariableEditorBody.InputBindings.Add(new KeyBinding(goToMatch, Key.G, ModifierKeys.Control));
        VariableEditorBody.CommandBindings.Add(new CommandBinding(goToMatch, async (_, _) =>
            await Run(row => Match(row, copy: false))));
        page.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control)
                return;
            if (args.Key == Key.F)
            {
                args.Handled = true;
                search.Focus();
                search.SelectAll();
            }
        };

        var menu = new ContextMenu();
        void AddMenu(string label, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = label };
            item.Click += handler;
            menu.Items.Add(item);
        }

        AddMenu("_Copy", async (_, _) => await Run(_ =>
        {
            if (page.SelectionLength > 0)
                Clipboard.SetText(page.SelectedText);
            return Task.CompletedTask;
        }));
        AddMenu("_Paste", async (_, _) => await Run(row =>
        {
            if (Clipboard.ContainsText())
            {
                page.Text = Clipboard.GetText();
                row.PastedPreviewPage = (row.Url, row.RequestFingerprint, page.Text);
                pageCurrent = true;
                status.Text = "Using pasted response text.";
                recheck.Start();
            }
            return Task.CompletedTask;
        }));
        var generateRegex = new MenuItem { Header = "Create _regular expression from selection" };
        generateRegex.Click += async (_, _) => await Run(async row =>
        {
            if (row.Type != "RegularExpression" || page.SelectionLength == 0)
                return;
            var expression = RegexSuggestion.Create(page.Text, page.SelectionStart, page.SelectionLength);
            VariableRegex.Focus();
            VariableRegex.SelectAll();
            VariableRegex.SelectedText = expression;
            row.Regex = expression;
            row.RightToLeft = false;
            await Match(row, copy: false);
        });
        menu.Items.Add(generateRegex);
        AddMenu("Copy _match", async (_, _) => await Run(row => Match(row, copy: true, navigate: false)));
        AddMenu("_Go to match", async (_, _) => await Run(row => Match(row, copy: false)));
        menu.Items.Add(new Separator());
        static void NavigateBrowser(Window window, BrowserVariableRequest request)
        {
            try
            {
                if (window.Content is Microsoft.Web.WebView2.Wpf.WebView2 view)
                    BrowserPageService.NavigateVariable(view, request);
                else ((WebBrowser)window.Content).Navigate(request.Url, null, request.Body,
                    request.Body is null ? null : "Content-Type: application/x-www-form-urlencoded\r\n");
            }
            catch
            {
                window.Close();
                throw;
            }
        }

        browserItem.Click += async (_, _) =>
        {
            if (browserWindow is { } existing)
            {
                existing.Close();
                return;
            }
            browserItem.IsChecked = false;
            await Run(async row =>
            {
                var job = PreviewJob();
                using var client = JobVariables.CreateClient(job);
                var (url, settings, fingerprint) = (row.Url, row.RequestSettings, row.RequestFingerprint);
                using var request = await new JobVariables(client, job, _ => { }).CreatePreviewRequestAsync(url, settings, token);
                var modern = JobVariables.UseBrowserForVariable(job, row.Variable, row.Name);
                if (!modern && settings.IsCustom) throw new InvalidOperationException("Use Load to inspect custom requests, or enable Render with WebView2 for browser preview.");
                var navigation = await BrowserVariableRequest.FromAsync(request, token);
                if (token.IsCancellationRequested || !ReferenceEquals(row, selected) || row.Url != url || row.RequestFingerprint != fingerprint)
                    return;
                if (navigation.IsPost && MessageBox.Show(VariableWindow, "Opening the preview will send this POST request again. Continue?",
                    "Send request", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (modern)
                {
                    var webView = new Microsoft.Web.WebView2.Wpf.WebView2();
                    var modernWindow = new Window { Title = "WebView2 preview", Owner = VariableWindow, Content = webView,
                        Width = 900, Height = 620, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Tag = navigation.Scoped };
                    DialogLayout.RememberSize(modernWindow, "WebView2Preview");
                    modernWindow.Closed += (_, _) => { browserWindow = null; browserItem.IsChecked = false; };
                    browserWindow = modernWindow;
                    modernWindow.Show();
                    try
                    {
                        await BrowserPageService.InitializePreviewAsync(modernWindow, webView);
                        if (!modernWindow.IsVisible) return;
                        webView.CoreWebView2.NavigationStarting += (_, e) =>
                        {
                            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) || !navigation.AllowsNavigation(target))
                            {
                                e.Cancel = true;
                                modernWindow.Title = "WebView2 preview — cross-origin navigation blocked";
                            }
                        };
                        NavigateBrowser(modernWindow, navigation);
                        browserItem.IsChecked = true;
                    }
                    catch { modernWindow.Close(); throw; }
                    return;
                }
                var browser = new WebBrowser();
                var window = new Window { Title = "Browser preview", Owner = VariableWindow, Content = browser,
                    Width = 900, Height = 620, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Tag = navigation.Scoped };
                DialogLayout.RememberSize(window, "BrowserPreview");
                browser.Navigating += (_, args) =>
                {
                    if (args.Uri is { } uri && (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https")))
                        args.Cancel = true;
                };
                window.Closed += (_, _) =>
                {
                    browser.Dispose();
                    browserWindow = null;
                    browserItem.IsChecked = false;
                };
                browserWindow = window;
                window.Show();
                browserItem.IsChecked = true;
                NavigateBrowser(window, navigation);
                if (ReferenceEquals(window, browserWindow))
                    window.Activate();
            });
        };
        menu.Items.Add(browserItem);
        var wrap = new MenuItem { Header = "_Wrap lines", IsCheckable = true };
        wrap.Checked += (_, _) => SetWrap(true);
        wrap.Unchecked += (_, _) => SetWrap(false);
        menu.Items.Add(wrap);
        applyPreviewWrap = enabled => { wrap.IsChecked = enabled; SetWrap(enabled); };
        menu.Opened += (_, _) =>
        {
            var regexMode = selected?.Type == "RegularExpression";
            generateRegex.Visibility = regexMode ? Visibility.Visible : Visibility.Collapsed;
            generateRegex.IsEnabled = regexMode && page.SelectionLength > 0;
        };
        page.ContextMenu = menu;

        void SetWrap(bool enabled)
        {
            page.TextWrapping = enabled ? TextWrapping.Wrap : TextWrapping.NoWrap;
            page.HorizontalScrollBarVisibility = enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            if (viewPreferences is { } settings && settings.WrapVariablePreview != enabled)
            {
                settings.WrapVariablePreview = enabled;
                saveViewPreferences?.Invoke();
            }
        }
    }

    private void EditVariableRequest(object sender, RoutedEventArgs e)
    {
        if (VariableList.SelectedItem is not VariableRow row) return;
        var original = row.RequestSettings;
        var requestUrl = new TextBox { Text = row.Url, Margin = new Thickness(0, 4, 0, 6) };
        requestUrl.ToolTip = "Address to request when resolving this variable.";
        var headers = new ObservableCollection<PostField>(original.Headers.Select(h => new PostField { Name = h.Name, Value = h.Value }));
        var fields = new ObservableCollection<PostField>(JobVariables.ParsePostFields(original.BodyType == "Form" ? original.Body : "")
            .Select(f => new PostField { Name = f.Name, Value = f.Value }));
        DataGrid MakeGrid(string name, ObservableCollection<PostField> source)
        {
            var grid = new DataGrid { Name = name, ItemsSource = source, AutoGenerateColumns = false,
                CanUserAddRows = true, CanUserDeleteRows = true, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var column in new[] { nameof(PostField.Name), nameof(PostField.Value) })
                grid.Columns.Add(new DataGridTextColumn { Header = column, Binding = new System.Windows.Data.Binding(column),
                    Width = new DataGridLength(column == nameof(PostField.Name) ? 1 : 2, DataGridLengthUnitType.Star) });
            return grid;
        }
        var headerGrid = MakeGrid("RequestHeadersGrid", headers);
        headerGrid.ToolTip = "Send one HTTP header per row. Values saved in the job can be exported.";
        var formGrid = MakeGrid("PostFieldsGrid", fields);
        formGrid.ToolTip = "Enter one form field per row for the POST body.";
        var method = new ComboBox { ItemsSource = new[] { "GET", "POST" }, SelectedItem = original.Method, Width = 120 };
        method.ToolTip = "Choose GET to retrieve content or POST to submit a request body.";
        var type = new ComboBox { ItemsSource = new[] { "Form", "JSON", "Raw" }, SelectedItem = original.BodyType, Width = 120 };
        type.ToolTip = "Send form fields, JSON or raw text with the POST request.";
        var raw = new TextBox { Text = original.BodyType == "Form" ? "" : original.Body,
            AcceptsReturn = true, AcceptsTab = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
        raw.ToolTip = "Enter the request body. Variable references are supported.";
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6),
            Text = (row.UseBrowser ? "WebView2 uses its browser session and cookies. " : "") +
                "Headers and body may contain variables. Credentials stored in job definitions may be exported." };
        var actions = new DockPanel { LastChildFill = false };
        var paste = new Button { Content = "Paste cURL...", HorizontalAlignment = HorizontalAlignment.Left };
        paste.ToolTip = "Import request settings from a cURL command. Review any credentials before saving.";
        var copyCurl = new Button { Content = "Copy cURL", HorizontalAlignment = HorizontalAlignment.Left };
        copyCurl.ToolTip = "Copy the request as a cURL command. Check for private values before sharing.";
        var save = new Button { Content = "Apply", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        DockPanel.SetDock(paste, Dock.Left); actions.Children.Add(paste);
        DockPanel.SetDock(copyCurl, Dock.Left); actions.Children.Add(copyCurl);
        DockPanel.SetDock(cancel, Dock.Right); actions.Children.Add(cancel);
        DockPanel.SetDock(save, Dock.Right); actions.Children.Add(save);
        var top = new StackPanel();
        var methodRow = new StackPanel { Orientation = Orientation.Horizontal };
        methodRow.Children.Add(new Label { Content = "Method", Width = 85 }); methodRow.Children.Add(method);
        top.Children.Add(methodRow);
        top.Children.Add(new Label { Content = "Source URL" });
        top.Children.Add(requestUrl);
        top.Children.Add(new Label { Content = "Headers" });
        var bodyPanel = new DockPanel();
        var bodyTop = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 5) };
        bodyTop.Children.Add(new Label { Content = "Body type", Width = 85 }); bodyTop.Children.Add(type);
        DockPanel.SetDock(bodyTop, Dock.Top); bodyPanel.Children.Add(bodyTop);
        var bodyContent = new Grid(); bodyContent.Children.Add(raw); bodyContent.Children.Add(formGrid); bodyPanel.Children.Add(bodyContent);
        var main = new Grid();
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 100 });
        var bodyRow = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
        main.RowDefinitions.Add(bodyRow);
        main.Children.Add(headerGrid); Grid.SetRow(bodyPanel, 1); main.Children.Add(bodyPanel);
        var layout = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(top, Dock.Top); layout.Children.Add(top);
        DockPanel.SetDock(actions, Dock.Bottom); layout.Children.Add(actions);
        DockPanel.SetDock(message, Dock.Bottom); layout.Children.Add(message);
        layout.Children.Add(main);
        var dialog = new Window { Title = "Request settings", Owner = VariableWindow, Width = 650, Height = 530,
            MinWidth = 460, MinHeight = 320, Content = layout, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        DialogLayout.RememberSize(dialog, "VariableRequest");
        void Refresh()
        {
            var post = Equals(method.SelectedItem, "POST");
            bodyPanel.Visibility = post ? Visibility.Visible : Visibility.Collapsed;
            bodyRow.Height = post ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            formGrid.Visibility = Equals(type.SelectedItem, "Form") ? Visibility.Visible : Visibility.Collapsed;
            raw.Visibility = Equals(type.SelectedItem, "Form") ? Visibility.Collapsed : Visibility.Visible;
        }
        method.SelectionChanged += (_, _) => Refresh(); type.SelectionChanged += (_, _) => Refresh(); Refresh();
        bool Commit(DataGrid grid) => grid.CommitEdit(DataGridEditingUnit.Cell, true) && grid.CommitEdit(DataGridEditingUnit.Row, true);
        VariableHttpRequest DraftRequest()
        {
            var bodyType = (string?)type.SelectedItem ?? "Form";
            var body = bodyType == "Form" ? string.Join('&', fields.Select(f =>
                $"{System.Web.HttpUtility.UrlEncode(f.Name)}={System.Web.HttpUtility.UrlEncode(f.Value)}")) : raw.Text;
            return new VariableHttpRequest((string?)method.SelectedItem ?? "GET", bodyType, body,
                headers.Where(h => !string.IsNullOrWhiteSpace(h.Name) || !string.IsNullOrWhiteSpace(h.Value))
                    .Select(h => new RequestHeader(h.Name.Trim(), h.Value)).ToArray());
        }
        copyCurl.Click += (_, _) =>
        {
            if (!Commit(headerGrid) || !Commit(formGrid)) return;
            try
            {
                var copied = CurlRequestImport.Copy(requestUrl.Text, DraftRequest());
                Clipboard.SetText(copied.Command);
                message.Text = "Copied cURL. Paste it into another job's Request dialog. Variables are not expanded. "
                    + (copied.OmittedHeaders > 0 ? $"Omitted {copied.OmittedHeaders} credential headers. " : "")
                    + "Review the URL and body before sharing.";
            }
            catch (InvalidDataException error) { MessageBox.Show(dialog, error.Message, "Cannot copy cURL"); }
            catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(dialog, "The clipboard is unavailable. Try again.", "Cannot copy cURL"); }
        };
        paste.Click += (_, _) =>
        {
            if (!Commit(headerGrid) || !Commit(formGrid)) return;
            var input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
            var import = new Button { Content = "Import", IsDefault = true };
            var close = new Button { Content = "Cancel", IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(import); buttons.Children.Add(close);
            var content = new DockPanel { Margin = new Thickness(12) };
            DockPanel.SetDock(buttons, Dock.Bottom); content.Children.Add(buttons); content.Children.Add(input);
            var prompt = new Window { Title = "Paste cURL", Owner = dialog, ShowInTaskbar = false, Width = 630, Height = 350,
                Content = content, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            import.Click += (_, _) =>
            {
                try
                {
                    var parsed = CurlRequestImport.Parse(input.Text);
                    requestUrl.Text = parsed.Url;
                    method.SelectedItem = parsed.Request.Method; type.SelectedItem = parsed.Request.BodyType;
                    headers.Clear(); foreach (var h in parsed.Request.Headers) headers.Add(new PostField { Name = h.Name, Value = h.Value });
                    fields.Clear(); foreach (var f in JobVariables.ParsePostFields(parsed.Request.BodyType == "Form" ? parsed.Request.Body : ""))
                        fields.Add(new PostField { Name = f.Name, Value = f.Value });
                    raw.Text = parsed.Request.BodyType == "Form" ? "" : parsed.Request.Body;
                    message.Text = "Imported cURL request. "
                        + (parsed.OmittedHeaders > 0 ? $"Omitted {parsed.OmittedHeaders} credential or managed headers. " : "")
                        + "Review the URL and body for temporary tokens before saving.";
                    prompt.DialogResult = true;
                }
                catch (InvalidDataException error) { MessageBox.Show(prompt, error.Message, "Cannot import cURL"); }
            };
            prompt.ShowDialog();
        };
        save.Click += (_, _) =>
        {
            if (!Commit(headerGrid) || !Commit(formGrid)) return;
            var definition = DraftRequest();
            try
            {
                definition.Validate();
                if (definition.Headers.Any(h => VariableHttpRequest.SensitiveHeader(h.Name) && !JobVariables.Placeholder.IsMatch(h.Value))
                    && MessageBox.Show(dialog, "Literal credentials in headers are saved in the job definition and may be included in exports. Use variable references instead where possible. Save anyway?",
                        "Sensitive request headers", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                row.SetRequestSettings(definition);
                row.Url = requestUrl.Text;
                dialog.DialogResult = true;
            }
            catch (InvalidDataException error) { MessageBox.Show(dialog, error.Message, "Invalid request"); }
        };
        dialog.ShowDialog();
    }

    private sealed class PostField
    {
        public PostField() { }
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
    }
}
