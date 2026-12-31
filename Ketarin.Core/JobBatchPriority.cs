using System.Xml.Linq;

internal enum JobBatchMode { Check, Update, ForceDownload }

// A run-local ordering override. Priority is retained between destination planning and actual
// execution; it never changes the profile's saved order or interrupts a dispatched job.
internal sealed class JobBatchPriority
{
    private readonly object gate = new();
    private readonly HashSet<XElement> membership;
    private readonly HashSet<XElement> waiting;
    private readonly Dictionary<XElement, (long Group, int Position)> ranks = new();
    private readonly Dictionary<XElement, JobBatchMode> modes = new();
    private long revision;
    private long modeRevision;

    internal JobBatchPriority(IEnumerable<XElement> jobs)
    {
        membership = jobs.ToHashSet();
        waiting = new HashSet<XElement>(membership);
    }

    // The desktop dispatcher owns additions and drains them between dispatches.
    private readonly List<XElement> additions = [];
    private TaskCompletionSource added = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool accepting;
    internal bool Accepting
    {
        get { lock (gate) return accepting; }
        set { lock (gate) accepting = value; }
    }
    internal Task Added { get { lock (gate) return added.Task; } }

    // An append can win after Order has observed an empty queue. Either
    // dispatch that addition or close admission before the next append.
    internal bool TryCloseIfEmpty()
    {
        lock (gate)
        {
            if (additions.Count != 0) return false;
            accepting = false;
            return true;
        }
    }

    internal bool Append(XElement job, JobBatchMode mode)
    {
        lock (gate)
        {
            if (!accepting || !membership.Add(job)) return false;
            waiting.Add(job);
            modes[job] = mode;
            additions.Add(job);
            added.TrySetResult();
            return true;
        }
    }

    internal XElement[] TakeAdded()
    {
        lock (gate)
        {
            if (additions.Count == 0) return [];
            var result = additions.ToArray();
            additions.Clear();
            added = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return result;
        }
    }

    internal bool CanPrioritize(XElement job)
    {
        lock (gate) return waiting.Contains(job);
    }

    internal JobBatchMode? ModeFor(XElement job)
    {
        lock (gate) return modes.TryGetValue(job, out var mode) ? mode : null;
    }

    internal long ModeRevision { get { lock (gate) return modeRevision; } }

    internal XElement[] Promote(IEnumerable<XElement> selection, JobBatchMode? mode = null)
    {
        lock (gate)
        {
            var selected = selection.Where(waiting.Contains).Distinct().ToArray();
            if (selected.Length == 0) return selected;
            var group = ++revision;
            for (var i = 0; i < selected.Length; i++)
            {
                ranks[selected[i]] = (group, i);
                if (mode is { } requested && (!modes.TryGetValue(selected[i], out var previous) || previous != requested))
                {
                    modes[selected[i]] = requested;
                    modeRevision++;
                }
            }
            return selected;
        }
    }

    internal void Defer(XElement job)
    {
        lock (gate)
            if (membership.Contains(job)) waiting.Add(job);
    }

    internal IEnumerable<T> Order<T>(IEnumerable<T> jobs, Func<T, XElement> definition, bool dispatch, Func<T[]>? append = null)
    {
        var remaining = new Queue<T>(jobs);
        long appliedRevision = 0;
        while (true)
        {
            T next;
            lock (gate)
            {
                if (append is not null)
                {
                    var extra = append();
                    if (extra.Length != 0)
                    {
                        foreach (var item in extra) remaining.Enqueue(item);
                        appliedRevision = 0;
                    }
                }
                if (remaining.Count == 0) yield break;
                // Rebuild only after an actual user priority change. Normal dispatch is O(1).
                if (appliedRevision != revision)
                {
                    remaining = new Queue<T>(remaining
                        .Select(item => (Item: item, Rank: ranks.GetValueOrDefault(definition(item))))
                        .OrderByDescending(item => item.Rank.Group).ThenBy(item => item.Rank.Position)
                        .Select(item => item.Item));
                    appliedRevision = revision;
                }
                next = remaining.Dequeue();
                if (dispatch) waiting.Remove(definition(next));
            }
            yield return next;
        }
    }
}
