namespace WindowsMcp.Abstractions.Models;

/// <summary>
/// S-1 / E-10: the wire names of the tools this server serves, as the tool layer sees them
/// (<c>sequence</c> refuses a step naming any other). Null means every tool is served.
/// Registered by the host like <see cref="ScreenshotOptions"/>.
/// </summary>
public sealed record ToolFilterOptions(IReadOnlySet<string>? Served);
