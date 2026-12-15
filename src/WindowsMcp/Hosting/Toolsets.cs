namespace WindowsMcp.Hosting;

/// <summary>
/// E-10: the named toolsets <c>--toolset</c> expands (docs/design/S-1-E-10-tool-filtering.md, "Sets").
/// A tool may be in several sets; <c>ToolsetsTests</c> asserts every tool is in at least one, every
/// member is a real tool, and <c>ui</c> shares nothing with <c>forensics</c>.
/// </summary>
internal static class Toolsets
{
    /// <summary>Set name (canonical, lower-case) to the wire names of its tools.</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> Sets { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["ui"] = Set(
                "snapshot", "click", "drag", "hover", "key", "shortcut", "type", "scroll", "focus",
                "get_state", "get_element", "get_text", "get_table", "find_element", "assert_element",
                "interact_element", "multi_select", "multi_edit", "wait", "wait_for", "switch_to_window",
                "window", "multi_monitor", "screenshot", "ocr", "clipboard", "file_dialog", "notification",
                "launch", "audio", "sequence"),
            ["files"] = Set(
                "file_read", "file_write", "file_edit", "file_manage", "file_search", "file_info",
                "file_hash", "file_streams", "archive"),
            ["admin"] = Set(
                "process", "process_inspect", "start_process", "powershell", "job", "system_info",
                "wmi_query", "env", "power_action", "service", "scheduled_task", "registry_get",
                "registry_set", "registry_delete", "network", "firewall", "http_request", "scrape",
                "disk_inspect", "storage_health", "reliability", "event_log", "driver_list"),
            ["forensics"] = Set(
                "startup_report", "security_audit", "defender_status", "verify_signature", "cert_store",
                "integrity", "fs_changes", "watch", "event_log", "reliability", "driver_list",
                "process_inspect", "file_hash", "file_streams", "file_info", "registry_get", "disk_inspect"),
        };

    private static IReadOnlySet<string> Set(params string[] names) => names.ToHashSet(StringComparer.Ordinal);
}
