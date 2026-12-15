using System.Globalization;
using System.Net;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Hosting;

/// <summary>Which MCP transport the process serves.</summary>
internal enum TransportKind
{
    /// <summary>JSON-RPC over stdin/stdout — the default, and what an MCP host that spawns the exe expects.</summary>
    Stdio,

    /// <summary>Streamable HTTP (optionally HTTPS) on a TCP port — for clients on other machines.</summary>
    Http,
}

/// <summary>
/// A bad command line. The message is user-facing; <see cref="Program"/> prints it followed by
/// <see cref="ServerOptions.Usage"/> and exits with code 2.
/// </summary>
internal sealed class OptionsException(string message) : Exception(message);

/// <summary>
/// Process-level options from the command line, with <c>WINDOWSMCP_*</c> environment fallbacks
/// (command line wins). Pure — no I/O — so the parser is unit-tested exhaustively.
/// </summary>
/// <remarks>
/// With no arguments the result is <see cref="Stdio"/>, exactly what the plugin's <c>.mcp.json</c>
/// (<c>"args": []</c>) launches. In stdio mode the HTTP-only environment variables are ignored
/// rather than rejected, so a globally exported <c>WINDOWSMCP_API_KEY</c> can't break the
/// stdio plugin on the same box; the HTTP-only <b>flags</b>, however, are an error without
/// <c>--transport http</c> because a typed flag that silently does nothing is a trap.
/// </remarks>
internal sealed record ServerOptions(
    TransportKind Transport,
    string BindAddress,
    int Port,
    string? CertThumbprint,
    string? ApiKey,
    bool ShowHelp = false,
    // A-9: process-wide multiplier on every screenshot's own 'scale' argument, [0.1, 1.0].
    double ScreenshotScale = 1.0,
    // A-4: the element budget snapshot/get_state use when a call names none; at least 1.
    int MaxTreeElements = 500,
    // A-14: the post-capture glow (on by default under both transports; one switch).
    bool Flash = true,
    // A-14: per-stage timings on snapshot/screenshot results, logged to stderr.
    bool ProfileSnapshot = false,
    // A-10: which capture backend every screenshot uses unless the call names its own: auto|gdi|wgc.
    string ScreenshotBackend = "auto",
    // S-11: the "AI is in control" indicator (on by default under both transports; one switch).
    bool ControlIndicator = true)
{
    // S-11: the takeover combination (--control-hotkey / WINDOWSMCP_CONTROL_HOTKEY). Not positional:
    // a record parameter's default must be a constant.
    public HotkeyChord ControlHotkey { get; init; } = HotkeyChord.Default;

    // S-1: --tools / WINDOWSMCP_TOOLS, canonical (wire name, lower-case) and de-duplicated; null when not given.
    public IReadOnlyList<string>? Tools { get; init; }

    // S-1: --exclude-tools / WINDOWSMCP_EXCLUDE_TOOLS, canonical and de-duplicated; null when not given.
    public IReadOnlyList<string>? ExcludeTools { get; init; }

    // E-10: --toolset / WINDOWSMCP_TOOLSET set names, canonical and de-duplicated; null when not given.
    public IReadOnlyList<string>? Toolsets { get; init; }

    /// <summary>
    /// S-1 review F1: true when the filter came from the <c>WINDOWSMCP_*</c> variables. The command
    /// line owns the filter as a unit, so all three options share one source.
    /// </summary>
    public bool ToolFilterFromEnvironment { get; init; }

    /// <summary>True when any of the three filter options was given.</summary>
    public bool IsToolFiltered => Tools is not null || ExcludeTools is not null || Toolsets is not null;

    /// <summary>
    /// S-1/E-10: the wire names this server serves - every tool when no filter option was given,
    /// else (members of --toolset ∪ --tools, or every tool when neither) − --exclude-tools.
    /// Computed, not stored, so record equality with <see cref="Stdio"/> still holds.
    /// </summary>
    public IReadOnlySet<string> ServedTools => ComputeServed(Tools, Toolsets, ExcludeTools);

    /// <summary>
    /// S-1 rule 8: the one stderr line logged when a filter is active - how many of the tools are
    /// served and which options chose them; null when no filter option was given.
    /// </summary>
    public string? ToolFilterSummary()
    {
        if (!IsToolFiltered) return null;
        return $"tool filter: serving {ServedTools.Count} of {ToolCatalog.AllNames.Count} tools " +
               $"(chosen by {string.Join(", ", FilterOptionNames(Tools, Toolsets, ExcludeTools, ToolFilterFromEnvironment))}).";
    }

    private static HashSet<string> ComputeServed(
        IReadOnlyList<string>? tools, IReadOnlyList<string>? toolsets, IReadOnlyList<string>? exclude)
    {
        var served = tools is null && toolsets is null
            ? new HashSet<string>(ToolCatalog.AllNames, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in toolsets ?? [])
            served.UnionWith(Hosting.Toolsets.Sets[set]);
        served.UnionWith(tools ?? []);
        served.ExceptWith(exclude ?? []);
        return served;
    }

    private static IEnumerable<string> FilterOptionNames(
        IReadOnlyList<string>? tools, IReadOnlyList<string>? toolsets, IReadOnlyList<string>? exclude, bool fromEnvironment)
    {
        if (tools is not null) yield return SourceLabel("tools", fromEnvironment);
        if (toolsets is not null) yield return SourceLabel("toolset", fromEnvironment);
        if (exclude is not null) yield return SourceLabel("exclude-tools", fromEnvironment);
    }

    /// <summary>How a refusal or the summary names an option: its flag, or its environment variable.</summary>
    private static string SourceLabel(string option, bool fromEnvironment) =>
        fromEnvironment ? EnvPrefix + option.ToUpperInvariant().Replace('-', '_') : "--" + option;

    /// <summary>
    /// A comma list: entries trimmed, matched case-insensitively against <paramref name="valid"/>
    /// and stored canonical (lower-case), a repeat kept once. Null (unset) stays null.
    /// </summary>
    /// <exception cref="OptionsException">An empty entry, or any name not in <paramref name="valid"/>.</exception>
    private static IReadOnlyList<string>? ParseNameList(string? raw, string label, IEnumerable<string> valid, string validKind)
    {
        if (raw is null) return null;

        var validSet = valid.ToHashSet(StringComparer.Ordinal);
        var names = new List<string>();
        var unknown = new List<string>();
        foreach (var entry in raw.Split(','))
        {
            var name = entry.Trim();
            if (name.Length == 0)
                throw new OptionsException(
                    $"Invalid {label} '{raw}': it has an empty entry (a doubled, leading or trailing comma, or a blank name).");
            var canonical = name.ToLowerInvariant();
            if (!validSet.Contains(canonical))
            {
                if (!unknown.Contains(name, StringComparer.OrdinalIgnoreCase)) unknown.Add(name);
            }
            else if (!names.Contains(canonical))
            {
                names.Add(canonical);
            }
        }

        if (unknown.Count > 0)
            throw new OptionsException(
                $"Unknown {validKind} in {label}: {string.Join(", ", unknown)}. " +
                $"Valid {validKind}s: {string.Join(", ", validSet.Order(StringComparer.Ordinal))}.");
        return names;
    }

    public const int DefaultPort = 8765;
    public const string DefaultBind = "0.0.0.0";
    public const int MinApiKeyLength = 16;
    public const string EnvPrefix = "WINDOWSMCP_";

    /// <summary>The no-argument configuration: plain stdio.</summary>
    public static ServerOptions Stdio { get; } = new(TransportKind.Stdio, DefaultBind, DefaultPort, null, null);

    public bool IsHttp => Transport == TransportKind.Http;
    public bool UseTls => CertThumbprint is not null;
    public string Scheme => UseTls ? "https" : "http";

    /// <summary>True when the bind address only accepts connections from this machine (127.0.0.0/8, ::1).</summary>
    public bool IsLoopback => IPAddress.TryParse(BindAddress, out var ip) && IPAddress.IsLoopback(ip);

    private static readonly string[] HttpOnlyOptions = ["port", "bind", "cert-thumbprint", "api-key"];
    private static readonly HashSet<string> KnownOptions =
        new(["transport", "screenshot-scale", "max-tree-elements", "flash", "profile-snapshot", "screenshot-backend",
             "control-indicator", "control-hotkey", "tools", "exclude-tools", "toolset", .. HttpOnlyOptions],
            StringComparer.OrdinalIgnoreCase);

    public static string Usage => $"""
        Usage: WindowsMcp.exe [--transport stdio|http] [options]

        Transports:
          stdio (default)   JSON-RPC over stdin/stdout, for MCP hosts that spawn this exe.
          http              Streamable HTTP at <scheme>://<bind>:<port>{WindowsMcpHost.McpPath}, for remote clients.

        HTTP options:
          --port <1-65535>          TCP port to listen on (default {DefaultPort}).
          --bind <ip>               Listen address (default {DefaultBind} = every interface;
                                    127.0.0.1 = this machine only).
          --cert-thumbprint <hex>   SHA-1 thumbprint of a certificate with a private key in
                                    LocalMachine\My or CurrentUser\My. Turns the listener into
                                    HTTPS; plain HTTP is then NOT served on the port.
          --api-key <key>           Bearer token every request must carry
                                    (Authorization: Bearer <key>). Printable ASCII, no spaces,
                                    at least {MinApiKeyLength} characters. REQUIRED unless --bind is a
                                    loopback address: every tool (powershell, file_write,
                                    registry_set, process kill, ...) is reachable on this port.
          -h, --help                Show this help.

        Capture options (both transports):
          --screenshot-scale <0.1-1.0>
                                    Multiply every screenshot's own scale by this (default 1.0):
                                    a cheap way to shrink what the model sees on a 4K desktop.
          --max-tree-elements <n>   Element budget for snapshot, get_state and scrape(source:dom)
                                    when a call does not
                                    name its own (default 500, at least 1); the walk stops there and
                                    says so.
          --flash <on|off>          Draw an orange glow around the captured area for ~3.5 s after
                                    every screenshot, so a person at the machine sees what the
                                    agent looked at (default on; a no-op without a desktop).
          --profile-snapshot <on|off>
                                    Report per-stage timings on snapshot and screenshot results
                                    and log them to stderr (default off).
          --screenshot-backend <auto|gdi|wgc>
                                    How screenshots read the screen when a call does not say: wgc
                                    (Windows.Graphics.Capture) sees GPU-accelerated and DRM surfaces
                                    that gdi returns black for; auto (default) prefers wgc and falls
                                    back to gdi.

        Control indicator (both transports):
          --control-indicator <on|off>
                                    While a tool drives the mouse or keyboard, ring the pointer and
                                    show a banner naming the takeover hotkey; it fades 5 s after the
                                    last such call (default on; a no-op without a desktop). Nothing
                                    is ever refused or blocked.
          --control-hotkey <combo>  The combination a person presses to take over (default
                                    ctrl+alt+shift+backspace). It hides the indicator and the next
                                    tool result tells the agent. Needs ctrl, alt or win written out
                                    (shift may be added) plus one key.

        Tool filter (both transports; comma lists, names case-insensitive):
          --tools <a,b,...>         Serve these tools (added to any --toolset).
          --toolset <set,...>       Serve these named sets: {string.Join(", ", Hosting.Toolsets.Sets.Keys)}.
          --exclude-tools <x,y,...> Never serve these tools.
                                    Served = (--toolset members + --tools, or every tool when
                                    neither is given) minus --exclude-tools. An unknown name, or a
                                    filter that leaves no tool, stops startup. A filtered tool is
                                    absent from the tool list, and sequence refuses a step naming it.
                                    The command line owns the filter: with any of these three flags
                                    given, {EnvPrefix}TOOLS, {EnvPrefix}EXCLUDE_TOOLS and
                                    {EnvPrefix}TOOLSET are all ignored.
                                    Filtering is by tool name, not by capability: with powershell
                                    excluded, start_process, launch, scheduled_task and service can
                                    still run programs, so exclude every one for a no-code server.

        Environment fallbacks (a flag on the command line wins): {EnvPrefix}TRANSPORT,
        {EnvPrefix}PORT, {EnvPrefix}BIND, {EnvPrefix}CERT_THUMBPRINT, {EnvPrefix}API_KEY,
        {EnvPrefix}SCREENSHOT_SCALE, {EnvPrefix}MAX_TREE_ELEMENTS, {EnvPrefix}FLASH,
        {EnvPrefix}PROFILE_SNAPSHOT, {EnvPrefix}SCREENSHOT_BACKEND, {EnvPrefix}CONTROL_INDICATOR,
        {EnvPrefix}CONTROL_HOTKEY, {EnvPrefix}TOOLS, {EnvPrefix}EXCLUDE_TOOLS, {EnvPrefix}TOOLSET.
        Prefer {EnvPrefix}API_KEY over --api-key: it stays out of process command lines.

        Examples:
          WindowsMcp.exe --transport http --bind 127.0.0.1
          set {EnvPrefix}API_KEY=...  &&  WindowsMcp.exe --transport http --port 8443 --cert-thumbprint <hex>
        """;

    /// <summary>
    /// Parses <paramref name="args"/> (<c>--name value</c> or <c>--name=value</c>) with
    /// <paramref name="getEnv"/> supplying <c>WINDOWSMCP_*</c> fallbacks.
    /// </summary>
    /// <exception cref="OptionsException">Any unknown, malformed, duplicated, or inapplicable option.</exception>
    public static ServerOptions Parse(string[] args, Func<string, string?> getEnv)
    {
        var cli = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h" or "-?" or "/?")
                return Stdio with { ShowHelp = true };

            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length == 2)
                throw new OptionsException($"Unexpected argument '{arg}'.");

            string name, value;
            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                name = arg[2..eq];
                value = arg[(eq + 1)..];
            }
            else
            {
                name = arg[2..];
                if (i + 1 >= args.Length)
                    throw new OptionsException($"Option '{arg}' requires a value.");
                value = args[++i];
            }

            if (!KnownOptions.Contains(name))
                throw new OptionsException($"Unknown option '--{name}'.");
            if (value.Length == 0)
                throw new OptionsException($"Option '--{name}' requires a value.");
            if (!cli.TryAdd(name, value))
                throw new OptionsException($"Option '--{name}' was given more than once.");
        }

        string? Get(string option, string envSuffix)
        {
            if (cli.TryGetValue(option, out var fromCli)) return fromCli;
            var fromEnv = getEnv(EnvPrefix + envSuffix);
            return string.IsNullOrWhiteSpace(fromEnv) ? null : fromEnv;
        }

        var transportRaw = Get("transport", "TRANSPORT") ?? "stdio";
        var transport = transportRaw.ToLowerInvariant() switch
        {
            "stdio" => TransportKind.Stdio,
            "http" => TransportKind.Http,
            _ => throw new OptionsException($"Unknown transport '{transportRaw}'; expected 'stdio' or 'http'."),
        };

        // Not HTTP-only: parsed before the stdio early return so it applies to both transports.
        var screenshotScale = 1.0;
        if (Get("screenshot-scale", "SCREENSHOT_SCALE") is { } scaleRaw)
        {
            // AllowDecimalPoint only: no sign, no exponent, no NaN/Infinity, no thousands separator.
            if (!double.TryParse(scaleRaw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out screenshotScale)
                || !(screenshotScale >= 0.1 && screenshotScale <= 1.0))   // positive test: NaN parses, must fail
                throw new OptionsException($"Invalid --screenshot-scale '{scaleRaw}'; expected a number from 0.1 to 1.0.");
        }

        var maxTreeElements = 500;
        if (Get("max-tree-elements", "MAX_TREE_ELEMENTS") is { } treeRaw)
        {
            // NumberStyles.None: digits only — no sign, no decimal point, no exponent, no separators.
            if (!int.TryParse(treeRaw, NumberStyles.None, CultureInfo.InvariantCulture, out maxTreeElements) || maxTreeElements < 1)
                throw new OptionsException($"Invalid --max-tree-elements '{treeRaw}'; expected a whole number of at least 1.");
        }

        var flash = ParseSwitch(Get("flash", "FLASH"), "flash", defaultValue: true);
        var profile = ParseSwitch(Get("profile-snapshot", "PROFILE_SNAPSHOT"), "profile-snapshot", defaultValue: false);
        var screenshotBackend = "auto";
        if (Get("screenshot-backend", "SCREENSHOT_BACKEND") is { } backendRaw)
        {
            screenshotBackend = backendRaw.ToLowerInvariant();   // stored canonical; no Trim, like every option
            if (screenshotBackend is not ("auto" or "gdi" or "wgc"))
                throw new OptionsException($"Invalid --screenshot-backend '{backendRaw}'; expected auto|gdi|wgc.");
        }

        var controlIndicator = ParseSwitch(Get("control-indicator", "CONTROL_INDICATOR"), "control-indicator", defaultValue: true);
        var controlHotkey = Get("control-hotkey", "CONTROL_HOTKEY") is { } hotkeyRaw
            ? HotkeyParser.Parse(hotkeyRaw, "control-hotkey")
            : HotkeyChord.Default;

        // S-1 / E-10: valid under both transports, so parsed before the stdio early return.
        // Review F1: the command line owns the filter as a unit. With any filter flag given, the three
        // WINDOWSMCP_* filter variables are not read at all, so a User-level variable (which
        // EnvironmentRepair restores) can neither widen nor narrow what the command line chose.
        string[] filterOptions = ["tools", "exclude-tools", "toolset"];
        var filterFromEnv = !filterOptions.Any(cli.ContainsKey);
        string? GetFilter(string option, string envSuffix) =>
            filterFromEnv ? Get(option, envSuffix) : cli.GetValueOrDefault(option);
        var tools = ParseNameList(GetFilter("tools", "TOOLS"), SourceLabel("tools", filterFromEnv), ToolCatalog.AllNames, "tool name");
        var excludeTools = ParseNameList(GetFilter("exclude-tools", "EXCLUDE_TOOLS"), SourceLabel("exclude-tools", filterFromEnv),
            ToolCatalog.AllNames, "tool name");
        var toolsets = ParseNameList(GetFilter("toolset", "TOOLSET"), SourceLabel("toolset", filterFromEnv),
            Hosting.Toolsets.Sets.Keys, "toolset");
        var filtered = tools is not null || toolsets is not null || excludeTools is not null;
        if (filtered && ComputeServed(tools, toolsets, excludeTools).Count == 0)
            throw new OptionsException(
                $"The tool filter ({string.Join(", ", FilterOptionNames(tools, toolsets, excludeTools, filterFromEnv))}) leaves no tools to serve.");
        var toolFilterFromEnv = filtered && filterFromEnv;

        if (transport == TransportKind.Stdio)
        {
            var stray = HttpOnlyOptions.FirstOrDefault(cli.ContainsKey);
            if (stray is not null)
                throw new OptionsException($"'--{stray}' only applies with '--transport http'.");
            return Stdio with
            {
                ScreenshotScale = screenshotScale,
                MaxTreeElements = maxTreeElements,
                Flash = flash,
                ProfileSnapshot = profile,
                ScreenshotBackend = screenshotBackend,
                ControlIndicator = controlIndicator,
                ControlHotkey = controlHotkey,
                Tools = tools,
                ExcludeTools = excludeTools,
                Toolsets = toolsets,
                ToolFilterFromEnvironment = toolFilterFromEnv,
            };
        }

        var port = DefaultPort;
        if (Get("port", "PORT") is { } portRaw)
        {
            if (!int.TryParse(portRaw, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535)
                throw new OptionsException($"Invalid port '{portRaw}'; expected a number from 1 to 65535.");
        }

        var bind = DefaultBind;
        if (Get("bind", "BIND") is { } bindRaw)
        {
            if (string.Equals(bindRaw, "localhost", StringComparison.OrdinalIgnoreCase))
                bind = IPAddress.Loopback.ToString();
            else if (IPAddress.TryParse(bindRaw, out var ip))
                bind = ip.ToString();
            else
                throw new OptionsException($"Invalid bind address '{bindRaw}'; expected an IPv4/IPv6 address (e.g. 0.0.0.0, 127.0.0.1, ::).");
        }

        string? thumbprint = null;
        if (Get("cert-thumbprint", "CERT_THUMBPRINT") is { } thumbprintRaw)
            thumbprint = NormalizeThumbprint(thumbprintRaw);

        string? apiKey = null;
        if (Get("api-key", "API_KEY") is { } apiKeyRaw)
        {
            if (apiKeyRaw.Length < MinApiKeyLength)
                throw new OptionsException($"API key is too short; use at least {MinApiKeyLength} characters.");
            if (apiKeyRaw.Any(c => c is < '!' or > '~'))
                throw new OptionsException("API key must be printable ASCII with no spaces (it travels in an HTTP header).");
            apiKey = apiKeyRaw;
        }

        return new ServerOptions(TransportKind.Http, bind, port, thumbprint, apiKey,
            ScreenshotScale: screenshotScale, MaxTreeElements: maxTreeElements,
            Flash: flash, ProfileSnapshot: profile, ScreenshotBackend: screenshotBackend,
            ControlIndicator: controlIndicator)
        {
            ControlHotkey = controlHotkey,
            Tools = tools,
            ExcludeTools = excludeTools,
            Toolsets = toolsets,
            ToolFilterFromEnvironment = toolFilterFromEnv,
        };
    }

    /// <summary>on|off|true|false|1|0, case-insensitive; null (unset) keeps the default.</summary>
    /// <exception cref="OptionsException">Anything else.</exception>
    private static bool ParseSwitch(string? raw, string option, bool defaultValue)
    {
        if (raw is null) return defaultValue;
        return raw.ToLowerInvariant() switch   // no Trim: a padded value is a wrong value, like every other option
        {
            "on" or "true" or "1" => true,
            "off" or "false" or "0" => false,
            _ => throw new OptionsException($"Invalid --{option} '{raw}'; expected on|off (also true|false, 1|0)."),
        };
    }

    /// <summary>
    /// Canonical thumbprint form: 40 upper-case hex digits. Tolerates the separators and the
    /// invisible marks (U+200E/U+200F/U+FEFF) that certmgr / PowerShell copy-paste commonly adds.
    /// </summary>
    /// <exception cref="OptionsException">Not 40 hex digits after cleanup.</exception>
    public static string NormalizeThumbprint(string raw)
    {
        var cleaned = new string(raw
            .Where(c => !char.IsWhiteSpace(c) && c is not (':' or '-' or '‎' or '‏' or '﻿'))
            .ToArray())
            .ToUpperInvariant();

        if (cleaned.Length != 40 || !cleaned.All(Uri.IsHexDigit))
            throw new OptionsException(
                $"Invalid certificate thumbprint '{raw}'; expected 40 hex digits (SHA-1), e.g. from Get-ChildItem Cert:\\CurrentUser\\My.");

        return cleaned;
    }
}
