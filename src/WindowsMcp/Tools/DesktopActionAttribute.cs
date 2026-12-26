namespace WindowsMcp.Tools;

/// <summary>
/// P4-A: marks an <c>[McpServerTool]</c> method that changes focus or the foreground, or injects
/// input, and therefore holds an <c>IDesktopCoordinator</c> lease for its whole call. A method
/// without it is an observation and never takes the lease. <c>DesktopCoordinatorTests</c> pins the
/// marked set against the plan's two lists and proves the marked methods really acquire.
/// </summary>
/// <param name="actions">
/// For a tool whose <c>action</c> parameter decides (<c>window</c>, <c>clipboard</c>): the action
/// values that take the lease. Empty = every call takes it.
/// </param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
internal sealed class DesktopActionAttribute(params string[] actions) : Attribute
{
    /// <summary>The action values that take the lease; empty = every call.</summary>
    public IReadOnlyList<string> Actions { get; } = actions;
}
