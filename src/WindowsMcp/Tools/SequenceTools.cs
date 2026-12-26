using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;
using WindowsMcp.Abstractions;

namespace WindowsMcp.Tools;

/// <summary>
/// E-6: <c>sequence</c> - up to 20 allowlisted UI steps in one call, run in order through the real
/// tool methods, stopping at the first that does not succeed or at a takeover. See
/// docs/design/E-6-sequence.md.
/// </summary>
[McpServerToolType]
public sealed class SequenceTools
{
    // S-1: 'filter' is the host's served set (null or absent = every tool); SequenceSteps.Parse
    // refuses a step naming a tool outside it. Optional so direct construction stays unchanged.
    // P4-A: 'window' and 'desktops' build the WindowTools the focus and switch_to_window steps run
    // through; 'coordinator' is the desktop lease the whole batch holds. Every tool instance built
    // here shares it, so each step's own acquisition is a nested no-op inside the batch's lease. A
    // directly constructed sequence gets a private coordinator, never a process-wide one.
    public SequenceTools(IInputService input, IClipboardService clipboard, IUIAutomationService uia, IControlIndicator indicator,
        WindowsMcp.Abstractions.Models.ToolFilterOptions? filter = null,
        IWindowService? window = null, IVirtualDesktopService? desktops = null, IDesktopCoordinator? coordinator = null)
    {
        Desk = coordinator ?? new Services.DesktopCoordinator();
        InputTools = new InputTools(input, clipboard, uia, Desk);
        UIAutomationTools = new UIAutomationTools(uia, Desk);
        WindowTools = window is not null && desktops is not null ? new WindowTools(window, desktops, Desk) : null;
        Observation = new Observation(uia);
        Indicator = indicator;
        Served = filter?.Served;
    }

    /// <summary>P4-A: the desktop lease the batch holds, shared with the step tools.</summary>
    internal IDesktopCoordinator Desk { get; }

    /// <summary>P4-A: what focus and switch_to_window steps run through; null when the window services were not given.</summary>
    internal WindowTools? WindowTools { get; }

    /// <summary>S-1: the tools this server serves; null = every tool.</summary>
    internal IReadOnlySet<string>? Served { get; }

    /// <summary>The one InputTools every input step runs through (tests reach its Delay seam).</summary>
    internal InputTools InputTools { get; }

    /// <summary>The one UIAutomationTools interact_element, wait_for and assert_element run through.</summary>
    internal UIAutomationTools UIAutomationTools { get; }

    /// <summary>The sequence's own observation, taken once after the batch (tests reach its Delay seam).</summary>
    internal Observation Observation { get; }

    /// <summary>Read before every step for a pending takeover; never consumed here.</summary>
    internal IControlIndicator Indicator { get; }

