using System.Runtime.InteropServices;
using NotchPeninsula.Plugins;

namespace Notchy.Hub.Core;

/// <summary>
/// One timer for every module's polling. Wake-ups are coalesced: a job that is almost due runs in the
/// same tick as one that is due, so Gmail and Calendar (say) hit the network together instead of
/// waking the CPU twice. While the session is locked every interval is stretched ×5. A failing job
/// backs off exponentially (up to 16× its interval). A job never overlaps itself.
/// </summary>
internal sealed class Scheduler : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private const int LockedFactor = 5;
    private const int MaxBackoffShift = 4;

    private readonly IPluginHost _host;
    private readonly List<Job> _jobs = new();
    private readonly CancellationTokenSource _cts = new();
    private IDisposable? _timer;

    public Scheduler(IPluginHost host) => _host = host;

    /// <summary>Number of job runs started so far (for diagnostics).</summary>
    public long Runs => Interlocked.Read(ref _runs);
    private long _runs;

    public bool SessionLocked { get; private set; }

    /// <summary>Adds a recurring job; the first run happens on the next tick. Dispose the result to remove it.</summary>
    public IDisposable Add(string name, TimeSpan interval, Func<CancellationToken, Task> work)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        var job = new Job(name, interval, work) { NextDue = DateTime.UtcNow };
        lock (_jobs)
        {
            _jobs.Add(job);
            _timer ??= _host.ScheduleRefresh(Tick, OnTick);
        }
        return new Removal(this, job);
    }

    /// <summary>Asks for a job to run on the next tick (e.g. right after the user saved a token).</summary>
    public void RunSoon(string name)
    {
        lock (_jobs)
            foreach (var j in _jobs)
                if (j.Name == name) j.NextDue = DateTime.UtcNow;
    }

    private void OnTick()
    {
        SessionLocked = IsSessionLocked();
        var now = DateTime.UtcNow;
        List<Job>? due = null;
        lock (_jobs)
        {
            foreach (var j in _jobs)
            {
                if (j.Running) continue;
                // Coalescing window: anything due within the next fifth of its interval (max 30 s) runs now.
                var slack = TimeSpan.FromTicks(Math.Min(j.Interval.Ticks / 5, TimeSpan.FromSeconds(30).Ticks));
                if (now + slack < j.NextDue) continue;
                j.Running = true;
                (due ??= new()).Add(j);
            }
        }
        if (due == null) return;
        foreach (var j in due) _ = RunAsync(j);
    }

    private async Task RunAsync(Job j)
    {
        Interlocked.Increment(ref _runs);
        bool ok = false;
        try
        {
            await j.Work(_cts.Token).ConfigureAwait(false);
            ok = true;
            if (Interlocked.Increment(ref j.Successes) == 1) HubLog.Info($"job {j.Name} first run ok (every {j.Interval.TotalSeconds:0}s)");
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            HubLog.Warn($"job {j.Name} failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_jobs)
            {
                j.Failures = ok ? 0 : Math.Min(j.Failures + 1, MaxBackoffShift);
                long ticks = j.Interval.Ticks << j.Failures;
                if (SessionLocked) ticks *= LockedFactor;
                j.NextDue = DateTime.UtcNow + TimeSpan.FromTicks(ticks);
                j.Running = false;
            }
        }
    }

    private void Remove(Job job)
    {
        lock (_jobs)
        {
            _jobs.Remove(job);
            if (_jobs.Count == 0) { _timer?.Dispose(); _timer = null; }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_jobs) { _jobs.Clear(); _timer?.Dispose(); _timer = null; }
    }

    // The secure desktop (lock screen) is the input desktop while the session is locked;
    // OpenInputDesktop then fails for a normal process.
    private static bool IsSessionLocked()
    {
        IntPtr desk = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
        if (desk == IntPtr.Zero) return true;
        CloseDesktop(desk);
        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    private sealed class Job(string name, TimeSpan interval, Func<CancellationToken, Task> work)
    {
        public string Name { get; } = name;
        public TimeSpan Interval { get; } = interval;
        public Func<CancellationToken, Task> Work { get; } = work;
        public DateTime NextDue;
        public bool Running;
        public int Failures;
        public int Successes;
    }

    private sealed class Removal(Scheduler owner, Job job) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Remove(job); }
    }
}
