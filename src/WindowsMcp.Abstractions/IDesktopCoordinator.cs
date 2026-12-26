using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Abstractions;

/// <summary>
/// P4-A: one desktop interaction at a time. Every tool call that changes focus or the foreground,
/// or injects input, holds a lease for its whole duration; read-only observations never take one.
/// Waiters are granted in arrival order (FIFO). A call that already holds the lease (a
/// <c>sequence</c> step, a tool calling another) gets a nested no-op lease. A queued acquisition
/// honours <paramref name="ct"/> and is bounded (30 s); past the bound it throws a caller-facing
/// <see cref="TimeoutException"/> naming the holder's action, with nothing performed.
/// </summary>
public interface IDesktopCoordinator
{
    /// <param name="action">The acting tool's wire name (<c>click</c>, <c>sequence</c>, ...): the busy message names it.</param>
    ValueTask<DesktopLease> AcquireAsync(string action, CancellationToken ct);
}