    [McpServerTool(Title = "Sequence", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false), Description(
        "Run up to 20 UI steps in order in one call (a menu path, a wizard page, a keyboard-driven dialog). steps_json is a JSON array of " +
        "{\"tool\": name, \"args\": {...}} steps (a JSON string holding that array is accepted too); tool is one of click, type, key, " +
        "shortcut, scroll, drag, interact_element, wait, wait_for, assert_element, focus, switch_to_window (exact, lower-case; nothing else can run here), and args " +
        "are that tool's own arguments under their own names, with its defaults; args may be omitted. A step cannot carry observe or " +
        "settle_ms: they belong to sequence. The whole array is validated before the first step runs (unknown tool or argument, missing " +
        "required argument, wrong JSON type: no coercion, \"5\" is not 5; a value the tool itself would refuse, such as an unknown button or " +
        "a scroll amount over 100; the error names steps_json[i]), so a refused batch has done nothing and can be fixed and resent " +
        "whole. Steps then run in order, each resolving its target when it runs; no snapshot is taken between steps, so an el_N id only " +
        "works for an element that survives the earlier steps: address later steps by coordinates or keyboard, and use wait_for between " +
        "them (a wait_for with text_exists or focused_element takes a snapshot itself, so the el_N ids of earlier snapshots are no " +
        "longer valid after it). The batch stops at the first step that fails (stoppedBy error), wait_for that is not satisfied (stoppedBy wait_for) or " +
        "assert_element that does not pass (stoppedBy assert_element), or focus or switch_to_window whose window did not become the " +
        "foreground (stoppedBy focus or switch_to_window, error 'activation failed', so no later input lands in the wrong window; a focus or " +
        "switch_to_window step that throws, such as no window matching, stops with stoppedBy error and an error starting 'activation failed'): the steps " +
        "before it were performed, so the batch is not atomic; do not resend them. The batch holds the desktop for its whole run: another " +
        "client's input or focus change waits until it ends. A focus change made by one call does not protect a later call, because another " +
        "client can move the focus in between: put dependent steps, the focus and the input that relies on it, in one sequence. If the user takes over the mouse and keyboard with the takeover hotkey, the remaining steps are not run " +
        "(stoppedBy takeover, failedIndex null); a step already in progress finishes first. Cancelling the call stops the batch before the " +
        "next step and drops the result, although the steps so far were performed. Returns {count, completed, results:[{index, tool, ok, " +
        "result | error}], failedIndex, error, stoppedBy}: one results entry per step attempted, result being what that tool returns; " +
        "failedIndex, error and stoppedBy are null when every step ran. observe:foreground waits settle_ms after the batch ends (complete " +
        "or stopped early) and appends a blank line, a header and a fresh snapshot of the foreground window with its popups, then any " +
        "'Popup text' section with what those popups say; the snapshot replaces the element ids (el_N) of every earlier snapshot, and " +
        "one that fails is a note after the result, not an error. observe:window is refused: a sequence has no single target element.")]
    [DesktopAction]
    public async Task<string> Sequence(
        [Description("JSON array of steps {\"tool\": name, \"args\": {...}}, or a JSON string holding that array; 1-20 steps")] string steps_json,
        [Description("none (default) | foreground: after the batch ends, append a fresh snapshot of the foreground window. window is refused here: a sequence has no single target element")] string observe = "none",
        [Description(Observation.SettleParameter)] int settle_ms = 250,
        CancellationToken ct = default)
    {
        // Every refusal first: nothing below this line can refuse the batch as a whole.
        var steps = SequenceSteps.Parse(steps_json, Served);
        if (WindowTools is null)
        {
            // A sequence built without the window services (direct construction) cannot run an
            // activation step: refused with the rest of the batch, before its first step.
            foreach (var step in steps)
            {
                if (IsActivation(step.Tool))
                    throw new ArgumentException(
                        $"steps_json[{step.Index}]: {step.Tool} cannot run in this sequence: it was built without the window services an activation step needs.",
                        nameof(steps_json));
            }
        }

        // P4-A: the whole batch, its observation included, is one desktop interaction. Released
        // after the steps' own input releases (their finally blocks), and on a takeover or a failure.
        using var lease = await Desk.AcquireAsync("sequence", ct);
        return await Observation.AroundAsync(observe, settle_ms, elementId: null, ct, () => RunAsync(steps, ct));
    }

    private async Task<string> RunAsync(IReadOnlyList<SequenceStep> steps, CancellationToken ct)
    {
        var results = new List<Dictionary<string, object?>>(steps.Count);
        int completed = 0;
        int? failedIndex = null;
        string? error = null, stoppedBy = null;

        // The pending record is one slot that any call's filter consumes (a concurrent snapshot, a
        // second sequence), so "pending" can be emptied by someone else between two steps. The
        // count only grows: a takeover since this reading stops the batch whoever was told of it.
        // (A count that reads lower later is a disposed indicator at shutdown, not a takeover.)
        long? takeoversAtStart = TakeoverCount();

        foreach (var step in steps)
        {
            // Seven of the ten step tools take no token, so the batch itself must stop here: once
            // the caller has cancelled, no further step starts.
            ct.ThrowIfCancellationRequested();

            // S-11: the server, not the model, decides to send the next step, so only the server
            // can honour a takeover made in between. Read, never consumed: the call-tool filter
            // still appends the takeover note to this call's result.
            if (TakeoverPending() || (takeoversAtStart is { } before && TakeoverCount() is { } now && now > before))
            {
                int last = steps.Count - 1;
                stoppedBy = "takeover";
                error = "The user took over the mouse and keyboard; " +
                        (step.Index == last ? $"step {last} was not run." : $"steps {step.Index}..{last} were not run.");
                break;
            }

            var entry = new Dictionary<string, object?> { ["index"] = step.Index, ["tool"] = step.Tool };
            results.Add(entry);
            string result;
            try
            {
                result = await InvokeAsync(step, ct);
            }
            // Cancellation by the caller ends the call. An OperationCanceledException nobody asked
            // for (a timeout inside a service) is a step failure like any other: the steps before
            // it happened, and the caller needs to be told which.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The masking the call-tool filter applies: a sequence leaks nothing a single call would not.
                error = ToolErrors.IsCallerFacing(ex) ? ToolErrors.MessageFor(ex) : $"An unexpected fault ({ex.GetType().Name}).";
                if (IsActivation(step.Tool))
                    error = $"activation failed for {Named(step)}: {error}";
                entry["ok"] = false;
                entry["error"] = error;
                failedIndex = step.Index;
                stoppedBy = "error";
                break;
            }

            var embedded = Embed(result);
            string? stop = StopReason(step.Tool, result, embedded);
            entry["ok"] = stop is null;
            entry["result"] = embedded;
            if (stop is not null)
            {
                failedIndex = step.Index;
                stoppedBy = step.Tool;
                error = stop;
                break;
            }
            completed++;
        }

