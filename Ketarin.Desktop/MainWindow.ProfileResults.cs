using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using System.Windows.Data;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    // Another session can edit a job without changing its GUID while the profile
    // is evicted. Keep a digest of the saved job instead of retaining its XML.
    private readonly record struct SavedResult(JobRow.ResultSnapshot Snapshot, byte[] Digest);

    private static byte[] JobDigest(JobRow row) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(row.Xml.ToString(SaveOptions.DisableFormatting)));

    private readonly Dictionary<string, Dictionary<Guid, SavedResult>> profileResults = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<(Guid Id, JobRow Row)> UniqueResultRows()
    {
        if (Jobs.ItemsSource is not ListCollectionView view) yield break;
        foreach (var group in view.SourceCollection.Cast<JobRow>()
            .Select(row => (Id: Guid.TryParse((string?)row.Xml.Attribute("Guid"), out var id) ? id : Guid.Empty, Row: row))
            .Where(item => item.Id != Guid.Empty).GroupBy(item => item.Id))
            if (group.Count() == 1) yield return group.First();
    }

    private void SaveProfileResults()
    {
        if (backupPath is not { } path) return;
        var results = new Dictionary<Guid, SavedResult>();
        foreach (var (id, row) in UniqueResultRows())
            if (row.CaptureResult() is { } result) results.Add(id, new SavedResult(result, JobDigest(row)));
        UiOwner.profileResults[path] = results;
    }

    private void RestoreProfileResults()
    {
        if (backupPath is not { } path || !UiOwner.profileResults.TryGetValue(path, out var results)) return;
        foreach (var (id, row) in UniqueResultRows())
            if (results.TryGetValue(id, out var result) && result.Digest.AsSpan().SequenceEqual(JobDigest(row)))
                row.RestoreResult(result.Snapshot);
    }
}
