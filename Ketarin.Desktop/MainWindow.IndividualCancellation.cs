using System.Windows;
using System.Xml.Linq;

namespace Ketarin.Desktop;

public partial class MainWindow
{
    private IndividualJobRun? individualJobRun;

    private sealed class IndividualJobRun : IDisposable
    {
        private readonly MainWindow owner;
        private readonly Dictionary<XElement, CancellationTokenSource> sources;
        private readonly HashSet<XElement> completed = new();
        internal JobBatchPriority Priority { get; }
        private readonly CancellationToken parent;
        private readonly Action<JobRow>? register;
        private readonly Action<int>? extend;

        public IndividualJobRun(MainWindow owner, IEnumerable<XElement> jobs, CancellationToken parent,
            Action<JobRow>? register = null, Action<int>? extend = null)
        {
            this.owner = owner;
            sources = jobs.Distinct().ToDictionary(job => job, _ => CancellationTokenSource.CreateLinkedTokenSource(parent));
            this.parent = parent;
            this.register = register;
            this.extend = extend;
            Priority = new JobBatchPriority(sources.Keys) { Accepting = register is not null };
            owner.individualJobRun = this;
        }

        public CancellationToken TokenFor(XElement job) => sources[job].Token;

        public bool CanCancel(XElement job) => sources.TryGetValue(job, out var source) &&
            !completed.Contains(job) && !source.IsCancellationRequested;

        public bool CanPrioritize(XElement job) => CanCancel(job) && Priority.CanPrioritize(job);
        public XElement[] Promote(IEnumerable<XElement> jobs) => Priority.Promote(jobs.Where(CanPrioritize));

        public bool CanAppend(JobRow row) => Priority.Accepting && !parent.IsCancellationRequested
            && row.Enabled && row.Xml.Document == owner.backup && !sources.ContainsKey(row.Xml);

        public void Append(JobRow[] selection, JobBatchMode mode)
        {
            var count = 0;
            foreach (var row in selection)
            {
                if (!CanAppend(row) || !Priority.Append(row.Xml, mode)) continue;
                sources.Add(row.Xml, CancellationTokenSource.CreateLinkedTokenSource(parent));
                register!(row);
                row.Report("", JobIndicator.File);
                owner.WriteLog($"{row.Name}: Queued for {mode}.");
                count++;
            }
            if (count > 0) extend!(count);
        }

        public void Complete(XElement job) => owner.Dispatcher.Invoke(() => completed.Add(job));

        public void Cancel(XElement job)
        {
            if (CanCancel(job)) sources[job].Cancel();
        }

        public void Dispose()
        {
            owner.individualJobRun = null;
            foreach (var source in sources.Values) source.Dispose();
        }
    }

    private void PrioritizeSelectedJobs(object sender, RoutedEventArgs e)
    {
        if (displayedSession is { } session) { session.PrioritizeSelectedJobs(sender, e); return; }
        if (individualJobRun is not { } run) return;
        var prioritized = run.Promote(SelectedJobsInSortOrder().Select(row => row.Xml));
        if (prioritized.Length == 0) return;
        foreach (var job in prioritized)
            WriteLog($"{(string?)job.Element("Name") ?? "Job"}: Prioritized in the pending queue.");
    }

    private void CancelSelectedJobs(object sender, RoutedEventArgs e)
    {
        if (individualJobRun is not { } run) return;
        foreach (var row in SelectedJobsInSortOrder().Where(row => run.CanCancel(row.Xml)).ToArray())
        {
            run.Cancel(row.Xml);
            // Queued jobs can wait behind a slow transfer. Dispatched jobs must confirm their outcome.
            if (run.Priority.CanPrioritize(row.Xml))
                row.Report("Canceled", JobIndicator.File);
            WriteLog($"{row.Name}: Cancellation requested.");
        }
    }
}
