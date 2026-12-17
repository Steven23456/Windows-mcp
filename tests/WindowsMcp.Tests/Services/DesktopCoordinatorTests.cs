using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Hosting;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using WindowsMcp.Tools;
using Xunit;
using static WindowsMcp.Tests.Services.UiTree.SnapshotFixtures;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4-A: one desktop interaction coordinator. Acting tool calls (focus, foreground, input) hold a
/// lease for their whole duration, FIFO; a call already holding it gets a nested no-op lease;
/// a queued call honours its token and gives up after 30 s with a caller-facing busy error;
/// observations never wait. Everything runs over mocked services and recorders: no real input,
/// no real focus change, no real clipboard.
/// <para>
/// How acquisition is told apart (the reflection row): every acting <c>[McpServerTool]</c> method
/// carries <see cref="DesktopActionAttribute"/> (with the action values that take the lease, for
/// <c>window</c> and <c>clipboard</c>), and its class takes an <see cref="IDesktopCoordinator"/>.
/// The attribute is the declaration; <see cref="Acting_tool_calls_take_the_lease_before_any_effect"/>
/// proves the marked methods really acquire, and <see cref="Observation_calls_never_take_the_lease"/>
/// that the unmarked ones do not.
/// </para>
/// Every wait in this class is bounded, so a coordinator that deadlocks fails a row instead of
/// hanging the run.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DesktopCoordinatorTests
{
    /// <summary>P4 step 3 "Who acquires it": every tool call that changes focus or the foreground, or injects input.</summary>
    internal static readonly string[] ActingTools =
    [
        "click", "drag", "hover", "type", "key", "shortcut", "scroll", "multi_select", "multi_edit", "focus",
        "switch_to_window", "launch", "start_process", "power_action", "window", "interact_element", "file_dialog",
        "clipboard", "sequence",
    ];

    /// <summary>P4 step 3 "Who does not": read-only observations stay concurrent.</summary>
    internal static readonly string[] ObservationTools =
    [
        "snapshot", "get_state", "find_element", "get_element", "get_text", "get_table", "assert_element", "wait_for",
        "screenshot", "ocr", "multi_monitor", "wait",
    ];

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    // ---- the plan's rows --------------------------------------------------------------------------

    [Fact]
    public async Task Queued_focus_waits_for_the_whole_sequence()
    {
        // Client A: sequence[focus Editor, type "abc"], held inside its focus step. Client B: focus
        // Terminal, which must queue behind A's WHOLE batch - not slip in between A's focus and A's
        // keystrokes, which would send "abc" to the terminal.
        var coordinator = new DesktopCoordinator();
        var desk = new FakeDesk();
        var editorReached = desk.HoldFocus("Editor");
        var sequenceA = desk.Sequence(coordinator);
        var toolsB = desk.WindowTools(coordinator);

        var a = Task.Run(() => sequenceA.Sequence(Steps(Focus("Editor"), TypeStep("abc"))));
        await Reached(editorReached.Reached, a, "client A is inside its focus step");
        var b = Task.Run(() => toolsB.Focus("Terminal"));
        await Eventually(() => coordinator.QueuedCount == 1, "client B's focus is queued");
        desk.Log.Entries.Should().Equal(["focus:Editor"], "B has done nothing while A holds the desktop");
        editorReached.Release();
        var results = await Task.WhenAll(a, b).WaitAsync(Bound);

        desk.Log.Entries.Should().Equal(["focus:Editor", "type:abc", "focus:Terminal"],
            "A's focus, A's characters, then B's focus");
        Json(results[0]).GetProperty("completed").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Cancelled_waiter_leaves_promptly_and_performs_nothing()
    {
        var coordinator = new DesktopCoordinator();
        var holder = await HoldElsewhere(coordinator, "type");
        var input = new Mock<IInputService>();
        var tools = new InputTools(input.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object, coordinator);
        using var cts = new CancellationTokenSource();

        var waiter = Task.Run(() => tools.Click(x: 1, y: 2, ct: cts.Token));
        await Eventually(() => coordinator.QueuedCount == 1, "the click is queued behind the holder");
        var clock = Stopwatch.StartNew();
        await cts.CancelAsync();
        var first = await Task.WhenAny(waiter, Task.Delay(TimeSpan.FromSeconds(2)));
        clock.Stop();

        first.Should().BeSameAs(waiter, "a cancelled queued call ends");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(100), "it ends promptly, without waiting for the holder");
        await FluentActions.Awaiting(() => waiter).Should().ThrowAsync<OperationCanceledException>();
        input.Invocations.Should().BeEmpty("a call cancelled in the queue performed nothing");

        coordinator.QueuedCount.Should().Be(0, "the cancelled waiter left the queue");
        coordinator.AcquireCount.Should().Be(1, "the holder still holds the desktop, undisturbed");
        var third = Task.Run(() => coordinator.AcquireAsync("key", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "a later call still queues behind the holder");
        holder.Dispose();
        (await third.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task Failure_releases_input_then_the_lease()
    {
        // A: click with ctrl+shift held; its second key-down throws. B: a plain click, queued. B's
        // first input must come after A's key releases (step 2's finally) - a lease released before
        // the keys would let B click with Ctrl and Shift still down.
        var coordinator = new DesktopCoordinator();
        var log = new InputLog();
        var aReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputA = new Mock<IInputService>();
        inputA.Setup(s => s.HoverAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (int _, int _, int _, CancellationToken _) => { log.Add("A:hover"); aReached.TrySetResult(); await releaseA.Task; });
        inputA.Setup(s => s.KeyDownAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken _) =>
            {
                log.Add($"A:down:{key}");
                return key == "shift" ? throw new InvalidOperationException("the second key failed") : Task.CompletedTask;
            });
        inputA.Setup(s => s.KeyUpAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken _) => { log.Add($"A:up:{key}"); return Task.CompletedTask; });
        var inputB = new Mock<IInputService>();
        inputB.Setup(s => s.ClickAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<MouseButton>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((int x, int y, MouseButton b, int c, CancellationToken _) => { log.Add("B:click"); return Task.FromResult(new ClickResult(x, y, b, c)); });
        var toolsA = new InputTools(inputA.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object, coordinator);
        var toolsB = new InputTools(inputB.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object, coordinator);

        var a = Task.Run(() => toolsA.Click(x: 1, y: 2, modifiers: "ctrl+shift"));
        await Reached(aReached.Task, a, "A is inside its click");
        var b = Task.Run(() => toolsB.Click(x: 3, y: 4));
        await Eventually(() => coordinator.QueuedCount == 1, "B is queued behind A");
        releaseA.SetResult();

        await FluentActions.Awaiting(() => a.WaitAsync(Bound)).Should().ThrowAsync<InvalidOperationException>();
        await b.WaitAsync(Bound);
        var entries = log.Entries;
        entries.Should().Contain(["A:up:shift", "A:up:ctrl"], "precondition: A released both keys");
        entries.Last().Should().Be("B:click", "B's first input comes after every one of A's releases");
        coordinator.AcquireCount.Should().Be(2, "the failing holder let go, and the queued call got the desktop");
    }

    [Fact]
    public async Task Sequence_steps_reuse_the_batch_lease()
    {
        var coordinator = new DesktopCoordinator();
        var desk = new FakeDesk();
        var sequence = desk.Sequence(coordinator);

        var text = await sequence.Sequence(Steps(
            """{"tool":"click","args":{"x":1,"y":2}}""",
            """{"tool":"key","args":{"key":"a"}}""",
            """{"tool":"shortcut","args":{"shortcut":"ctrl+c"}}""",
            """{"tool":"scroll","args":{"direction":"down","x":1,"y":2}}""",
            TypeStep("abc"))).WaitAsync(Bound);

        Json(text).GetProperty("completed").GetInt32().Should().Be(5, "no step waited on its own batch's lease");
        coordinator.AcquireCount.Should().Be(1, "the batch acquired once; every step got a nested lease");
        coordinator.QueuedCount.Should().Be(0);
    }

    [Fact]
    public async Task Observations_are_not_blocked()
    {
        var coordinator = new DesktopCoordinator();
        var holder = await HoldElsewhere(coordinator, "type");
        var uia = new Mock<IUIAutomationService>();
        uia.Setup(s => s.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(windows: [Window("Editor", hwnd: 0x1111, isActive: true)], active: Window("Editor", hwnd: 0x1111, isActive: true)));
        var tools = new UIAutomationTools(uia.Object, coordinator);

        var text = await tools.Snapshot().WaitAsync(TimeSpan.FromSeconds(2));

        text.Should().Contain("Editor", "the snapshot returned while another call holds the desktop");
        coordinator.QueuedCount.Should().Be(0, "the observation never queued");
        holder.Dispose();
    }

    [Fact]
    public async Task Wait_bound_gives_a_busy_error()
    {
        var coordinator = new DesktopCoordinator(TimeSpan.FromMilliseconds(200));
        var holder = await HoldElsewhere(coordinator, "type");
        var input = new Mock<IInputService>();
        var tools = new InputTools(input.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object, coordinator);

        var act = () => tools.Click(x: 1, y: 2).WaitAsync(Bound);

        var ex = (await act.Should().ThrowAsync<TimeoutException>()).Which;
        ex.Message.Should().Contain("desktop is busy").And.Contain("type").And.Contain("nothing was performed");
        ex.Message.Should().MatchRegex(@"running for \d+ s", "the message says how long the holder has been running");
        ToolErrors.IsCallerFacing(ex).Should().BeTrue("the caller must read why its call did nothing");
        input.Invocations.Should().BeEmpty("a call that gave up waiting performed nothing");
        coordinator.QueuedCount.Should().Be(0, "the timed-out waiter left the queue");

        holder.Dispose();
        (await coordinator.AcquireAsync("key", CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(1))).Dispose();
    }

    [Fact]
    public async Task Takeover_releases_the_lease()
    {
        // The user's takeover during a held sequence: the step in progress finishes, the batch
        // stops, and the lease goes back through the same finally - the queued call then runs.
        var coordinator = new DesktopCoordinator();
        var desk = new FakeDesk();
        var editorReached = desk.HoldFocus("Editor");
        var sequenceA = desk.Sequence(coordinator);
        var toolsB = desk.WindowTools(coordinator);

        var a = Task.Run(() => sequenceA.Sequence(Steps(Focus("Editor"), TypeStep("abc"))));
        await Reached(editorReached.Reached, a, "A is inside its focus step");
        var b = Task.Run(() => toolsB.Focus("Terminal"));
        await Eventually(() => coordinator.QueuedCount == 1, "B is queued");
        desk.TakeOver();
        editorReached.Release();
        var results = await Task.WhenAll(a, b).WaitAsync(Bound);

        Json(results[0]).GetProperty("stoppedBy").GetString().Should().Be("takeover");
        desk.Log.Entries.Should().Equal(["focus:Editor", "focus:Terminal"], "A's type step never ran; B ran after the batch let go");
    }

    // ---- which tools acquire -------------------------------------------------------------------------

    [Fact]
    public void Acting_tools_acquire_and_observations_do_not()
    {
        var tools = ToolMethods();
        var marked = tools.Where(t => t.Method.GetCustomAttribute<DesktopActionAttribute>() is not null).Select(t => t.Name).ToArray();

        marked.Should().BeEquivalentTo(ActingTools, "exactly the tools that change focus or the foreground, or inject input, are marked as acquiring");
        marked.Should().NotIntersectWith(ObservationTools, "an observation never waits for the desktop");
        tools.Select(t => t.Name).Should().Contain(ActingTools, "every listed acting tool exists under that wire name").And.Contain(ObservationTools);
        DrivingTools.Names.Should().BeSubsetOf(ActingTools, "every tool that shows the control indicator also acts on the desktop");

        Actions("window").Should().BeEquivalentTo(["minimize", "maximize", "restore", "close", "move", "resize", "set_bounds"],
            "window takes the lease only for the actions that change window state or the foreground; list, active and desktops are reads");
        Actions("clipboard").Should().BeEquivalentTo(["set"], "a clipboard read is an observation");
        foreach (var tool in ActingTools.Except(["window", "clipboard"]))
            Actions(tool).Should().BeEmpty("{0} takes the lease on every call", tool);

        foreach (var type in tools.Where(t => marked.Contains(t.Name)).Select(t => t.Method.DeclaringType!).Distinct())
            type.GetConstructors().Should().ContainSingle()
                .Which.GetParameters().Should().Contain(p => p.ParameterType == typeof(IDesktopCoordinator),
                    "{0} gets the coordinator from DI", type.Name);

        string[] Actions(string tool) =>
            [.. tools.Single(t => t.Name == tool).Method.GetCustomAttribute<DesktopActionAttribute>()?.Actions ?? []];
    }

    public static TheoryData<string> ActingCalls => new()
    {
        "click", "drag", "hover", "type", "key", "shortcut", "scroll", "multi_select", "multi_edit", "focus",
        "switch_to_window", "launch", "start_process", "power_action", "window minimize", "window close", "window move",
        "interact_element", "file_dialog", "clipboard set", "sequence",
    };

    [Theory]
    [MemberData(nameof(ActingCalls))]
    public async Task Acting_tool_calls_take_the_lease_before_any_effect(string call)
    {
        // The coordinator throws on AcquireAsync, so a tool that acquires stops right there; one that
        // does not runs on into its (mocked) services. Either way nothing real happens.
        var probe = new LeaseProbe();
        var call_ = Calls.Make(call, probe.Object);

        var act = () => call_.Run();

        var taken = (await act.Should().ThrowAsync<LeaseTaken>("{0} must hold the desktop lease", call)).Which;
        taken.Action.Should().StartWith(call.Split(' ')[0], "the lease names the acting tool, which the busy message quotes");
        call_.Effects.SelectMany(m => m.Invocations).Should().BeEmpty("the lease is taken before {0} touches anything", call);
    }

    public static TheoryData<string> CallsWithAToken => new()
    {
        "click", "drag", "hover", "type", "key", "shortcut", "scroll", "focus", "switch_to_window", "launch", "start_process",
        "power_action", "sequence",
    };

    [Theory]
    [MemberData(nameof(CallsWithAToken))]
    public async Task A_tool_that_takes_a_token_queues_with_it(string call)
    {
        // The queue wait is cancellable only if the caller's own token reaches AcquireAsync.
        var probe = new LeaseProbe();
        using var cts = new CancellationTokenSource();

        var act = () => Calls.Make(call, probe.Object, cts.Token).Run();

        var taken = (await act.Should().ThrowAsync<LeaseTaken>()).Which;
        taken.Token.Should().Be(cts.Token, "{0} queues with the caller's token, so a cancel ends its wait", call);
    }

    public static TheoryData<string> RefusedCalls => new()
    {
        "multi_select malformed", "multi_edit malformed", "clipboard set without text", "focus naming nothing",
        "switch_to_window naming nothing", "sequence malformed", "power_action unconfirmed",
    };

    [Theory]
    [MemberData(nameof(RefusedCalls))]
    public async Task Refusals_that_need_no_desktop_come_before_the_lease(string call)
    {
        // A refusal is the answer at once; it must not first wait up to 30 s for another client.
        var probe = new LeaseProbe();
        var input = new Mock<IInputService>();
        var uia = new Mock<IUIAutomationService>();
        var window = new Mock<IWindowService>();
        var inputTools = new InputTools(input.Object, new Mock<IClipboardService>().Object, uia.Object, probe.Object);
        var windowTools = new WindowTools(window.Object, new Mock<IVirtualDesktopService>().Object, probe.Object);
        var sequence = new SequenceTools(input.Object, new Mock<IClipboardService>().Object, uia.Object, new Mock<IControlIndicator>().Object,
            filter: null, window: window.Object, desktops: new Mock<IVirtualDesktopService>().Object, coordinator: probe.Object);
        var system = Calls.BuildSystemTools(probe.Object, out _);
        Func<Task> act = call switch
        {
            "multi_select malformed" => () => inputTools.MultiSelect("not json"),
            "multi_edit malformed" => () => inputTools.MultiEdit("[]"),
            "clipboard set without text" => () => inputTools.Clipboard("set"),
            "focus naming nothing" => () => windowTools.Focus(),
            "switch_to_window naming nothing" => () => windowTools.SwitchToWindow(" "),
            "sequence malformed" => () => sequence.Sequence("""[{"tool":"powershell","args":{}}]"""),
            "power_action unconfirmed" => () => system.PowerAction("lock"),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, "no such call in the table"),
        };

        await act.Should().ThrowAsync<ArgumentException>();
        probe.Invocations.Should().BeEmpty("{0} is refused before it asks for the desktop", call);
    }

    [Fact]
    public async Task Tools_built_apart_do_not_wait_on_each_other()
    {
        // Decision 6: a directly constructed tool gets a PRIVATE coordinator, never a process-wide one.
        var gate = new Gate();
        var heldInput = new Mock<IInputService>();
        heldInput.Setup(s => s.HoverAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => gate.Enter());
        var freeInput = new Mock<IInputService>();
        var a = new InputTools(heldInput.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object);
        var b = new InputTools(freeInput.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object);

        var held = Task.Run(() => a.Hover(1, 2));
        await Reached(gate.Reached, held, "the first tool is inside its hover");
        await b.Hover(3, 4).WaitAsync(TimeSpan.FromSeconds(2));

        freeInput.Verify(s => s.HoverAsync(3, 4, 0, It.IsAny<CancellationToken>()), Times.Once);
        gate.Release();
        await held.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_confirmed_power_action_runs_under_the_lease_and_releases_it()
    {
        var coordinator = new DesktopCoordinator();
        var system = Calls.BuildSystemTools(coordinator, out var power);
        using var cts = new CancellationTokenSource();

        var text = await system.PowerAction("lock", confirm: true, ct: cts.Token).WaitAsync(Bound);

        text.Should().Be("power action 'lock' executed");
        power.Verify(p => p.ExecuteAsync("lock", cts.Token), Times.Once);
        coordinator.AcquireCount.Should().Be(1);
        (await coordinator.AcquireAsync("next", CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(1))).Dispose();
    }

    [Fact]
    public void A_sequence_built_by_the_host_runs_window_steps_on_the_shared_coordinator()
    {
        using var provider = Build(services =>
        {
            services.AddSingleton(new Mock<IWindowService>().Object);
            services.AddSingleton(new Mock<IVirtualDesktopService>().Object);
            services.AddSingleton(new Mock<IControlIndicator>().Object);
        });

        var sequence = ActivatorUtilities.CreateInstance<SequenceTools>(provider);

        sequence.Desk.Should().BeSameAs(provider.GetRequiredService<IDesktopCoordinator>(), "the batch holds the process-wide lease");
        sequence.WindowTools.Should().NotBeNull("DI gives the sequence its window services, so focus steps can run");
    }

    // ---- review: the six acting tools that queued on CancellationToken.None gain a token ------------

    public static TheoryData<string, string> NewTokenTools => new()
    {
        { "multi_select", nameof(InputTools.MultiSelect) },
        { "multi_edit", nameof(InputTools.MultiEdit) },
        { "interact_element", nameof(UIAutomationTools.InteractElement) },
        { "file_dialog", nameof(FileTools.FileDialog) },
        { "window", nameof(WindowTools.Window) },
        { "clipboard", nameof(InputTools.Clipboard) },
    };

    [Theory]
    [MemberData(nameof(NewTokenTools))]
    public void The_acting_tools_that_had_no_token_end_with_one(string tool, string method)
    {
        var parameters = ToolMethods().Single(t => t.Name == tool).Method.GetParameters();

        parameters.Last().ParameterType.Should().Be(typeof(CancellationToken), "{0} ({1}) queues for the desktop and must be cancellable", tool, method);
        parameters.Last().Name.Should().Be("ct");
        parameters.Last().HasDefaultValue.Should().BeTrue("positional callers keep working");
    }

    [Theory]
    [MemberData(nameof(NewTokenTools))]
    public async Task A_tool_that_gained_a_token_queues_with_it(string tool, string method)
    {
        var probe = new LeaseProbe();
        using var cts = new CancellationTokenSource();
        var (target, args) = NewTokenCall(tool, probe.Object, out _);

        var act = () => InvokeWithToken(target, method, args, cts.Token);

        var taken = (await act.Should().ThrowAsync<LeaseTaken>()).Which;
        taken.Token.Should().Be(cts.Token, "{0} queues with the caller's token", tool);
    }

    [Theory]
    [MemberData(nameof(NewTokenTools))]
    public async Task A_tool_that_gained_a_token_passes_it_to_its_services(string tool, string method)
    {
        using var cts = new CancellationTokenSource();
        var (target, args) = NewTokenCall(tool, coordinator: null, out var services);

        try { await InvokeWithToken(target, method, args, cts.Token); }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException and not FluentAssertions.Execution.AssertionFailedException) { /* a mock's default result may fail later; the call is what is checked */ }

        services.SelectMany(m => m.Invocations).Should().Contain(i => i.Arguments.Contains(cts.Token),
            "{0} hands the caller's token to the service that acts", tool);
    }

    /// <summary>A call of one of the six tools, with its leading arguments; the token is added by <see cref="InvokeWithToken"/>.</summary>
    private static (object Target, Dictionary<string, object?> Args) NewTokenCall(string tool, IDesktopCoordinator? coordinator, out Mock[] services)
    {
        var input = new Mock<IInputService>();
        var clipboard = new Mock<IClipboardService>();
        var uia = new Mock<IUIAutomationService>();
        var window = new Mock<IWindowService>();
        var fs = new Mock<IFileSystemService>();
        services = [input, clipboard, uia, window, fs];
        var inputTools = new InputTools(input.Object, clipboard.Object, uia.Object, coordinator);
        return tool switch
        {
            "multi_select" => (inputTools, new() { ["targets_json"] = """[{"x":1,"y":2}]""" }),
            "multi_edit" => (inputTools, new() { ["entries_json"] = """[{"x":1,"y":2,"text":"a"}]""" }),
            "clipboard" => (inputTools, new() { ["action"] = "set", ["text"] = "x" }),
            "interact_element" => (new UIAutomationTools(uia.Object, coordinator), new() { ["element_id"] = "el_1", ["action"] = "invoke" }),
            "file_dialog" => (new FileTools(fs.Object, input.Object, new Mock<IFileStreamService>().Object, coordinator), new() { ["path"] = "C:/temp/report.txt" }),
            "window" => (new WindowTools(window.Object, new Mock<IVirtualDesktopService>().Object, coordinator), new() { ["action"] = "minimize", ["title"] = "Editor" }),
            _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "no such tool in the table"),
        };
    }

    /// <summary>
    /// Calls <paramref name="method"/> by reflection (the token parameter does not exist before the
    /// change, so a direct call would not compile): named arguments from <paramref name="args"/>,
    /// <paramref name="ct"/> for the CancellationToken parameter, defaults for the rest.
    /// </summary>
    private static Task<string> InvokeWithToken(object target, string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        var info = target.GetType().GetMethods().Single(m => m.Name == method && m.GetCustomAttribute<McpServerToolAttribute>() is not null);
        var parameters = info.GetParameters();
        parameters.Should().Contain(p => p.ParameterType == typeof(CancellationToken), "{0} must take the caller's CancellationToken", method);
        var values = parameters.Select(p =>
            p.ParameterType == typeof(CancellationToken) ? ct
            : args.TryGetValue(p.Name!, out var given) ? given
            : p.HasDefaultValue ? p.DefaultValue
            : throw new ArgumentException($"the test gave no value for {method}'s required '{p.Name}'")).ToArray();
        return (Task<string>)info.Invoke(target, BindingFlags.DoNotWrapExceptions, binder: null, values, culture: null)!;
    }

    // ---- review F4 + F7: every argument refusal comes before the lease ---------------------------------

    public static TheoryData<string> ArgumentRefusals => new()
    {
        "click: unknown button", "click: unknown observe", "click: settle_ms below 0",
        "key: repeat 0", "key: hold_ms over 10000",
        "type: pace_ms below 0", "type: pace_ms over 1000",
        "scroll: unknown direction", "scroll: amount over 100", "scroll: amount under -100", "scroll: amount int.MinValue", "scroll: shift_wheel with up",
        "drag: duration_ms over 10000", "drag: steps 1", "drag: middle button",
        "hover: duration_ms over 10000",
        "window: minimize without a target", "window: unknown action", "window: move without x and y",
        "launch: timeout_ms 0", "launch: empty name",
        "power_action: unknown action",
        "interact_element: unknown action",
        "start_process: empty command",
        "sequence: parse error", "sequence: focus step without window services",
        // round 2: the new pre-lease validators (Observation.Validate, InputTools.CheckTarget,
        // UIAutomationService.CheckInteract) on the refusals they now move before the lease
        "click: observe window without element_id", "click: x without y", "type: coordinates and element_id",
        "scroll: x without y", "drag: from_x without from_y", "drag: no destination",
        "interact_element: type without a value", "interact_element: expand with a value", "interact_element: settle_ms over 5000",
    };

    [Theory]
    [MemberData(nameof(ArgumentRefusals))]
    public async Task An_argument_refusal_comes_back_at_once_while_another_call_holds_the_desktop(string call)
    {
        // Another flow holds the lease; the wait bound is 0.3 s. A refusal that waited for the lease
        // would take 0.3 s and come back as the busy TimeoutException instead of the answer.
        var coordinator = new DesktopCoordinator(TimeSpan.FromMilliseconds(300));
        var holder = await HoldElsewhere(coordinator, "type");
        var input = new Mock<IInputService>();
        var uia = new Mock<IUIAutomationService>();
        var window = new Mock<IWindowService>();
        var process = new Mock<IProcessService>();
        var inputTools = new InputTools(input.Object, new Mock<IClipboardService>().Object, uia.Object, coordinator);
        var windowTools = new WindowTools(window.Object, new Mock<IVirtualDesktopService>().Object, coordinator);
        var uiaTools = new UIAutomationTools(uia.Object, coordinator);
        var processTools = new ProcessTools(process.Object, new Mock<IServiceControlService>().Object,
            new Mock<ITaskSchedulerService>().Object, new Mock<IEventLogService>().Object, coordinator);
        var system = Calls.BuildSystemTools(coordinator, out var power);
        var indicator = new Mock<IControlIndicator>();
        var sequence = new SequenceTools(input.Object, new Mock<IClipboardService>().Object, uia.Object, indicator.Object,
            filter: null, window: window.Object, desktops: new Mock<IVirtualDesktopService>().Object, coordinator: coordinator);
        var bareSequence = new SequenceTools(input.Object, new Mock<IClipboardService>().Object, uia.Object, indicator.Object,
            filter: null, window: null, desktops: null, coordinator: coordinator);
        Func<Task> act = call switch
        {
            "click: unknown button" => () => inputTools.Click(x: 1, y: 2, button: "sideways"),
            "click: unknown observe" => () => inputTools.Click(x: 1, y: 2, observe: "bogus"),
            "click: settle_ms below 0" => () => inputTools.Click(x: 1, y: 2, settle_ms: -1),
            "key: repeat 0" => () => inputTools.Key("a", repeat: 0),
            "key: hold_ms over 10000" => () => inputTools.Key("a", hold_ms: 10001),
            "type: pace_ms below 0" => () => inputTools.Type("abc", pace_ms: -1),
            "type: pace_ms over 1000" => () => inputTools.Type("abc", pace_ms: 1001),
            "scroll: unknown direction" => () => inputTools.Scroll("sideways", x: 1, y: 2),
            "scroll: amount over 100" => () => inputTools.Scroll("down", amount: 101, x: 1, y: 2),
            "scroll: amount under -100" => () => inputTools.Scroll("down", amount: -101, x: 1, y: 2),
            "scroll: amount int.MinValue" => () => inputTools.Scroll("down", amount: int.MinValue, x: 1, y: 2),
            "scroll: shift_wheel with up" => () => inputTools.Scroll("up", x: 1, y: 2, shift_wheel: true),
            "drag: duration_ms over 10000" => () => inputTools.Drag(to_x: 5, to_y: 5, duration_ms: 10001),
            "drag: steps 1" => () => inputTools.Drag(to_x: 5, to_y: 5, steps: 1),
            "drag: middle button" => () => inputTools.Drag(to_x: 5, to_y: 5, button: "middle"),
            "hover: duration_ms over 10000" => () => inputTools.Hover(1, 2, duration_ms: 10001),
            "window: minimize without a target" => () => windowTools.Window("minimize"),
            "window: unknown action" => () => windowTools.Window("explode"),
            "window: move without x and y" => () => windowTools.Window("move", title: "Editor"),
            "launch: timeout_ms 0" => () => windowTools.Launch("notepad", timeout_ms: 0),
            "launch: empty name" => () => windowTools.Launch(" "),
            "power_action: unknown action" => () => system.PowerAction("explode", confirm: true),
            "interact_element: unknown action" => () => uiaTools.InteractElement("el_1", "explode"),
            "start_process: empty command" => () => processTools.StartProcess(" "),
            "sequence: parse error" => () => sequence.Sequence("""[{"tool":"powershell","args":{}}]"""),
            "sequence: focus step without window services" => () => bareSequence.Sequence(
                """[{"tool":"key","args":{"key":"a"}},{"tool":"focus","args":{"title":"Editor"}}]"""),
            "click: observe window without element_id" => () => inputTools.Click(x: 1, y: 2, observe: "window"),
            "click: x without y" => () => inputTools.Click(x: 1),
            "type: coordinates and element_id" => () => inputTools.Type("abc", x: 1, y: 2, element_id: "el_1"),
            "scroll: x without y" => () => inputTools.Scroll("down", x: 1),
            "drag: from_x without from_y" => () => inputTools.Drag(from_x: 1, to_x: 5, to_y: 5),
            "drag: no destination" => () => inputTools.Drag(from_x: 1, from_y: 1),
            "interact_element: type without a value" => () => uiaTools.InteractElement("el_1", "type"),
            "interact_element: expand with a value" => () => uiaTools.InteractElement("el_1", "expand", value: "x"),
            "interact_element: settle_ms over 5000" => () => uiaTools.InteractElement("el_1", "invoke", settle_ms: 5001),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, "no such call in the table"),
        };
        var clock = Stopwatch.StartNew();

        await act.Should().ThrowAsync<ArgumentException>("{0} is an argument refusal", call);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(100), "{0} is refused without waiting for the desktop", call);
        coordinator.QueuedCount.Should().Be(0, "{0} never queued", call);
        new Mock[] { input, uia, window, process, power }.SelectMany(m => m.Invocations).Should().BeEmpty("{0} touched nothing", call);
        holder.Dispose();
    }

    public static TheoryData<string> AtTheBounds => new()
    {
        "hover: duration_ms 10000", "type: pace_ms 1000", "scroll: amount 100", "scroll: amount -100",
    };

    [Theory]
    [MemberData(nameof(AtTheBounds))]
    public async Task A_value_at_the_bound_is_accepted(string call)
    {
        var input = new Mock<IInputService>();
        input.Setup(s => s.TypeAsync(It.IsAny<string>(), It.IsAny<TypeOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new TypeResult(3));
        var tools = new InputTools(input.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object);
        input.Setup(s => s.HoverAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        Func<Task> act = call switch
        {
            "hover: duration_ms 10000" => () => tools.Hover(1, 2, duration_ms: 10000),
            "type: pace_ms 1000" => () => tools.Type("abc", pace_ms: 1000),
            "scroll: amount 100" => () => tools.Scroll("down", amount: 100, x: 1, y: 2),
            _ => () => tools.Scroll("down", amount: -100, x: 1, y: 2),
        };

        await act.Should().NotThrowAsync();
        if (call.StartsWith("scroll", StringComparison.Ordinal))
            input.Verify(s => s.ScrollAsync(1, 2, "down", call.EndsWith("-100", StringComparison.Ordinal) ? -100 : 100, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---- review F11: the instant a queued wait gives up --------------------------------------------------

    /// <summary>
    /// The seam the implementer adds: <c>internal Action&lt;string&gt;? OnGivingUp { get; set; }</c> on
    /// <see cref="DesktopCoordinator"/>, invoked with the waiter's action in the timeout/cancel path of
    /// the queued wait BEFORE it takes the lock. Set by reflection so this file compiles without it.
    /// </summary>
    private static void SetOnGivingUp(DesktopCoordinator coordinator, Action<string> hook)
    {
        var seam = typeof(DesktopCoordinator).GetProperty("OnGivingUp", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        seam.Should().NotBeNull("review F11 seam: internal Action<string>? OnGivingUp { get; set; } on DesktopCoordinator");
        seam!.SetValue(coordinator, hook);
    }

    [Fact]
    public async Task A_waiter_granted_at_the_instant_of_its_timeout_gets_the_lease()
    {
        // The holder lets go just as the waiter's bound expires. The waiter WAS granted: it must act,
        // not report "busy" - and certainly not name itself as the call it was waiting for.
        var coordinator = new DesktopCoordinator(TimeSpan.FromMilliseconds(100));
        var holder = await HoldElsewhere(coordinator, "type");
        SetOnGivingUp(coordinator, _ => holder.Dispose());

        var lease = await AsAnotherCaller(() => coordinator.AcquireAsync("click", CancellationToken.None).AsTask()).WaitAsync(Bound);

        lease.Action.Should().Be("click");
        lease.IsNested.Should().BeFalse();
        coordinator.AcquireCount.Should().Be(2);
        var next = AsAnotherCaller(() => coordinator.AcquireAsync("key", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "the granted waiter really holds the desktop");
        lease.Dispose();
        (await next.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task A_waiter_granted_at_the_instant_it_is_cancelled_releases_and_throws()
    {
        var coordinator = new DesktopCoordinator();
        var holder = await HoldElsewhere(coordinator, "type");
        SetOnGivingUp(coordinator, _ => holder.Dispose());
        using var cts = new CancellationTokenSource();
        var waiter = AsAnotherCaller(() => coordinator.AcquireAsync("click", cts.Token).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "the waiter is queued");

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => waiter.WaitAsync(Bound)).Should().ThrowAsync<OperationCanceledException>();
        (await coordinator.AcquireAsync("key", CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(1))).Dispose();
    }

    [Fact]
    public async Task The_busy_message_never_names_the_waiter()
    {
        var coordinator = new DesktopCoordinator(TimeSpan.FromMilliseconds(100));
        var holder = await HoldElsewhere(coordinator, "type");

        var act = () => AsAnotherCaller(() => coordinator.AcquireAsync("waiter-itself", CancellationToken.None).AsTask()).WaitAsync(Bound);

        var ex = (await act.Should().ThrowAsync<TimeoutException>()).Which;
        ex.Message.Should().Contain("(type, running for").And.NotContain("waiter-itself");
        holder.Dispose();
    }

    public static TheoryData<string> ObservationCalls => new()
    {
        "clipboard get", "window list", "window active", "window desktops", "multi_monitor", "wait", "get_state", "snapshot",
    };

    [Theory]
    [MemberData(nameof(ObservationCalls))]
    public async Task Observation_calls_never_take_the_lease(string call)
    {
        var probe = new LeaseProbe();

        await Calls.Make(call, probe.Object).Run();

        probe.Invocations.Should().BeEmpty("{0} is an observation and stays concurrent", call);
    }

    [Fact]
    public async Task Power_action_refusal_comes_before_the_lease()
    {
        // "its refusal paths still apply first": a power_action without confirm is refused at once,
        // not after waiting for the desktop.
        var probe = new LeaseProbe();
        var system = Calls.BuildSystemTools(probe.Object, out var power);

        var act = () => system.PowerAction("lock", confirm: false);

        await act.Should().ThrowAsync<ArgumentException>();
        probe.Invocations.Should().BeEmpty();
        power.Invocations.Should().BeEmpty();
    }

    // ---- the coordinator's own contract --------------------------------------------------------------

    [Fact]
    public void The_default_wait_bound_is_30_seconds()
    {
        DesktopCoordinator.WaitBoundSeconds.Should().Be(30);
        new DesktopCoordinator().WaitBound.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Waiters_are_granted_in_arrival_order()
    {
        var coordinator = new DesktopCoordinator();
        var holder = await HoldElsewhere(coordinator, "hold");
        var order = new List<string>();
        var waiters = new List<Task>();
        foreach (var name in new[] { "w1", "w2", "w3", "w4", "w5" })
        {
            waiters.Add(Task.Run(async () =>
            {
                var lease = await coordinator.AcquireAsync(name, CancellationToken.None);
                lock (order) order.Add(name);
                lease.Dispose();
            }));
            int expected = waiters.Count;
            await Eventually(() => coordinator.QueuedCount == expected, $"{name} is queued");
        }

        holder.Dispose();
        await Task.WhenAll(waiters).WaitAsync(Bound);

        order.Should().Equal(["w1", "w2", "w3", "w4", "w5"], "strict FIFO");
    }

    [Fact]
    public async Task A_nested_acquire_in_the_same_flow_is_a_no_op()
    {
        var coordinator = new DesktopCoordinator();
        var outer = await coordinator.AcquireAsync("sequence", CancellationToken.None);

        var inner = await coordinator.AcquireAsync("click", CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        outer.IsNested.Should().BeFalse();
        inner.IsNested.Should().BeTrue("the flow already holds the desktop");
        inner.Dispose();
        var other = AsAnotherCaller(() => coordinator.AcquireAsync("focus", CancellationToken.None).AsTask());   // a different client: its own flow
        await Eventually(() => coordinator.QueuedCount == 1, "disposing the nested lease released nothing");
        coordinator.AcquireCount.Should().Be(1);
        outer.Dispose();
        (await other.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task A_released_lease_does_not_make_the_next_acquire_nested()
    {
        // The AsyncLocal that marks "this flow holds the desktop" must not outlive the lease: a tool
        // that acquired and released, then acquires again in the same flow, waits like anyone else.
        var coordinator = new DesktopCoordinator();
        var first = await coordinator.AcquireAsync("click", CancellationToken.None);
        first.Dispose();
        var other = await HoldElsewhere(coordinator, "type");

        var again = coordinator.AcquireAsync("key", CancellationToken.None).AsTask();
        await Eventually(() => coordinator.QueuedCount == 1, "the second acquire queued instead of passing as nested");

        again.IsCompleted.Should().BeFalse();
        other.Dispose();
        var lease = await again.WaitAsync(Bound);
        lease.IsNested.Should().BeFalse();
        lease.Dispose();
    }

    [Fact]
    public async Task Work_the_holder_spawns_is_part_of_its_call()
    {
        // The design: the mark flows with the execution context, so a Task.Run inside a holding call
        // gets a nested lease instead of queueing behind its own call (which would deadlock).
        var coordinator = new DesktopCoordinator();
        using var outer = await coordinator.AcquireAsync("sequence", CancellationToken.None);

        var spawned = await Task.Run(() => coordinator.AcquireAsync("click", CancellationToken.None).AsTask()).WaitAsync(Bound);

        spawned.IsNested.Should().BeTrue();
        spawned.Dispose();
        coordinator.AcquireCount.Should().Be(1);
    }

    [Fact]
    public async Task A_child_flow_captured_while_holding_takes_a_real_lease_after_the_release()
    {
        // The stale mark: a flow copied while the holder held the desktop, acquiring only after the
        // holder released, must not ride on the dead lease - it waits like any other caller.
        var coordinator = new DesktopCoordinator();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DesktopLease> child;
        using (await coordinator.AcquireAsync("sequence", CancellationToken.None))
        {
            child = Task.Run(async () =>
            {
                await go.Task;
                return await coordinator.AcquireAsync("click", CancellationToken.None);
            });
        }
        var other = await HoldElsewhere(coordinator, "type");

        go.SetResult();
        await Eventually(() => coordinator.QueuedCount == 1, "the child queued behind the other caller instead of passing as nested");

        child.IsCompleted.Should().BeFalse();
        other.Dispose();
        var lease = await child.WaitAsync(Bound);
        lease.IsNested.Should().BeFalse("the mark died with the lease it was set for");
        coordinator.AcquireCount.Should().Be(3);
        lease.Dispose();
    }

    [Fact]
    public async Task A_context_captured_while_holding_and_run_later_takes_a_real_lease()
    {
        // The same through an explicitly captured ExecutionContext (what a timer or a callback
        // registered during the call would run under).
        var coordinator = new DesktopCoordinator();
        ExecutionContext captured;
        using (await coordinator.AcquireAsync("sequence", CancellationToken.None))
            captured = ExecutionContext.Capture()!;

        Task<DesktopLease>? later = null;
        ExecutionContext.Run(captured, _ => later = coordinator.AcquireAsync("click", CancellationToken.None).AsTask(), null);
        var lease = await later!.WaitAsync(Bound);

        lease.IsNested.Should().BeFalse();
        coordinator.AcquireCount.Should().Be(2, "a real second grant, not a nested pass");
        var another = AsAnotherCaller(() => coordinator.AcquireAsync("key", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "the real lease holds the desktop against others");
        lease.Dispose();
        (await another.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task A_waiter_that_times_out_leaves_the_next_waiter_in_line()
    {
        var coordinator = new DesktopCoordinator(TimeSpan.FromMilliseconds(150));
        var holder = await HoldElsewhere(coordinator, "type");
        var impatient = AsAnotherCaller(() => coordinator.AcquireAsync("w1", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "w1 queued");

        await FluentActions.Awaiting(() => impatient.WaitAsync(Bound)).Should().ThrowAsync<TimeoutException>()
            .WithMessage("*busy*(type, running for*nothing was performed*");
        var next = AsAnotherCaller(() => coordinator.AcquireAsync("w2", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "w2 queued alone");
        holder.Dispose();

        var lease = await next.WaitAsync(Bound);
        lease.Action.Should().Be("w2");
        lease.Dispose();
    }

    [Fact]
    public async Task Disposing_a_lease_twice_releases_once()
    {
        var coordinator = new DesktopCoordinator();
        var lease = await coordinator.AcquireAsync("click", CancellationToken.None);
        var w1 = AsAnotherCaller(() => coordinator.AcquireAsync("w1", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "w1 queued");
        var w2 = AsAnotherCaller(() => coordinator.AcquireAsync("w2", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 2, "w2 queued");

        lease.Dispose();
        var l1 = await w1.WaitAsync(Bound);
        lease.Dispose();
        await Task.Delay(100);

        w2.IsCompleted.Should().BeFalse("a second dispose of a released lease must not release w1's hold");
        l1.Dispose();
        (await w2.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task Abandoned_waiters_never_receive_the_lease()
    {
        // A cancelled waiter that stayed in the queue would be handed the desktop when the holder
        // let go, and nobody would ever release it: every later call would time out.
        var coordinator = new DesktopCoordinator();
        var holder = await HoldElsewhere(coordinator, "hold");
        using var cts = new CancellationTokenSource();
        var cancelled = Task.Run(() => coordinator.AcquireAsync("gone", cts.Token).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "the soon-cancelled waiter is queued");
        await cts.CancelAsync();
        await FluentActions.Awaiting(() => cancelled.WaitAsync(Bound)).Should().ThrowAsync<OperationCanceledException>();
        var next = Task.Run(() => coordinator.AcquireAsync("next", CancellationToken.None).AsTask());
        await Eventually(() => coordinator.QueuedCount == 1, "the next waiter is queued");

        holder.Dispose();

        (await next.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task An_acquire_with_a_cancelled_token_takes_nothing()
    {
        var coordinator = new DesktopCoordinator();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => coordinator.AcquireAsync("click", cts.Token).AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await coordinator.AcquireAsync("key", CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(1))).Dispose();
        coordinator.AcquireCount.Should().Be(1, "the cancelled acquire was never granted");
    }

    // ---- wiring and the advertised surface -----------------------------------------------------------

    [Fact]
    public void The_coordinator_is_registered_as_a_singleton()
    {
        using var provider = Build();

        provider.GetRequiredService<IDesktopCoordinator>().Should().BeOfType<DesktopCoordinator>()
            .And.BeSameAs(provider.GetRequiredService<IDesktopCoordinator>(), "one coordinator for every caller, both transports");
    }

    [Fact]
    public async Task Tools_built_by_the_host_share_the_registered_coordinator()
    {
        // The tool classes are created per call from DI; the optional coordinator parameter must be
        // filled from the singleton, not left null.
        var window = new Mock<IWindowService>();
        using var provider = Build(services =>
        {
            services.AddSingleton(window.Object);
            services.AddSingleton(new Mock<IVirtualDesktopService>().Object);
        });
        var coordinator = (DesktopCoordinator)provider.GetRequiredService<IDesktopCoordinator>();
        var tools = ActivatorUtilities.CreateInstance<WindowTools>(provider);
        var holder = await HoldElsewhere(coordinator, "type");

        var focus = Task.Run(() => tools.Focus("Editor"));
        await Eventually(() => coordinator.QueuedCount == 1, "the DI-built tool queues on the registered coordinator");

        window.Invocations.Should().BeEmpty();
        holder.Dispose();
        await focus.WaitAsync(Bound);
    }

    [Fact]
    public void Descriptions_and_instructions_say_a_focus_does_not_carry_across_calls()
    {
        // Decision 12: nothing holds the desktop between two calls, so dependent steps go in ONE
        // sequence. The sequence and focus descriptions and the server instructions say so.
        ServerInstructions.Text.Should().ContainEquivalentOf(
            "a focus change made by one call does not protect a later call; put dependent steps in one sequence");
        foreach (var (type, method) in new[] { (typeof(SequenceTools), nameof(SequenceTools.Sequence)), (typeof(WindowTools), nameof(WindowTools.Focus)) })
        {
            var description = type.GetMethod(method)!.GetCustomAttribute<DescriptionAttribute>()!.Description;
            description.Should().ContainEquivalentOf("one sequence", "{0} tells the model where dependent steps go", method);
            description.Should().MatchRegex(@"(?i)(later|next|another|separate) call", "{0} says a focus does not carry to a later call", method);
        }
        var sequence = typeof(SequenceTools).GetMethod(nameof(SequenceTools.Sequence))!.GetCustomAttribute<DescriptionAttribute>()!.Description;
        sequence.Should().Contain("focus").And.Contain("switch_to_window", "the allowlist in the description names the new steps");
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private static string Steps(params string[] steps) => "[" + string.Join(",", steps) + "]";

    private static string Focus(string title) => $$$"""{"tool":"focus","args":{"title":"{{{title}}}"}}""";

    private static string TypeStep(string text) => $$$"""{"tool":"type","args":{"text":"{{{text}}}"}}""";

    private static JsonElement Json(string text) => WindowsMcp.Tests.Tools.InputVerb.Json(text);

    /// <summary>
    /// Runs <paramref name="call"/> as a different client: with the execution context NOT flowing, so
    /// an AsyncLocal holder mark of the test's flow does not reach it (Task.Run alone copies the
    /// context, and work a holder spawns is, by design, part of the holder's call).
    /// </summary>
    private static Task<T> AsAnotherCaller<T>(Func<Task<T>> call)
    {
        using (ExecutionContext.SuppressFlow())
            return Task.Run(call);
    }

    /// <summary>Acquire in a flow of its own, so the test's flow does not count as the holder.</summary>
    private static Task<DesktopLease> HoldElsewhere(IDesktopCoordinator coordinator, string action)
        => AsAnotherCaller(async () => await coordinator.AcquireAsync(action, CancellationToken.None)).WaitAsync(Bound);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Bound) throw new TimeoutException($"timed out waiting until {what}");
            await Task.Delay(5);
        }
    }

    /// <summary>Waits for <paramref name="signal"/>; if <paramref name="run"/> ends first, surfaces why.</summary>
    private static async Task Reached(Task signal, Task run, string what)
    {
        var first = await Task.WhenAny(signal, run, Task.Delay(Bound));
        if (first == signal) return;
        if (first == run) await run;   // rethrows the run's failure, which is the real reason
        throw new TimeoutException($"timed out waiting until {what}; the run {(run.IsCompleted ? "ended without reaching it" : "is still going")}");
    }

    private static ServiceProvider Build(Action<IServiceCollection>? replace = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddWindowsMcp(ServerOptions.Stdio);
        replace?.Invoke(builder.Services);
        return builder.Services.BuildServiceProvider();
    }

    private static (string Name, MethodInfo Method)[] ToolMethods() =>
        typeof(InputTools).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.Attr is not null)
            .Select(x => (x.Attr!.Name ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(x.Method.Name), x.Method))
            .ToArray();

    /// <summary>Thrown by <see cref="LeaseProbe"/>'s AcquireAsync: proof the call asked for the lease.</summary>
    private sealed class LeaseTaken(string action, CancellationToken token) : Exception($"the lease was requested for '{action}'")
    {
        public string Action { get; } = action;

        public CancellationToken Token { get; } = token;
    }

    /// <summary>A coordinator that records the request and stops the call there.</summary>
    private sealed class LeaseProbe : Mock<IDesktopCoordinator>
    {
        public LeaseProbe() : base(MockBehavior.Strict)
        {
            Setup(c => c.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string action, CancellationToken token) => throw new LeaseTaken(action, token))
                .Returns(new ValueTask<DesktopLease>(new DesktopLease("never", false, null)));
        }
    }

    /// <summary>One tool call over fresh mocks, and the acting mocks it must not touch before the lease.</summary>
    private sealed record Call(Func<Task> Run, Mock[] Effects);

    private static class Calls
    {
        public static Call Make(string call, IDesktopCoordinator coordinator, CancellationToken ct = default)
        {
            var input = new Mock<IInputService>();
            var clipboard = new Mock<IClipboardService>();
            clipboard.Setup(c => c.GetTextAsync(It.IsAny<CancellationToken>())).ReturnsAsync("x");
            var uia = new Mock<IUIAutomationService>();
            uia.Setup(s => s.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result());
            var window = new Mock<IWindowService>();
            var desktops = new Mock<IVirtualDesktopService>();
            var indicator = new Mock<IControlIndicator>();
            var inputTools = new InputTools(input.Object, clipboard.Object, uia.Object, coordinator);
            var windowTools = new WindowTools(window.Object, desktops.Object, coordinator);
            var uiaTools = new UIAutomationTools(uia.Object, coordinator);
            Mock[] desk = [input, clipboard, uia, window];

            return call switch
            {
                "click" => new(() => inputTools.Click(x: 1, y: 2, ct: ct), desk),
                "drag" => new(() => inputTools.Drag(from_x: 0, from_y: 0, to_x: 5, to_y: 5, ct: ct), desk),
                "hover" => new(() => inputTools.Hover(1, 2, ct: ct), desk),
                "type" => new(() => inputTools.Type("abc", ct: ct), desk),
                "key" => new(() => inputTools.Key("a", ct: ct), desk),
                "shortcut" => new(() => inputTools.Shortcut("ctrl+c", ct: ct), desk),
                "scroll" => new(() => inputTools.Scroll("down", x: 1, y: 2, ct: ct), desk),
                "multi_select" => new(() => inputTools.MultiSelect("""[{"x":1,"y":2}]"""), desk),
                "multi_edit" => new(() => inputTools.MultiEdit("""[{"x":1,"y":2,"text":"a"}]"""), desk),
                "clipboard set" => new(() => inputTools.Clipboard("set", "x"), desk),
                "clipboard get" => new(() => inputTools.Clipboard("get"), desk),
                "wait" => new(() => inputTools.Wait(0.01), desk),
                "focus" => new(() => windowTools.Focus("Editor", ct: ct), desk),
                "switch_to_window" => new(() => windowTools.SwitchToWindow("Editor", ct: ct), desk),
                "launch" => new(() => windowTools.Launch("notepad", ct: ct), desk),
                "window minimize" => new(() => windowTools.Window("minimize", title: "Editor"), desk),
                "window close" => new(() => windowTools.Window("close", hwnd: 0x4242), desk),
                "window move" => new(() => windowTools.Window("move", x: 0, y: 0), desk),
                "window list" => new(() => windowTools.Window("list"), desk),
                "window active" => new(() => windowTools.Window("active"), desk),
                "window desktops" => new(() => windowTools.Window("desktops"), desk),
                "multi_monitor" => new(() => windowTools.MultiMonitor(), desk),
                "interact_element" => new(() => uiaTools.InteractElement("el_1", "invoke"), desk),
                "snapshot" => new(() => uiaTools.Snapshot(), desk),
                "get_state" => new(() => uiaTools.GetState(), desk),
                "file_dialog" => FileDialog(coordinator),
                "start_process" => StartProcess(coordinator, ct),
                "power_action" => PowerAction(coordinator, ct),
                "sequence" => new(() => new SequenceTools(input.Object, clipboard.Object, uia.Object, indicator.Object,
                    filter: null, window: window.Object, desktops: desktops.Object, coordinator: coordinator)
                    .Sequence("""[{"tool":"key","args":{"key":"a"}}]""", ct: ct), desk),
                _ => throw new ArgumentOutOfRangeException(nameof(call), call, "no such call in the table"),
            };
        }

        private static Call FileDialog(IDesktopCoordinator coordinator)
        {
            var fs = new Mock<IFileSystemService>();
            var input = new Mock<IInputService>();
            var tools = new FileTools(fs.Object, input.Object, new Mock<IFileStreamService>().Object, coordinator);
            return new(() => tools.FileDialog("C:/temp/report.txt"), [fs, input]);
        }

        private static Call StartProcess(IDesktopCoordinator coordinator, CancellationToken ct)
        {
            var process = new Mock<IProcessService>();
            var tools = new ProcessTools(process.Object, new Mock<IServiceControlService>().Object,
                new Mock<ITaskSchedulerService>().Object, new Mock<IEventLogService>().Object, coordinator);
            return new(() => tools.StartProcess("notepad.exe", ct: ct), [process]);
        }

        private static Call PowerAction(IDesktopCoordinator coordinator, CancellationToken ct)
        {
            var tools = BuildSystemTools(coordinator, out var power);
            return new(() => tools.PowerAction("lock", confirm: true, ct: ct), [power]);
        }

        public static SystemTools BuildSystemTools(IDesktopCoordinator coordinator, out Mock<IPowerService> power)
        {
            power = new Mock<IPowerService>();
            return new SystemTools(new Mock<IWmiService>().Object, new Mock<IEnvService>().Object, power.Object,
                new Mock<INotificationService>().Object, new Mock<IAudioService>().Object, new Mock<ISecurityService>().Object,
                new Mock<IReliabilityService>().Object, new Mock<IDriverService>().Object, new Mock<ISessionService>().Object, coordinator);
        }
    }

    /// <summary>
    /// Mocked window and input services for two clients, writing to one thread-safe log: a focus
    /// records <c>focus:&lt;title&gt;</c> (and can be held inside), a type records <c>type:&lt;text&gt;</c>.
    /// </summary>
    private sealed class FakeDesk
    {
        private readonly Dictionary<string, Gate> _held = new(StringComparer.Ordinal);
        private bool _takenOver;

        public InputLog Log { get; } = new();
        public Mock<IWindowService> Window { get; } = new();
        public Mock<IInputService> Input { get; } = new();
        public Mock<IControlIndicator> Indicator { get; } = new();

        public FakeDesk()
        {
            Window.Setup(w => w.BringToFrontAsync(It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                .Returns(async (string? title, long? hwnd, CancellationToken _) =>
                {
                    Log.Add($"focus:{title}");
                    Gate? gate;
                    lock (_held) _held.TryGetValue(title ?? "", out gate);
                    if (gate is not null) await gate.Enter();
                    var info = new WindowInfo(title ?? "", hwnd ?? 0x4242, 4242, "app", WindowState.Normal, new Bounds(0, 0, 800, 600), 0, true, false, 0);
                    return new ForegroundResult(info, "exact", 100, false, "SetForegroundWindow", true);
                });
            Input.Setup(s => s.TypeAsync(It.IsAny<string>(), It.IsAny<TypeOptions>(), It.IsAny<CancellationToken>()))
                .Returns((string text, TypeOptions _, CancellationToken _) => { Log.Add($"type:{text}"); return Task.FromResult(new TypeResult(text.Length)); });
            Input.Setup(s => s.ClickAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<MouseButton>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int x, int y, MouseButton b, int c, CancellationToken _) => { Log.Add($"click:{x},{y}"); return Task.FromResult(new ClickResult(x, y, b, c)); });
            Input.Setup(s => s.PressKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string key, CancellationToken _) => { Log.Add($"key:{key}"); return Task.CompletedTask; });
            Input.Setup(s => s.PressShortcutAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string chord, CancellationToken _) => { Log.Add($"shortcut:{chord}"); return Task.CompletedTask; });
            Input.Setup(s => s.ScrollAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns((int x, int y, string d, int a, bool s, CancellationToken _) => { Log.Add($"scroll:{d}"); return Task.CompletedTask; });
            Indicator.SetupGet(i => i.TakeoverPending).Returns(() => Volatile.Read(ref _takenOver));
            Indicator.SetupGet(i => i.TakeoverCount).Returns(() => Volatile.Read(ref _takenOver) ? 1L : 0L);
        }

        /// <summary>The next focus of <paramref name="title"/> stops inside the call until released.</summary>
        public Gate HoldFocus(string title)
        {
            var gate = new Gate();
            lock (_held) _held[title] = gate;
            return gate;
        }

        public void TakeOver() => Volatile.Write(ref _takenOver, true);

        public SequenceTools Sequence(IDesktopCoordinator coordinator)
        {
            var tools = new SequenceTools(Input.Object, new Mock<IClipboardService>().Object, new Mock<IUIAutomationService>().Object,
                Indicator.Object, filter: null, window: Window.Object, desktops: new Mock<IVirtualDesktopService>().Object, coordinator: coordinator);
            tools.InputTools.Delay = (_, _) => Task.CompletedTask;
            return tools;
        }

        public WindowTools WindowTools(IDesktopCoordinator coordinator)
            => new(Window.Object, new Mock<IVirtualDesktopService>().Object, coordinator);
    }

    /// <summary>A point inside a mocked call that signals it was reached and waits to be released.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public Task Enter()
        {
            _reached.TrySetResult();
            return _release.Task;
        }

        public void Release() => _release.TrySetResult();
    }
}
