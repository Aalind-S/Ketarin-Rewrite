using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    private IReadOnlyList<string> ApiKeys(string service)
    {
        var tokens = new List<string>();
        foreach (var value in preferences.ApiTokens.GetValueOrDefault(service) ?? [])
        {
            try
            {
                var token = DesktopProxy.Unprotect(value);
                if (token.Length != 0)
                    tokens.Add(token);
            }
            catch (Exception error) when (error is CryptographicException or FormatException) { }
        }
        return tokens;
    }

    private Func<Dictionary<string, string[]>> AddApiSettings(StackPanel panel)
    {
        var provider = new ComboBox { ItemsSource = new[] { "Forgejo", "GitHub", "GitLab" },
            MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
        provider.ToolTip = "Choose the service whose API credentials you want to manage.";
        var servers = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
        servers.ToolTip = "Choose the host these credentials apply to, including self-hosted servers.";
        var serverLabel = new Label { Content = "Server", Target = servers };
        panel.Children.Add(new Label { Content = "Service", Target = provider });
        panel.Children.Add(provider);
        panel.Children.Add(serverLabel);
        panel.Children.Add(servers);
        var pages = new Dictionary<string, (StackPanel Page, Func<string[]> Read)>();
        var host = new StackPanel();
        panel.Children.Add(host);
        var selected = new Dictionary<string, string>
        {
            [ForgeReleaseSource.Forgejo] = "https://codeberg.org",
            [ForgeReleaseSource.GitLab] = "https://gitlab.com"
        };
        var origins = selected.ToDictionary(pair => pair.Key, pair =>
            new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { pair.Value });
        string Kind() => provider.SelectedIndex switch
        {
            0 => ForgeReleaseSource.Forgejo,
            2 => ForgeReleaseSource.GitLab,
            _ => "GitHub"
        };
        void Register(string kind, string origin)
        {
            var key = kind == "GitHub" ? kind : ForgeReleaseSource.ServiceKey(kind, new Uri(origin));
            if (pages.ContainsKey(key)) return;
            if (kind != "GitHub") origins[kind].Add(origin);
            var name = kind == ForgeReleaseSource.Forgejo ? "Forgejo" : kind == ForgeReleaseSource.GitLab ? "GitLab" : "GitHub";
            var page = new StackPanel { Visibility = Visibility.Collapsed };
            host.Children.Add(page);
            pages.Add(key, (page, AddTokenList(page, key, kind, name, origin)));
        }
        Register("GitHub", "https://api.github.com");
        foreach (var pair in selected) Register(pair.Key, pair.Value);
        foreach (var key in preferences.ApiTokens.Keys)
        {
            var parts = key.Split('|', 2);
            if (parts.Length == 2 && origins.ContainsKey(parts[0]) && ValidOrigin(parts[1], out var origin))
                Register(parts[0], origin);
        }
        const string addServer = "Add self-hosted server…";
        var extra = new WrapPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var address = new TextBox { MinWidth = 190, ToolTip = "https://git.example.org" };
        var add = new Button { Content = "Add server", ToolTip = "Register this server for the selected service." };
        extra.Children.Add(new Label { Content = "HTTPS server", Target = address });
        extra.Children.Add(address);
        extra.Children.Add(add);
        panel.Children.Add(extra);
        panel.Children.Add(hint);
        void ShowServer()
        {
            var kind = Kind();
            var origin = servers.SelectedItem as string;
            var creating = kind != "GitHub" && origin == addServer;
            extra.Visibility = creating ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = "";
            string? key = kind == "GitHub" ? kind : null;
            if (kind != "GitHub" && origin is not null && !creating)
            {
                selected[kind] = origin;
                key = ForgeReleaseSource.ServiceKey(kind, new Uri(origin));
            }
            foreach (var pair in pages)
                pair.Value.Page.Visibility = pair.Key == key ? Visibility.Visible : Visibility.Collapsed;
        }
        void RefreshServers()
        {
            var kind = Kind();
            var github = kind == "GitHub";
            servers.Visibility = serverLabel.Visibility = github ? Visibility.Collapsed : Visibility.Visible;
            address.Clear();
            servers.ItemsSource = github ? null : origins[kind].Append(addServer).ToArray();
            if (!github) servers.SelectedItem = selected[kind];
            ShowServer();
        }
        provider.SelectionChanged += (_, _) => RefreshServers();
        servers.SelectionChanged += (_, _) => ShowServer();
        provider.SelectedIndex = 1;
        static bool ValidOrigin(string value, out string origin)
        {
            origin = "";
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return false;
            origin = uri.GetLeftPart(UriPartial.Authority);
            return true;
        }
        add.Click += (_, _) =>
        {
            if (!ValidOrigin(address.Text, out var origin))
            { hint.Text = "Enter an HTTPS server address without a repository path, credentials or query."; return; }
            var kind = Kind();
            Register(kind, origin);
            selected[kind] = origin;
            RefreshServers();
        };
        return () =>
        {
            var result = new Dictionary<string, string[]>(preferences.ApiTokens, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, entry) in pages)
            {
                var values = entry.Read();
                if (values.Length == 0 && (key == "GitHub" || key == "ForgejoRelease|https://codeberg.org" || key == "GitLabRelease|https://gitlab.com")) result.Remove(key);
                else result[key] = values;
            }
            return result;
        };
    }

    private Func<string[]> AddTokenList(StackPanel panel, string service, string kind, string name, string origin)
    {
        panel.Children.Add(new TextBlock { Text = origin, Margin = new Thickness(0, 4, 0, 12) });
        var summary = new TextBlock { Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(summary);
        var list = new StackPanel();
        panel.Children.Add(list);
        void RefreshSummary()
        {
            var saved = 0;
            var number = 0;
            foreach (var row in list.Children.OfType<DockPanel>())
            {
                number++;
                var input = row.Children.OfType<PasswordBox>().Single();
                var stored = input.Tag is string;
                if (stored)
                    saved++;
                var status = stored
                    ? input.Visibility == Visibility.Collapsed ? "Saved" : "Replacement pending"
                    : "New";
                row.Children.OfType<TextBlock>().First().Text = $"Token {number} · {status}";
            }
            summary.Text = saved switch
            {
                0 => "No saved tokens. Public releases can use anonymous requests.",
                1 => "1 saved token.",
                _ => $"{saved} saved tokens. Ketarin tries them in order.",
            };
        }
        void Add(string? stored = null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            var remove = new Button { Content = "Remove" };
            remove.ToolTip = "Remove this token from Ketarin. It remains valid at the provider.";
            var replace = new Button { Content = "Replace", Visibility = stored is null ? Visibility.Collapsed : Visibility.Visible };
            replace.ToolTip = "Enter a new access token in place of the stored one.";
            var test = new Button { Content = "Test" };
            test.ToolTip = "Contact the selected server to check whether it accepts this token.";
            actions.Children.Add(test);
            actions.Children.Add(replace);
            actions.Children.Add(remove);
            var state = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            var token = new PasswordBox { Tag = stored, Visibility = stored is null ? Visibility.Visible : Visibility.Collapsed };
            token.ToolTip = "Use an access token for this host with only the permissions needed by your jobs.";
            System.Windows.Automation.AutomationProperties.SetName(token, $"{name} personal access token");
            DockPanel.SetDock(state, Dock.Top);
            DockPanel.SetDock(actions, Dock.Bottom);
            DockPanel.SetDock(result, Dock.Bottom);
            row.Children.Add(state);
            row.Children.Add(actions);
            row.Children.Add(result);
            row.Children.Add(token);
            replace.Click += (_, _) =>
            {
                result.Text = "";
                token.Visibility = Visibility.Visible;
                RefreshSummary();
                token.Focus();
            };
            token.PasswordChanged += (_, _) => result.Text = "";
            remove.Click += (_, _) =>
            {
                list.Children.Remove(row);
                RefreshSummary();
            };
            test.Click += async (_, _) =>
            {
                test.IsEnabled = false;
                result.Text = $"Testing with {name}…";
                try
                {
                    var value = ReadTokenInput(token, name);
                    if (value.Length == 0)
                        value = DesktopProxy.Unprotect(stored);
                    result.Text = value.Length == 0 ? "Enter a token to test." : await TestApiTokenAsync(value, kind, name, origin);
                }
                catch (Exception error) when (error is System.IO.InvalidDataException or CryptographicException or FormatException)
                {
                    result.Text = error is System.IO.InvalidDataException
                        ? error.Message : "Windows could not read this saved token. Replace it and click OK.";
                }
                finally { test.IsEnabled = true; }
            };
            list.Children.Add(row);
            RefreshSummary();
            if (stored is null)
                token.Focus();
        }
        foreach (var token in preferences.ApiTokens.GetValueOrDefault(service) ?? [])
            Add(token);
        var add = new Button { Content = $"Add {name} token", ToolTip = "Add another access token for this host.", HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => Add();
        panel.Children.Add(add);
        panel.Children.Add(new TextBlock { Text = "Click OK to save token changes.", Margin = new Thickness(0, 6, 0, 0) });
        RefreshSummary();
        return () => list.Children.OfType<DockPanel>().Select(row =>
        {
            var box = row.Children.OfType<PasswordBox>().Single();
            var token = ReadTokenInput(box, name);
            try { return token.Length == 0 ? box.Tag as string : DesktopProxy.ProtectPassword(token); }
            catch (CryptographicException error)
            {
                throw new System.IO.InvalidDataException($"Windows could not encrypt the {name} token.", error);
            }
        }).OfType<string>().ToArray();
    }

    private static string ReadTokenInput(PasswordBox box, string name)
    {
        var token = box.Password.Trim();
        if (token.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_' && (name == "GitHub" || character is not ('-' or '.' or '~' or '='))))
            throw new System.IO.InvalidDataException($"Enter a valid {name} token without spaces.");
        return token;
    }

    private static async Task<string> TestApiTokenAsync(string token, string kind, string name, string origin)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + (kind switch
        {
            ForgeReleaseSource.Forgejo => "/api/v1/user",
            ForgeReleaseSource.GitLab => "/api/v4/user",
            _ => "/user"
        }));
        request.Headers.UserAgent.ParseAdd("Ketarin-Rewrite/0.1");
        request.Headers.Accept.ParseAdd(kind == "GitHub" ? "application/vnd.github+json" : "application/json");
        request.Headers.Authorization = ForgeReleaseSource.Authorization(kind, token);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                return $"{name} returned HTTP {(int)response.StatusCode}." + DownloadRequest.ApiHint(response);
            return response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
                && int.TryParse(remaining.FirstOrDefault(), out var count)
                ? $"Token accepted. {count:N0} API requests remaining." : "Token accepted.";
        }
        catch (HttpRequestException) { return $"Could not reach the {name} API."; }
        catch (OperationCanceledException) { return $"The {name} API did not respond in time."; }
    }

    private void EnableGitHubReleases(object sender, RoutedEventArgs args)
    {
        if (operation is not null)
            return;
        var selection = Jobs.SelectedItems.OfType<JobRow>().ToArray();
        var source = selection.Length == 0 ? JobsInSortOrder() : selection;
        var candidates = source.Where(row => !GitHubReleaseSource.Enabled(row.Xml)
            && BackupFile.SourceType(row.Xml) == "FixedUrl"
            && TryFindGitHubUrl(row.Xml)).ToArray();
        if (candidates.Length == 0)
        {
            Status.Text = "No additional GitHub release URLs could be recognized.";
            return;
        }
        if (MessageBox.Show(UiOwner, $"Enable GitHub Releases API for {candidates.Length} job(s)?",
            "GitHub release jobs", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        TryAction(() =>
        {
            foreach (var row in candidates)
            {
                row.Xml.SetElementValue(GitHubReleaseSource.Setting, true);
                row.RefreshDefinition();
            }
            SetDirty();
            Status.Text = $"Enabled GitHub Releases API for {candidates.Length} job(s).";
        });
    }

    private static bool TryFindGitHubUrl(XElement job)
    {
        var url = ((string?)job.Element("FixedDownloadUrl") ?? "").Trim();
        for (var depth = 0; depth < 8; depth++)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && GitHubReleaseSource.TryParse(uri, out _, out _, out _, out _))
                return true;
            var match = JobVariables.Placeholder.Match(url);
            if (!match.Success || match.Value != url || match.Groups[2].Success)
                return false;
            var variable = job.Element("Variables")?.Elements("item")
                .FirstOrDefault(item => SharedVariables.Name(item) == match.Groups[1].Value)?.Element("value")?.Element("UrlVariable");
            var text = (string?)variable?.Element("TextualContent");
            if (text is null || (string?)variable?.Element("VariableType") is not (null or "Textual"))
                return false;
            url = text.Trim();
        }
        return false;
    }
}