        return JsonSerializer.Serialize(new { count = steps.Count, completed, results, failedIndex, error, stoppedBy });
    }

    /// <summary>A fault reading the flag counts as "no takeover": the indicator can never fail a tool.</summary>
    private bool TakeoverPending()
    {
        try { return Indicator.TakeoverPending; }
        catch { return false; }
    }

    /// <summary>Null when the count cannot be read: then only the pending flag decides.</summary>
    private long? TakeoverCount()
    {
        try { return Indicator.TakeoverCount; }
        catch { return null; }
    }

    /// <summary>Runs the step through the standalone tool's own method, with the sequence's token where it takes one.</summary>
    private Task<string> InvokeAsync(SequenceStep step, CancellationToken ct)
    {
        var parameters = step.Method.GetParameters();
        var arguments = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            arguments[i] = parameters[i].ParameterType == typeof(CancellationToken) ? ct : step.Arguments[parameters[i].Name!];
        }
        object target = step.Method.DeclaringType == typeof(InputTools) ? InputTools
            : step.Method.DeclaringType == typeof(WindowTools)
                ? WindowTools!   // Sequence refused an activation step up front when there is none
                : UIAutomationTools;
        return (Task<string>)step.Method.Invoke(target, BindingFlags.DoNotWrapExceptions, binder: null, arguments, culture: null)!;
    }

    /// <summary>P4-A: the steps that change the foreground; a failed one stops the batch before any input.</summary>
    private static bool IsActivation(string tool) => tool is "focus" or "switch_to_window";

    /// <summary>The window an activation step named: its hwnd, which wins over a title as in the tools, else its title.</summary>
    private static string Named(SequenceStep step)
    {
        if (step.Arguments.TryGetValue("hwnd", out var hwnd) && hwnd is long handle)
            return $"hwnd {handle.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        if (step.Arguments.TryGetValue("title", out var title) && title is string { Length: > 0 } text) return $"'{text}'";
        return "the window";
    }

    /// <summary>A JSON object or array is embedded as JSON; anything else ("PASS", "pressed tab") as the string.</summary>
    internal static object Embed(string result)
    {
        var trimmed = result.AsSpan().TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return result;
        try
        {
            using var document = JsonDocument.Parse(result);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return result;
        }
    }

    /// <summary>Why a step that returned still stops the batch, or null when it succeeded.</summary>
    internal static string? StopReason(string tool, string result, object embedded)
    {
        if (IsActivation(tool))
        {
            // focus and switch_to_window report a refused foreground change as Success:false without
            // throwing: typing on would put the next steps' input in whatever window kept the foreground.
            if (embedded is JsonElement { ValueKind: JsonValueKind.Object } activated
                && activated.TryGetProperty("Success", out var success) && success.ValueKind == JsonValueKind.True)
                return null;
            string? title = embedded is JsonElement { ValueKind: JsonValueKind.Object } a
                            && a.TryGetProperty("Window", out var window) && window.ValueKind == JsonValueKind.Object
                            && window.TryGetProperty("Title", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            return string.IsNullOrEmpty(title)
                ? $"{tool}: activation failed; the window did not become the foreground window, so the remaining steps were not run."
                : $"{tool}: activation failed; '{title}' did not become the foreground window, so the remaining steps were not run.";
        }
        if (tool == "assert_element")
            return result == "PASS" ? null : $"assert_element did not pass: {result}";
        if (tool != "wait_for") return null;

        // Anything but a result that says Satisfied:true is not a satisfied wait.
        if (embedded is JsonElement { ValueKind: JsonValueKind.Object } waited
            && waited.TryGetProperty("Satisfied", out var satisfied) && satisfied.ValueKind == JsonValueKind.True)
            return null;
        string? detail = embedded is JsonElement { ValueKind: JsonValueKind.Object } w
                         && w.TryGetProperty("Detail", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString()
            : null;
        return string.IsNullOrEmpty(detail) ? "wait_for was not satisfied." : $"wait_for was not satisfied: {detail}";
    }
}
