using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace Ketarin.Desktop;

public partial class JobEditor
{
    private string? loadedTag;
    private readonly Dictionary<string, XElement> releaseDrafts = new();

    private static string? SelectedKey(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private static void PickKey(ComboBox box, string key) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, key));

    private static bool IsGitHub(string? kind) =>
        kind is GitHubReleaseSource.Kind or GitHubAdditionalSources.Artifacts or GitHubAdditionalSources.RawFile or GitHubAdditionalSources.Archive;

    private string? DownloadKind() =>
        SelectedKey(DownloadSource) == "GitHub" ? SelectedKey(GitHubType) ?? GitHubReleaseSource.Kind : SelectedKey(DownloadSource);

    private GitHubReleaseSource.ReleaseChannel SelectedReleaseChannel() => SelectedKey(GitHubChannel) switch
    {
        "Prerelease" => GitHubReleaseSource.ReleaseChannel.Prerelease,
        "Any" => GitHubReleaseSource.ReleaseChannel.Any,
        _ => GitHubReleaseSource.ReleaseChannel.Stable,
    };
    private static string ReleaseChannelKey(XElement? source) =>
        !string.IsNullOrWhiteSpace((string?)source?.Element("Tag")) ? "Specific" : GitHubReleaseSource.ReadChannel(source).ToString();
    private XElement? ReleaseChannelSetting(bool github)
        => github && SelectedReleaseChannel() != GitHubReleaseSource.ReleaseChannel.Stable
            ? new XElement("Channel", SelectedReleaseChannel().ToString()) : null;

    private void LoadDownloadSource()
    {
        var kind = BackupFile.SourceType(Job);
        PickKey(GitHubType, IsGitHub(kind) ? kind : GitHubReleaseSource.Kind);
        PickKey(DownloadSource, IsGitHub(kind) ? "GitHub" : kind);
        var github = Job.Element(IsGitHub(kind) ? GitHubReleaseSource.Kind : kind);
        var tag = (string?)github?.Element("Tag");
        GitHubRepository.Text = (string?)Job.Element(kind)?.Element("Repository") ?? "";
        PickKey(GitHubChannel, ReleaseChannelKey(github));
        GitHubTag.Text = tag ?? "";
        GitHubAsset.ItemsSource = null;
        GitHubAsset.Text = (string?)github?.Element("Asset") ?? "";
        var artifact = Job.Element(GitHubAdditionalSources.Artifacts);
        GitHubArtifactName.Text = (string?)artifact?.Element("Name") ?? "";
        if (kind == GitHubAdditionalSources.Artifacts)
            LoadArtifactFilterText(artifact);
        var archive = Job.Element(GitHubAdditionalSources.Archive);
        GitHubArchiveRef.Text = (string?)archive?.Element("Ref") ?? "";
        PickKey(GitHubArchiveFormat, (string?)archive?.Element("Format") ?? "zip");
        var raw = Job.Element(GitHubAdditionalSources.RawFile);
        GitHubRawRef.Text = (string?)raw?.Element("Ref") ?? "";
        GitHubRawPath.Text = (string?)raw?.Element("Path") ?? "";
        var dotnet = Job.Element(DotNetReleaseSource.Kind);
        PickKey(DotNetProduct, (string?)dotnet?.Element("Product") ?? "sdk");
        DotNetChannel.Text = (string?)dotnet?.Element("Channel") ?? "";
        PickKey(DotNetArchitecture, (string?)dotnet?.Element("Architecture") ?? "x64");
        PickKey(DotNetFormat, (string?)dotnet?.Element("Format") ?? "exe");
        var sourceForge = Job.Element(SourceForgeSource.Kind);
        SourceForgeProject.Text = (string?)sourceForge?.Element("Project") ?? "";
        SourceForgeFolder.Text = (string?)sourceForge?.Element("Folder") ?? "";
        SourceForgePattern.ItemsSource = null;
        SourceForgePattern.Text = (string?)sourceForge?.Element("Pattern") ?? "";
        SourceForgeFallback.Text = (string?)sourceForge?.Element("Fallback") ?? DownloadUrl.Text;
    }

    private XElement GitHubFileSettings() => new(GitHubAdditionalSources.RawFile,
        new XElement("Repository", GitHubRepository.Text.Trim()), new XElement("Ref", GitHubRawRef.Text.Trim()),
        new XElement("Path", GitHubRawPath.Text.Trim()));

    private XElement GitHubArchiveSettings() => new(GitHubAdditionalSources.Archive,
        new XElement("Repository", GitHubRepository.Text.Trim()), new XElement("Ref", GitHubArchiveRef.Text.Trim()),
        new XElement("Format", SelectedKey(GitHubArchiveFormat) ?? "zip"));

    private XElement? DownloadSourceDraft() => DownloadKind() switch
    {
            GitHubReleaseSource.Kind or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo => new XElement(DownloadKind()!, new XElement("Repository", GitHubRepository.Text.Trim()),
                new XElement("Tag", SelectedKey(GitHubChannel) == "Specific" ? GitHubTag.Text.Trim() : ""),
                new XElement("Asset", GitHubAsset.Text.Trim()), ReleaseChannelSetting(DownloadKind() == GitHubReleaseSource.Kind)),
            GitHubAdditionalSources.Artifacts => GitHubArtifactSettings(),
            GitHubAdditionalSources.Archive => GitHubArchiveSettings(),
            GitHubAdditionalSources.RawFile => GitHubFileSettings(),
            DotNetReleaseSource.Kind => new XElement(DotNetReleaseSource.Kind, new XElement("Product", SelectedKey(DotNetProduct)),
                new XElement("Channel", DotNetChannel.Text.Trim()), new XElement("Architecture", SelectedKey(DotNetArchitecture)),
                new XElement("Format", SelectedKey(DotNetFormat))),
            SourceForgeSource.Kind => new XElement(SourceForgeSource.Kind, new XElement("Project", SourceForgeProject.Text.Trim()),
                new XElement("Folder", SourceForgeFolder.Text.Trim()), new XElement("Pattern", SourceForgePattern.Text.Trim()),
                new XElement("Fallback", SourceForgeFallback.Text.Trim())),
            _ => null,
    };

    private void SaveDownloadSource()
    {
        var kind = DownloadKind();
        if (kind is null) return;
        var previousKind = BackupFile.SourceType(Job);
        var source = DownloadSourceDraft();
        if (previousKind != kind || source is not null && !XNode.DeepEquals(source, Job.Element(kind)))
            Job.Attribute(BackupFile.CurrentVersionAttribute.Namespace + "sourceVersion")?.Remove();
        Job.SetElementValue("SourceType", kind);
        if (source is not null)
        {
            Job.Element(kind)?.Remove();
            Job.Add(source);
        }
    }

    private bool ValidateDownloadSource()
    {
        try
        {
            if (DownloadSourceDraft() is { } source) ValidateSourceDraft(source);
            return true;
        }
        catch (InvalidDataException error)
        {
            EditorTabs.SelectedIndex = 0;
            MessageBox.Show(this, error.Message, Title);
            return false;
        }
    }

    private void ValidateSourceDraft(XElement source, bool requireAsset = true)
    {
        var kind = source.Name.LocalName;
        if (kind is GitHubReleaseSource.Kind or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo
            && SelectedKey(GitHubChannel) == "Specific" && string.IsNullOrWhiteSpace((string?)source.Element("Tag")))
            throw new InvalidDataException("Enter a release tag for this repository.");
        if (kind == DotNetReleaseSource.Kind && (SelectedKey(DotNetProduct) is null || SelectedKey(DotNetArchitecture) is null || SelectedKey(DotNetFormat) is null))
            throw new InvalidDataException("Choose a .NET product, architecture and package type.");
        NativeSourceTemplates.Validate(source, requireAsset);
    }

    private XElement SourcePreviewJob(XElement source)
    {
        var preview = new XElement(Job);
        preview.SetElementValue("SourceType", source.Name.LocalName);
        preview.SetElementValue("Category", Category.Text.Trim());
        preview.Element(source.Name)?.Remove(); preview.Add(new XElement(source));
        preview.Element("Variables")?.Remove();
        preview.Add(new XElement("Variables", variableRows.Select(row => new XElement(row.Item))));
        return CreatePreviewJob(preview);
    }

    private bool SourcePreviewUnchanged(XElement previous, XElement source)
    {
        return DownloadKind() == source.Name.LocalName && XNode.DeepEquals(DownloadSourceDraft(), source)
            && (string?)previous.Element("Category") == Category.Text.Trim()
            && XNode.DeepEquals(previous.Element("Variables"), new XElement("Variables", variableRows.Select(row => new XElement(row.Item))));
    }

    private static bool IsRepositorySource(string? kind) =>
        kind is "GitHub" or ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo;

    private void DownloadSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SourceForgeFields is null)
            return;
        var kind = SelectedKey(DownloadSource);
        if (e.RemovedItems.OfType<ComboBoxItem>().FirstOrDefault()?.Tag is string previous && IsRepositorySource(previous))
            releaseDrafts[previous] = new XElement(previous, new XElement("Repository", GitHubRepository.Text),
                new XElement("Tag", SelectedKey(GitHubChannel) == "Specific" ? GitHubTag.Text : ""), new XElement("Asset", GitHubAsset.Text),
                ReleaseChannelSetting(previous == "GitHub"));
        if (kind is not null && IsRepositorySource(kind))
        {
            var draft = releaseDrafts.GetValueOrDefault(kind) ?? Job?.Element(kind == "GitHub" ? GitHubReleaseSource.Kind : kind);
            var repository = kind == "GitHub" ? (string?)Job?.Element(DownloadKind()!)?.Element("Repository") : null;
            GitHubRepository.Text = (string?)draft?.Element("Repository") ?? repository ?? "";
            GitHubTag.Text = (string?)draft?.Element("Tag") ?? "";
            PickKey(GitHubChannel, ReleaseChannelKey(draft));
            GitHubAsset.ItemsSource = null;
            GitHubAsset.Text = (string?)draft?.Element("Asset") ?? "";
            GitHubAssetStatus.Text = "";
            loadedTag = null;
        }
        GitHubSourceFields.Visibility = IsRepositorySource(kind) ? Visibility.Visible : Visibility.Collapsed;
        LatestRepositoryRelease.Content = kind == "GitHub" ? "Latest stable release" : "Latest release";
        LatestPrerelease.Visibility = LatestAnyRelease.Visibility = kind == "GitHub" ? Visibility.Visible : Visibility.Collapsed;
        if (kind != "GitHub" && SelectedReleaseChannel() != GitHubReleaseSource.ReleaseChannel.Stable)
            PickKey(GitHubChannel, "Stable");
        DotNetSourceFields.Visibility = kind == DotNetReleaseSource.Kind ? Visibility.Visible : Visibility.Collapsed;
        SourceForgeFields.Visibility = kind == SourceForgeSource.Kind ? Visibility.Visible : Visibility.Collapsed;
        UrlSourceFields.Visibility = kind is null or "FixedUrl" ? Visibility.Visible : Visibility.Collapsed;
        RefreshGitHubType();
    }

    private void GitHubTypeChanged(object sender, SelectionChangedEventArgs e) { InvalidateReleaseAssets(); RefreshGitHubType(); }

    private void RefreshGitHubType()
    {
        if (SourceForgeFields is null)
            return;
        var github = SelectedKey(DownloadSource) == "GitHub";
        var kind = DownloadKind();
        GitHubTypeLabel.Visibility = GitHubType.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        GitHubRepositoryLabel.Content = kind == GitHubAdditionalSources.Artifacts ? "Repository or Actions URL" : "Repository URL";
        GitHubReleaseFields.Visibility = kind is GitHubAdditionalSources.Artifacts or GitHubAdditionalSources.RawFile or GitHubAdditionalSources.Archive
            ? Visibility.Collapsed : Visibility.Visible;
        GitHubArtifactFields.Visibility = kind == GitHubAdditionalSources.Artifacts ? Visibility.Visible : Visibility.Collapsed;
        GitHubArchiveFields.Visibility = kind == GitHubAdditionalSources.Archive ? Visibility.Visible : Visibility.Collapsed;
        GitHubRawFields.Visibility = kind == GitHubAdditionalSources.RawFile ? Visibility.Visible : Visibility.Collapsed;
        if (kind == GitHubAdditionalSources.Artifacts)
            RefreshArtifactFilterAddress();
    }

    private void InvalidateReleaseAssets()
    {
        if (GitHubAsset is null || GitHubAssetStatus is null) return;
        var value = GitHubAsset.Text;
        GitHubAsset.IsDropDownOpen = false;
        GitHubAsset.ItemsSource = null;
        GitHubAsset.Text = value;
        GitHubAssetStatus.Text = "";
        loadedTag = null;
    }

    private void GitHubTagChanged(object sender, TextChangedEventArgs e) => InvalidateReleaseAssets();

    private void GitHubChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        InvalidateReleaseAssets();
        if (GitHubTag is not null)
            GitHubTag.Visibility = SelectedKey(GitHubChannel) == "Specific" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SuggestSourceForgePattern(object sender, RoutedEventArgs e)
    {
        var filename = SourceForgePattern.Text.Trim();
        var pattern = VersionSuggestion.SourceForgePattern(filename);
        if (pattern == filename)
        {
            SourceForgeStatus.Text = "No obvious version or date to replace. Enter a pattern with * manually if needed.";
            return;
        }
        SourceForgePattern.Text = pattern;
        SourceForgeStatus.Text = "Review the pattern before saving. Ketarin picks the newest matching file.";
    }

    private async void LoadSourceForgeFiles(object sender, RoutedEventArgs e)
    {
        SourceForgeLoad.IsEnabled = false;
        using var cancellation = new CancellationTokenSource();
        EventHandler close = (_, _) => cancellation.Cancel();
        Closed += close;
        try
        {
            var source = DownloadSourceDraft()!;
            ValidateSourceDraft(source, requireAsset: false);
            var preview = SourcePreviewJob(source);
            var snapshot = new XElement(preview);
            SourceForgeStatus.Text = "Loading project files.";
            using var client = JobVariables.CreateClient(preview);
            var resolver = new JobVariables(client, preview, _ => { }, allowVariableScripts: false);
            var resolved = await resolver.ResolveNativeSourceAsync(source, cancellation.Token, selectionOnly: true);
            var feed = SourceForgeSource.FeedUri((string?)resolved.Element("Project") ?? "", (string?)resolved.Element("Folder") ?? "");
            var files = await SourceForgeSource.ListAsync(client, feed, cancellation.Token);
            if (!SourcePreviewUnchanged(snapshot, source))
                return;
            var pattern = SourceForgePattern.Text;
            SourceForgePattern.ItemsSource = files?.Select(file => file.Name).Distinct(StringComparer.Ordinal).ToArray();
            SourceForgePattern.Text = pattern;
            SourceForgeStatus.Text = files switch
            {
                null => $"The file feed is unavailable: {feed}. SourceForge limits feed checks to every 30 minutes. Use a fallback URL if needed.",
                { Count: 0 } => "No files were listed for this folder.",
                _ => "Choose a filename or enter a pattern. Ketarin picks the newest matching file.",
            };
            if (files is { Count: > 0 })
                SourceForgePattern.IsDropDownOpen = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException
            or ArgumentException or InvalidOperationException or RegexMatchTimeoutException or TimeoutException)
        {
            SourceForgeStatus.Text = error.Message;
        }
        finally
        {
            Closed -= close;
            SourceForgeLoad.IsEnabled = true;
        }
    }

    private async void LoadGitHubAssets(object sender, RoutedEventArgs e)
    {
        GitHubLoadAssets.IsEnabled = false;
        using var cancellation = new CancellationTokenSource();
        EventHandler close = (_, _) => cancellation.Cancel();
        Closed += close;
        try
        {
            var source = DownloadSourceDraft()!;
            ValidateSourceDraft(source, requireAsset: false);
            var kind = DownloadKind();
            var channel = SelectedReleaseChannel();
            GitHubAssetStatus.Text = "Loading release assets.";
            var preview = SourcePreviewJob(source);
            var snapshot = new XElement(preview);
            using var client = JobVariables.CreateClient(preview);
            var resolver = new JobVariables(client, preview, _ => { }, allowVariableScripts: false);
            var resolved = await resolver.ResolveNativeSourceAsync(source, cancellation.Token, selectionOnly: true);
            var repository = (string?)resolved.Element("Repository") ?? "";
            var selectedTag = (string?)resolved.Element("Tag");
            string[] names;
            string? tag;
            if (kind is ForgeReleaseSource.GitLab or ForgeReleaseSource.Forgejo)
            {
                var release = await ForgeReleaseSource.ListAsync(client, kind, ForgeReleaseSource.ApiUri(kind, repository, selectedTag), cancellation.Token);
                names = release.Assets.Select(asset => asset.Name).ToArray();
                tag = release.Tag;
            }
            else
            {
                var actual = GitHubReleaseSource.SelectionUrl(repository, selectedTag);
                var assets = await GitHubReleaseSource.ListAsync(client, actual, cancellation.Token, channel: channel);
                names = assets.Select(GitHubReleaseSource.AssetName).ToArray();
                tag = assets.FirstOrDefault()?.Tag;
            }
            if (!SourcePreviewUnchanged(snapshot, source) || channel != SelectedReleaseChannel())
                return;
            loadedTag = tag;
            var saved = GitHubAsset.Text;
            GitHubAsset.ItemsSource = names;
            GitHubAsset.Text = saved;
            GitHubAssetStatus.Text = names.Length == 0
                ? "No downloadable assets found. Check the repository, tag, or API settings."
                : $"{names.Length} asset(s) in release {tag}. Choose the file to remember.";
            if (names.Length > 0)
                GitHubAsset.IsDropDownOpen = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException
            or ArgumentException or InvalidOperationException or RegexMatchTimeoutException or TimeoutException)
        {
            GitHubAssetStatus.Text = error.Message;
        }
        finally
        {
            Closed -= close;
            GitHubLoadAssets.IsEnabled = true;
        }
    }

    private void SuggestGitHubPattern(object sender, RoutedEventArgs e)
    {
        var filename = GitHubAsset.Text.Trim();
        var tag = loadedTag?.TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(tag) || !Regex.IsMatch(tag, @"\A\d+(?:\.\d+)+")
            || !filename.Contains(tag, StringComparison.Ordinal))
        {
            GitHubAssetStatus.Text = "No version from the loaded release was found in this filename. You can enter a pattern with *.";
            return;
        }
        GitHubAsset.Text = filename.Replace(tag, "*", StringComparison.Ordinal);
        GitHubAssetStatus.Text = "Review the pattern before saving. Ketarin requires exactly one match.";
    }
}
