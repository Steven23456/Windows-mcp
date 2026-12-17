using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using WindowsMcp.Abstractions;
using WindowsMcp.Startup;

namespace WindowsMcp.Tools;

[McpServerToolType]
public sealed class StartupTools
{
    private readonly IStartupReportService _report;

    public StartupTools(IStartupReportService report) => _report = report;

    [McpServerTool(Title = "Startup report", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Generate a HiJackThis-style boot/persistence report (read-only): Run/RunOnce keys " +
        "(all hives incl. per-user SIDs, with effective enabled state), Startup folders, " +
        "startup-relevant scheduled tasks, auto-start services (and any whose start type is " +
        "unreadable), kernel and file-system drivers whose registry Start value loads them at boot or automatically (or whose start type is unknown), including ones written to the registry but not loaded yet (Drivers; " +
        "in the summary only untrusted, missing or unreadable ones are flagged as [driver]), hosts file, DNS servers, " +
        "Winsock LSP providers, shell extensions, Control Panel applets, accessibility-AT " +
        "hooks, Image File Execution Options, Winlogon hooks, AppInit_DLLs, Active Setup, " +
        "browser proxy and trusted-zone sites. Every file-backed entry carries a catalog-aware " +
        "code-signing trust flag. Processes are excluded unless includeProcesses=true (they " +
        "dominate size). format: summary (default — section counts + only flagged/untrusted/" +
        "missing-target entries, fits inline) | json (full structured) | text (full rendering) | both. " +
        "The summary groups flagged lines by severity: High (untrusted code outside Windows and " +
        "Program Files, or in a user-writable folder under Windows; any untrusted driver, Winlogon, " +
        "AppInit or IFEO Debugger entry), Medium (untrusted under Windows or Program Files; missing " +
        "outside Windows), Low (missing under Windows, [UNREADABLE], [UNVERIFIED: reason]); the JSON " +
        "carries them as Flagged with a Severity each. A COM-handler scheduled task is resolved in " +
        "its principal's own registry context (never this server's HKCU) and reported with " +
        "ComClassId and ComResolution. When the effective handler cannot be established (profile " +
        "not loaded or unreadable, elevated task with a per-user registration, TreatAs redirection, a " +
        "host binary such as rundll32, a per-user variable or relative path, a 32-bit-only local " +
        "server, ...) the task's Trusted and Signer are null and the summary tags it " +
        "[UNVERIFIED: reason] unless a candidate is itself untrusted or missing. For a group " +
        "principal, ComResolution.CheckedProfiles counts only the user profiles that are loaded and " +
        "readable; profiles not loaded are not checked.")]
    public async Task<string> StartupReport(
        [Description("Include the full running-process inventory (large). Default false.")] bool includeProcesses = false,
        [Description("Output format: summary | json | text | both. Default summary.")] string format = "summary",
        CancellationToken ct = default)
    {
        var dto = await _report.BuildAsync(includeProcesses, ct);

        return format.ToLowerInvariant() switch
        {
            "summary" => StartupReportRenderer.RenderSummary(dto),
            "text" => StartupReportRenderer.Render(dto),
            "both" => JsonSerializer.Serialize(dto) + "\n\n" + StartupReportRenderer.Render(dto),
            "json" => JsonSerializer.Serialize(dto),
            _ => throw new ArgumentException($"Unknown format '{format}'; expected summary|json|text|both"),
        };
    }
}
