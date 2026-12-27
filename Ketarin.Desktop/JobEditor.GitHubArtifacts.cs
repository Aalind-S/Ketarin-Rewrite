using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace Ketarin.Desktop;

public partial class JobEditor
{
    private const string AnyRunFilter = "(Any)";
    private string? artifactFilterAddress;

    private void GitHubArtifactAddressChanged(object sender, TextChangedEventArgs e)
    {
        InvalidateReleaseAssets();
        if (GitHubArtifactFeedback is not null && DownloadKind() == GitHubAdditionalSources.Artifacts)
            RefreshArtifactFilterAddress();
    }

    private void RefreshArtifactFilterAddress()
    {
        if (artifactFilterAddress != GitHubRepository.Text.Trim())
            LoadArtifactFilterText(null);
    }

    private XElement ArtifactInput() => new(GitHubAdditionalSources.Artifacts,
        new XElement("Repository", GitHubRepository.Text.Trim()), new XElement("Name", GitHubArtifactName.Text.Trim()));

    private void LoadArtifactFilterText(XElement? saved)
    {
        artifactFilterAddress = GitHubRepository.Text.Trim();
        GitHubArtifactFeedback.Text = "";
        GitHubArtifactWorkflow.ItemsSource = new[] { AnyRunFilter };
        GitHubArtifactBranch.ItemsSource = new[] { AnyRunFilter };
        GitHubArtifactEvent.ItemsSource = new[] { AnyRunFilter, "push", "pull_request", "release", "schedule", "workflow_dispatch" };
        GitHubArtifactStatus.ItemsSource = new[]
        {
            AnyRunFilter, "success", "failure", "completed", "in_progress", "queued", "cancelled", "skipped",
            "timed_out", "action_required", "neutral", "stale", "requested", "waiting", "pending",
        };
        GitHubArtifactName.ItemsSource = null;
        GitHubAdditionalSources.ArtifactSelection? selection = null;
        try { selection = GitHubAdditionalSources.ReadArtifactSelection(saved ?? ArtifactInput(), requireName: false, template: true); }
        catch (InvalidDataException) { }
        GitHubArtifactWorkflow.Text = selection?.Workflow ?? AnyRunFilter;
        GitHubArtifactBranch.Text = selection?.RunFilters.GetValueOrDefault("branch") ?? AnyRunFilter;
        GitHubArtifactEvent.Text = selection?.RunFilters.GetValueOrDefault("event") ?? AnyRunFilter;
        GitHubArtifactStatus.Text = selection?.RunFilters.GetValueOrDefault("status") ?? AnyRunFilter;
    }

    private XElement GitHubArtifactSettings()
    {
        var input = ArtifactInput();
        var pasted = GitHubAdditionalSources.ReadArtifactSelection(input, requireName: false, template: true);
        var filters = new Dictionary<string, string>(pasted.RunFilters, StringComparer.Ordinal);
        SetFilter("branch", GitHubArtifactBranch);
        SetFilter("event", GitHubArtifactEvent);
        SetFilter("status", GitHubArtifactStatus);
        var address = GitHubAdditionalSources.ArtifactTemplateAddress(pasted.Repository, SelectedFilter(GitHubArtifactWorkflow), filters);
        if (Job.Element(GitHubAdditionalSources.Artifacts) is { } original
            && string.Equals((string?)original.Element("Repository"), GitHubRepository.Text.Trim(), StringComparison.Ordinal))
        {
            var saved = GitHubAdditionalSources.ReadArtifactSelection(original, requireName: false, template: true);
            if (address == GitHubAdditionalSources.ArtifactTemplateAddress(saved.Repository, saved.Workflow, saved.RunFilters))
            {
                input = new XElement(original);
                input.SetElementValue("Name", GitHubArtifactName.Text.Trim());
                return input;
            }
        }
        input.SetElementValue("Repository", address);
        return input;

        void SetFilter(string key, ComboBox box)
        {
            if (SelectedFilter(box) is { } value)
                filters[key] = value;
            else
                filters.Remove(key);
        }
    }

