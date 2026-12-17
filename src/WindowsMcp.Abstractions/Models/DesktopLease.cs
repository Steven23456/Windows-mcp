namespace WindowsMcp.Abstractions.Models;

/// <summary>
/// P4-A: the right to act on the desktop, from <c>IDesktopCoordinator.AcquireAsync</c>. Disposing
/// it lets the next queued call act; disposing it a second time does nothing. A nested lease
/// (<see cref="IsNested"/>) releases nothing: the outer lease still holds the desktop.
/// </summary>
public sealed class DesktopLease : IDisposable
{
    private Action? _release;

    /// <param name="action">The acting tool's wire name.</param>
    /// <param name="isNested">True for the no-op lease a call that already holds the desktop gets.</param>
    /// <param name="release">Run once, on the first dispose; null for a nested lease.</param>
    public DesktopLease(string action, bool isNested, Action? release)
    {
        Action = action;
        IsNested = isNested;
        _release = release;
    }

    /// <summary>The acting tool's wire name.</summary>
    public string Action { get; }

    /// <summary>True for a nested no-op lease.</summary>
    public bool IsNested { get; }

    /// <summary>Runs the release once; a second dispose (from any thread) finds nothing to run.</summary>
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
