using System.Diagnostics;
using System.Globalization;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

/// <summary>
/// P4-A: the one desktop interaction coordinator (a singleton, registered in
/// <c>WindowsMcpHost.AddWindowsMcp</c>). Strict FIFO through an explicit queue of
/// <see cref="TaskCompletionSource"/> waiters under a lock (not <see cref="SemaphoreSlim"/>, which
/// does not guarantee release order); ownership carried in an <see cref="AsyncLocal{T}"/> so a call
/// already holding the lease gets a nested no-op lease; a queued wait honours the caller's token
/// and is bounded by <see cref="WaitBound"/>, past which the caller gets a
/// <see cref="TimeoutException"/>: "the desktop is busy with another call (&lt;action&gt;, running
/// for N s); nothing was performed".
/// </summary>
/// <remarks>
/// The ownership mark is set in the CALLER's flow: <see cref="AcquireAsync"/> is not an async
/// method, so the <see cref="AsyncLocal{T}"/> write it makes before it returns stays with the
/// awaiting tool method (an async method's own writes would vanish when it returns). The mark is a
/// <see cref="Hold"/> whose <see cref="Hold.Active"/> flag is cleared on release, so a flow that
/// acquired and released waits like anyone else the next time. Like every
/// <see cref="AsyncLocal{T}"/>, the mark flows into work the holder starts (Task.Run included):
/// such work is treated as part of the holder's call.
/// </remarks>
public sealed class DesktopCoordinator : IDesktopCoordinator
{
    /// <summary>How long a queued acquisition waits before the busy error, in seconds.</summary>
    internal const int WaitBoundSeconds = 30;

    /// <summary>"This flow holds the desktop" for this coordinator; see the remarks.</summary>
    private sealed class Hold
    {
        private volatile bool _active;

        public bool Active { get => _active; set => _active = value; }
    }

    /// <summary>One queued acquisition. Its fields are read and written under <see cref="_gate"/>.</summary>
    private sealed class Waiter(string action, Hold hold)
    {
        public string Action { get; } = action;
        public Hold Hold { get; } = hold;
        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsGranted { get; set; }
        public LinkedListNode<Waiter>? Node { get; set; }
    }

    private readonly AsyncLocal<Hold?> _owner = new();
    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _queue = new();
    private bool _held;
    private string _holderAction = "";
    private long _heldSince;
    private int _acquireCount;

    public DesktopCoordinator() : this(TimeSpan.FromSeconds(WaitBoundSeconds))
    {
    }

    /// <summary>Test seam: a lower wait bound, so the busy error can be reached in milliseconds.</summary>
    internal DesktopCoordinator(TimeSpan waitBound) => WaitBound = waitBound;

    /// <summary>How long a queued acquisition waits before it throws the busy <see cref="TimeoutException"/>.</summary>
    internal TimeSpan WaitBound { get; }

    /// <summary>Test hook: how many outermost (non-nested) leases have been granted, ever.</summary>
    internal int AcquireCount => Volatile.Read(ref _acquireCount);

    /// <summary>
    /// Review F11 test seam: runs with the waiter's action when a queued wait has timed out or been
    /// cancelled, before it takes the lock to leave the queue, so a test can grant it in that instant.
    /// </summary>
    internal Action<string>? OnGivingUp { get; set; }

    /// <summary>Test hook: how many acquisitions are waiting in the queue right now.</summary>
    internal int QueuedCount
    {
        get { lock (_gate) return _queue.Count; }
    }

    public ValueTask<DesktopLease> AcquireAsync(string action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_owner.Value is { Active: true })
            return ValueTask.FromResult(new DesktopLease(action, isNested: true, release: null));

        var hold = new Hold();
        _owner.Value = hold;   // in the caller's flow (see remarks); inactive until granted

        Waiter waiter;
        lock (_gate)
        {
            if (!_held)
            {
                GrantLocked(hold, action);
                return ValueTask.FromResult(LeaseFor(hold, action));
            }
            waiter = new Waiter(action, hold);
            waiter.Node = _queue.AddLast(waiter);
        }
        return new ValueTask<DesktopLease>(WaitAsync(waiter, ct));
    }

    private async Task<DesktopLease> WaitAsync(Waiter waiter, CancellationToken ct)
    {
        try
        {
            await waiter.Granted.Task.WaitAsync(WaitBound, ct).ConfigureAwait(false);
            return LeaseFor(waiter.Hold, waiter.Action);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            OnGivingUp?.Invoke(waiter.Action);

            bool granted;
            string holder;
            long since;
            lock (_gate)
            {
                granted = waiter.IsGranted;
                if (!granted && waiter.Node is { } node)
                {
                    _queue.Remove(node);
                    waiter.Node = null;
                }
                holder = _holderAction;
                since = _heldSince;
            }

            // Review F11: granted in the same instant it gave up. A timeout lost the race to the grant,
            // so the caller has the desktop and acts (the busy message would even name it as its own
            // holder). A cancel is the caller's choice: the lease goes straight on to the next caller.
            if (granted)
            {
                if (ex is TimeoutException) return LeaseFor(waiter.Hold, waiter.Action);
                Release(waiter.Hold);
                throw;
            }

            if (ex is OperationCanceledException) throw;
            int seconds = (int)Stopwatch.GetElapsedTime(since).TotalSeconds;
            throw new TimeoutException(string.Create(CultureInfo.InvariantCulture,
                $"the desktop is busy with another call ({holder}, running for {seconds} s); nothing was performed. " +
                $"Waited {WaitBound.TotalSeconds:0.#} s for it; try again when it has finished."));
        }
    }

    private DesktopLease LeaseFor(Hold hold, string action) => new(action, isNested: false, () => Release(hold));

    /// <summary>Marks <paramref name="hold"/> the owner; the caller holds <see cref="_gate"/>.</summary>
    private void GrantLocked(Hold hold, string action)
    {
        _held = true;
        _holderAction = action;
        _heldSince = Stopwatch.GetTimestamp();
        hold.Active = true;
        _acquireCount++;
    }

    private void Release(Hold hold)
    {
        hold.Active = false;
        Waiter? next = null;
        lock (_gate)
        {
            if (_queue.First is { } first)
            {
                next = first.Value;
                _queue.RemoveFirst();
                next.Node = null;
                next.IsGranted = true;
                GrantLocked(next.Hold, next.Action);
            }
            else
            {
                _held = false;
                _holderAction = "";
            }
        }
        next?.Granted.TrySetResult();
    }
}