    private static string? SelectedFilter(ComboBox box) =>
        box.Text.Trim() is { Length: > 0 } value && value != AnyRunFilter ? value : null;

    private async void LoadGitHubArtifactFilters(object sender, RoutedEventArgs e)
    {
        await LoadArtifactPickerAsync(GitHubLoadFilters, async (client, selection, token) =>
        {
            var choices = await GitHubAdditionalSources.ListArtifactOptionsAsync(client, selection, token);
            return () =>
            {
                SetChoices(GitHubArtifactWorkflow, choices.Workflows.Prepend(AnyRunFilter));
                SetChoices(GitHubArtifactBranch, choices.Branches.Prepend(AnyRunFilter));
                SetChoices(GitHubArtifactEvent, choices.Events.Concat(new[] { "push", "pull_request", "release", "schedule", "workflow_dispatch" })
                    .Distinct(StringComparer.Ordinal).Prepend(AnyRunFilter));
                GitHubArtifactFeedback.Text = "";
            };
        });
    }

    private async void LoadGitHubArtifactNames(object sender, RoutedEventArgs e)
    {
        await LoadArtifactPickerAsync(GitHubLoadArtifactNames, async (client, selection, token) =>
        {
            var names = await GitHubAdditionalSources.ListArtifactNamesAsync(client, selection, token);
            return () =>
            {
                SetChoices(GitHubArtifactName, names);
                GitHubArtifactName.IsDropDownOpen = names.Length > 0;
                GitHubArtifactFeedback.Text = names.Length == 0 ? "No unexpired artifacts found for those filters." : "";
            };
        });
    }

    private void SuggestArtifactPattern(object sender, RoutedEventArgs e)
    {
        var name = GitHubArtifactName.Text.Trim();
        var suggested = VersionSuggestion.ArtifactPattern(name);
        if (suggested == name)
        {
            GitHubArtifactFeedback.Text = "No recognizable version or build number found. You can enter * manually.";
            return;
        }
        GitHubArtifactName.Text = suggested;
        GitHubArtifactFeedback.Text = "Review the pattern before saving. Ketarin requires one matching artifact in the selected run.";
    }

    private static void SetChoices(ComboBox box, IEnumerable<string> choices)
    {
        var text = box.Text;
        box.ItemsSource = choices.ToArray();
        box.Text = text;
    }

    private async Task LoadArtifactPickerAsync(Button button,
        Func<HttpClient, GitHubAdditionalSources.ArtifactSelection, CancellationToken, Task<Action>> load)
    {
        button.IsEnabled = false;
        using var closed = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        EventHandler close = (_, _) => closed.Cancel();
        Closed += close;
        try
        {
            var settings = GitHubArtifactSettings();
            ValidateSourceDraft(settings, requireAsset: false);
            var preview = SourcePreviewJob(settings);
            var snapshot = new XElement(preview);
            GitHubArtifactFeedback.Text = "Loading from GitHub.";
            using var resolverClient = JobVariables.CreateClient(preview);
            var resolver = new JobVariables(resolverClient, preview, _ => { }, allowVariableScripts: false);
            var resolved = await resolver.ResolveNativeSourceAsync(settings, deadline.Token, selectionOnly: true);
            var selection = GitHubAdditionalSources.ReadArtifactSelection(resolved, requireName: false);
            using var client = JobVariables.CreateArtifactPickerClient(preview, selection);
            var show = await load(client, selection, deadline.Token);
            if (!closed.IsCancellationRequested && DownloadKind() == GitHubAdditionalSources.Artifacts
                && SourcePreviewUnchanged(snapshot, settings))
                show();
            else
                GitHubArtifactFeedback.Text = "";
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (OperationCanceledException) { GitHubArtifactFeedback.Text = "GitHub did not respond in time."; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or ArgumentException or InvalidOperationException or TimeoutException)
        {
            GitHubArtifactFeedback.Text = error.Message;
        }
        finally
        {
            Closed -= close;
            button.IsEnabled = true;
        }
    }
}
