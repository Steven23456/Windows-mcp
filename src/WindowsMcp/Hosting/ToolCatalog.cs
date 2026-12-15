using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace WindowsMcp.Hosting;

/// <summary>
/// S-1: the wire names of every <c>[McpServerTool]</c> in this assembly - what <c>--tools</c> and
/// <c>--exclude-tools</c> are validated against.
/// </summary>
/// <remarks>
/// The name rule is the SDK's: the attribute's <c>Name</c>, else the method name in snake_case.
/// <c>ToolFilterHostTests.Catalog_names_are_exactly_the_names_the_unfiltered_host_registers</c>
/// pins it against the host's own registered collection.
/// </remarks>
internal static class ToolCatalog
{
    private static readonly Lazy<IReadOnlySet<string>> Names = new(Discover);

    public static IReadOnlySet<string> AllNames => Names.Value;

    private static IReadOnlySet<string> Discover() =>
        typeof(ToolCatalog).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.Attr is not null)
            .Select(x => x.Attr!.Name ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(x.Method.Name))
            .ToHashSet(StringComparer.Ordinal);
}
