using System.ComponentModel;
using System.Diagnostics;
using FluentAssertions;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P5 SVC-1 / SVC-2: <c>service start|stop|restart</c> driven through the internal seam (a scripted
/// SCM: control requests, a status that moves on a clock, refusals), so no real service is ever
/// started or stopped. The name used throughout does not exist on any machine, so even a seam that
/// fell through to the real SCM could not change anything.
/// <para>
/// SVC-1: <c>WaitForStatus</c> threw <c>System.ServiceProcess.TimeoutException</c>, which is a
/// <see cref="SystemException"/>, not a <see cref="TimeoutException"/>, so the client saw the
/// masked "An error occurred invoking 'service'"; and the token never reached the wait.
/// SVC-2: restart was stop-then-start, so a refused or slow start left the service stopped and
/// the error did not say so.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public class ServiceControlServiceWaitTests
{
    private const string Svc = "wmcp-fake-svc-p5";

    /// <summary>The refusal <c>ServiceController.Start()/Stop()</c> throws: an IOE around the Win32 error.</summary>
    private static InvalidOperationException Refusal(string verb, int win32) =>
        new($"Cannot {verb} service {Svc} on computer '.'.", new Win32Exception(win32));

    private static string ReasonOf(int win32) => new Win32Exception(win32).Message.TrimEnd('.');

    /// <summary>
    /// A scripted SCM for one service. Control requests are logged in order; the status read is
    /// whatever <see cref="Status"/> says, or what <see cref="StatusRead"/> computes (a clock, a
    /// refusal). <see cref="OnStart"/> / <see cref="OnStop"/> run when a request is accepted.
    /// </summary>
    private sealed class Scm
    {
        private readonly object _gate = new();
        private readonly List<string> _log = new();
        private readonly List<string> _statusAtRequest = new();
        private string _status;

        public Scm(string initial) => _status = initial;

        public string Status
        {
            get { lock (_gate) return _status; }
            set { lock (_gate) _status = value; }
        }

        public Func<Exception?> RefuseStart { get; set; } = () => null;
        public Func<Exception?> RefuseStop { get; set; } = () => null;
        public Action? OnStart { get; set; }
        public Action? OnStop { get; set; }
        public Func<string>? StatusRead { get; set; }

        /// <summary>"Start" / "Stop", in the order the service sent them.</summary>
        public string[] Requests { get { lock (_gate) return _log.ToArray(); } }

        /// <summary>The status the service would have read at the moment each request was sent.</summary>
        public string[] StatusAtRequest { get { lock (_gate) return _statusAtRequest.ToArray(); } }

        public int StatusReads;

        /// <summary>
        /// P5 review F2: when set, the request is logged and then the returned task is what the
        /// control call returns (a task that never completes = an SCM that never answers).
        /// </summary>
        public Func<ServiceAction, Task?>? Pending { get; set; }

        public Task Control(string name, ServiceAction action)
        {
            name.Should().Be(Svc);
            lock (_gate)
            {
                _log.Add(action.ToString());
                _statusAtRequest.Add(PeekStatus());
            }
            var pending = Pending?.Invoke(action);
            if (pending is not null)
                return pending;
            var refusal = action == ServiceAction.Start ? RefuseStart() : RefuseStop();
            if (refusal is not null)
                throw refusal;
            (action == ServiceAction.Start ? OnStart : OnStop)?.Invoke();
            return Task.CompletedTask;
        }

        // The state at a request, for StatusAtRequest only: a scripted read that throws is recorded,
        // not thrown out of the control call.
        private string PeekStatus()
        {
            try { return StatusRead?.Invoke() ?? _status; }
            catch (Exception) { return "<unreadable>"; }
        }

        public string ReadStatus(string name)
        {
            Interlocked.Increment(ref StatusReads);
            return StatusRead?.Invoke() ?? Status;
        }

        /// <summary>From now, the status reads <paramref name="pending"/> for <paramref name="after"/>, then <paramref name="final"/>.</summary>
        public void MoveTo(string pending, string final, TimeSpan after)
        {
            var sw = Stopwatch.StartNew();
            StatusRead = () => sw.Elapsed < after ? pending : final;
            Status = final;
        }

        /// <summary>From now, the status reads <paramref name="state"/> forever (a service that hangs in a pending state).</summary>
        public void StickAt(string state)
        {
            StatusRead = null;
            Status = state;
        }

        /// <summary>From now, each read returns the next of <paramref name="states"/>; the last one sticks.</summary>
        public void Script(params string[] states)
        {
            var next = 0;
            StatusRead = () =>
            {
                var i = Interlocked.Increment(ref next) - 1;
                return states[Math.Min(i, states.Length - 1)];
            };
            Status = states[^1];
        }

        /// <summary>From now, the first <paramref name="failures"/> reads throw <paramref name="error"/>, then it reads <paramref name="then"/>; failures &lt; 0 = always.</summary>
        public void FailReads(Func<Exception> error, int failures = -1, string then = "Running")
        {
            var reads = 0;
            StatusRead = () =>
            {
                var i = Interlocked.Increment(ref reads);
                if (failures < 0 || i <= failures)
                    throw error();
                return then;
            };
            Status = then;
        }
    }

    /// <param name="services">GetServices rows; default: the service itself with the SCM's status.</param>
    /// <param name="devices">GetDevices rows; default: none (never the real GetDevices).</param>
    /// <param name="startType">The SCM start type (F4); default Manual.</param>
    /// <param name="registryStart">The registry Start value; default absent.</param>
    private static ServiceControlService Make(
        Scm scm,
        TimeSpan? deadline = null,
        TimeSpan? poll = null,
        Func<IEnumerable<(string Name, string DisplayName, string Status)>>? services = null,
        Func<IEnumerable<(string Name, string DisplayName, string Status)>>? devices = null,
        Func<string, string>? startType = null,
        Func<string, object?>? registryStart = null) =>
        new(
            services ?? (() => new[] { (Svc, Svc + " display", scm.Status) }),
            n => (Svc, Svc + " display", scm.Status),
            startType ?? (_ => "Manual"),
            registryStart ?? (_ => null),
            control: scm.Control,
            readStatus: scm.ReadStatus,
            waitDeadline: deadline ?? TimeSpan.FromSeconds(5),
            pollInterval: poll ?? TimeSpan.FromMilliseconds(20),
            enumerateDrivers: devices ?? (() => Array.Empty<(string, string, string)>()));

    private static Func<Task> Call(ServiceControlService svc, string action, CancellationToken ct = default) => action switch
    {
        "start" => () => svc.StartAsync(Svc, ct),
        "stop" => () => svc.StopAsync(Svc, ct),
        _ => () => svc.RestartAsync(Svc, ct),
    };

    // ---- SVC-1: the polling wait ------------------------------------------------------------

    [Fact]
    public void Defaults_are_the_plans_15_s_deadline_and_250_ms_poll()
    {
        ServiceControlService.DefaultWaitDeadline.Should().Be(TimeSpan.FromSeconds(15));
        ServiceControlService.DefaultPollInterval.Should().Be(TimeSpan.FromMilliseconds(250));
    }

    [Fact]
    public async Task Start_returns_once_the_service_is_running()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.MoveTo("StartPending", "Running", TimeSpan.FromMilliseconds(200));

        await Make(scm).StartAsync(Svc);

        scm.Requests.Should().Equal("Start");
        scm.StatusReads.Should().BeGreaterThan(1, "the wait polls the status until it reads Running");
    }

    [Fact]
    public async Task Stop_returns_once_the_service_is_stopped()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.MoveTo("StopPending", "Stopped", TimeSpan.FromMilliseconds(200));

        await Make(scm).StopAsync(Svc);

        scm.Requests.Should().Equal("Stop");
        scm.StatusReads.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task Start_timeout_is_a_caller_facing_timeout()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.StickAt("StartPending");
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(1)).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(TimeoutException), "System.ServiceProcess.TimeoutException is masked by ToolErrors");
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
        ex.Message.Should().Contain(Svc).And.Contain("Running").And.Contain("1 s").And.Contain("StartPending");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900)).And.BeLessThan(TimeSpan.FromSeconds(5),
            "the injected deadline bounds the wait, not the 15 s default");
        scm.Requests.Should().Equal("Start");
    }

    [Fact]
    public async Task Stop_timeout_is_a_caller_facing_timeout()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("StopPending");

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(1)).Invoking(s => s.StopAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.GetType().Should().Be(typeof(TimeoutException));
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
        ex.Message.Should().Contain(Svc).And.Contain("Stopped").And.Contain("1 s").And.Contain("StopPending");
        scm.Requests.Should().Equal("Stop");
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Cancel_ends_the_wait(string action)
    {
        var scm = new Scm(action == "start" ? "Stopped" : "Running");
        scm.OnStart = () => scm.StickAt("StartPending");
        scm.OnStop = () => scm.StickAt("StopPending");
        // The production poll interval: Task.Delay(250 ms, ct) must observe the token, not finish the nap.
        var svc = Make(scm, deadline: TimeSpan.FromSeconds(10), poll: TimeSpan.FromMilliseconds(250));
        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        TimeSpan cancelledAt = default;
        cts.Token.Register(() => cancelledAt = sw.Elapsed);
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Call(svc, action, cts.Token).Should().ThrowAsync<OperationCanceledException>();
        var thrownAt = sw.Elapsed;

        cancelledAt.Should().BeGreaterThan(TimeSpan.Zero, "the token was cancelled during the wait");
        (thrownAt - cancelledAt).Should().BeLessThan(TimeSpan.FromMilliseconds(300), "cancellation ends the wait at once");
        scm.Requests.Should().HaveCount(1, "the request was sent before the cancel; the wait is what was cancelled");
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("restart")]
    public async Task Cancelled_before_the_call_sends_nothing(string action)
    {
        var scm = new Scm("Running");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Call(Make(scm), action, cts.Token).Should().ThrowAsync<OperationCanceledException>();

        scm.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(5)]     // ERROR_ACCESS_DENIED
    [InlineData(1058)]  // ERROR_SERVICE_DISABLED
    [InlineData(1056)]  // ERROR_SERVICE_ALREADY_RUNNING
    public async Task Start_denied_names_the_reason(int win32)
    {
        var scm = new Scm("Stopped") { RefuseStart = () => Refusal("start", win32) };
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;
        sw.Stop();

        ex.Message.Should().Contain(Svc).And.Contain("start").And.Contain(ReasonOf(win32),
            "today's \"Cannot start service X on computer '.'\" hides the reason");
        InnerChain(ex).OfType<Win32Exception>().Should().ContainSingle(w => w.NativeErrorCode == win32, "the inner exception is kept");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "a refused request is not waited on");
    }

    [Theory]
    [InlineData(5)]     // ERROR_ACCESS_DENIED
    [InlineData(1051)]  // ERROR_DEPENDENT_SERVICES_RUNNING
    [InlineData(1062)]  // ERROR_SERVICE_NOT_ACTIVE
    public async Task Stop_denied_names_the_reason(int win32)
    {
        var scm = new Scm("Running") { RefuseStop = () => Refusal("stop", win32) };

        var ex = (await Make(scm).Invoking(s => s.StopAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain(Svc).And.Contain("stop").And.Contain(ReasonOf(win32));
        InnerChain(ex).OfType<Win32Exception>().Should().ContainSingle(w => w.NativeErrorCode == win32);
    }

    // ---- SVC-2: restart says what state it left ---------------------------------------------

    [Fact]
    public async Task Restart_stops_then_starts_once_the_service_is_stopped()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.MoveTo("StopPending", "Stopped", TimeSpan.FromMilliseconds(200));
        scm.OnStart = () => scm.MoveTo("StartPending", "Running", TimeSpan.FromMilliseconds(200));

        await Make(scm).RestartAsync(Svc);

        scm.Requests.Should().Equal("Stop", "Start");
        scm.StatusAtRequest[1].Should().Be("Stopped", "start is sent only after the stop wait saw Stopped");
    }

    [Fact]
    public async Task Restart_gives_stop_and_start_their_own_deadlines()
    {
        // 0.7 s + 0.7 s is over one 1 s deadline but inside two: each wait has its own.
        var scm = new Scm("Running");
        scm.OnStop = () => scm.MoveTo("StopPending", "Stopped", TimeSpan.FromMilliseconds(700));
        scm.OnStart = () => scm.MoveTo("StartPending", "Running", TimeSpan.FromMilliseconds(700));

        await Make(scm, deadline: TimeSpan.FromSeconds(1)).RestartAsync(Svc);

        scm.Requests.Should().Equal("Stop", "Start");
    }

    [Fact]
    public async Task Restart_reports_a_service_left_stopped()
    {
        var scm = new Scm("Running") { RefuseStart = () => Refusal("start", 5) };
        scm.OnStop = () => scm.StickAt("Stopped");

        var ex = (await Make(scm).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain(Svc).And.Contain("was stopped but could not be started").And.Contain(ReasonOf(5));
        ex.Message.Should().Contain("now Stopped", "the message ends with the refreshed status");
        ex.Message.Should().Contain("service start", "it says how to recover once the cause is fixed");
        ex.InnerException.Should().NotBeNull("the inner exception is kept");
        InnerChain(ex).OfType<Win32Exception>().Should().ContainSingle(w => w.NativeErrorCode == 5);
        scm.Requests.Should().Equal("Stop", "Start");
    }

    [Fact]
    public async Task Restart_cancelled_after_stop_still_starts()
    {
        using var cts = new CancellationTokenSource();
        var scm = new Scm("Running");
        // The token is cancelled the moment the stop request is accepted.
        scm.OnStop = () => { scm.StickAt("Stopped"); cts.Cancel(); };
        scm.OnStart = () => scm.StickAt("Running");

        await Make(scm).Invoking(s => s.RestartAsync(Svc, cts.Token)).Should().ThrowAsync<OperationCanceledException>(
            "a pending cancellation is honoured only after the one start attempt");

        scm.Requests.Should().Equal("Stop", "Start");
    }

    [Fact]
    public async Task Restart_cancelled_during_stop_pending_still_starts()
    {
        using var cts = new CancellationTokenSource();
        var scm = new Scm("Running");
        scm.OnStop = () =>
        {
            scm.MoveTo("StopPending", "Stopped", TimeSpan.FromSeconds(2));
            cts.CancelAfter(TimeSpan.FromMilliseconds(500));
        };
        scm.OnStart = () => scm.StickAt("Running");
        var sw = Stopwatch.StartNew();

        await Make(scm, deadline: TimeSpan.FromSeconds(5), poll: TimeSpan.FromMilliseconds(50))
            .Invoking(s => s.RestartAsync(Svc, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        sw.Stop();

        scm.Requests.Should().Equal("Stop", "Start");
        scm.StatusAtRequest[1].Should().Be("Stopped", "the stop wait ran on past the cancel until the service was Stopped");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(1900), "the stop wait did not end at the 0.5 s cancel");
    }

    [Fact]
    public async Task Restart_cancelled_before_stop_changes_nothing()
    {
        var scm = new Scm("Running");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Make(scm).Invoking(s => s.RestartAsync(Svc, cts.Token)).Should().ThrowAsync<OperationCanceledException>();

        scm.Requests.Should().BeEmpty("neither stop nor start is attempted");
        scm.Status.Should().Be("Running");
    }

    [Fact]
    public async Task Restart_does_not_start_when_stop_failed()
    {
        var scm = new Scm("Running") { RefuseStop = () => Refusal("stop", 1051) };

        var ex = (await Make(scm).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        scm.Requests.Should().Equal("Stop");
        ex.Message.Should().Contain(Svc).And.Contain("stop").And.Contain(ReasonOf(1051));
        ex.Message.Should().Contain("now Running", "a refused stop is reported with the refreshed status");
    }

    [Fact]
    public async Task Restart_stop_timeout_reports_the_refreshed_state()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("StopPending");

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(1)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain("now StopPending");
        scm.Requests.Should().Equal(new[] { "Stop" }, "start is never attempted after a stop that did not finish");
    }

    [Fact]
    public async Task Restart_start_timeout_reports_the_refreshed_state()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("Stopped");
        scm.OnStart = () => scm.StickAt("StartPending");

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(1)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain("was stopped").And.Contain("now StartPending");
        ex.Message.Should().NotContain("now Stopped", "a start that timed out may still finish; the message says what it read");
        ex.InnerException.Should().NotBeNull("the inner exception is kept");
        scm.Requests.Should().Equal("Stop", "Start");
    }

    [Fact]
    public async Task Restart_reports_an_unreadable_state()
    {
        var scm = new Scm("Running");
        var startSent = false;
        scm.OnStop = () => scm.Status = "Stopped";   // keeps the StatusRead below in place
        scm.RefuseStart = () => { startSent = true; return Refusal("start", 5); };
        scm.StatusRead = () => Volatile.Read(ref startSent)
            ? throw new InvalidOperationException($"Cannot open {Svc} service on computer '.'.", new Win32Exception(5))
            : scm.Status;

        // No enumeration lists the service either (P5 review F3 answers a denied read from them).
        var ex = (await Make(scm, services: () => Array.Empty<(string, string, string)>()).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain("was stopped but could not be started").And.Contain(ReasonOf(5));
        ex.Message.Should().Contain("could not be read", "the refreshed status query failed too, and the message says so");
        ex.Message.Should().NotContain("now Stopped").And.NotContain("now Running");
    }

    /// <summary>
    /// Resolved ambiguity: once the stop is accepted, the start step runs before a pending cancel is
    /// honoured — so a start that FAILS in that window is reported (the service is left stopped and
    /// the caller must hear it), not replaced by <see cref="OperationCanceledException"/>.
    /// </summary>
    [Fact]
    public async Task Restart_cancelled_after_stop_and_start_refused_reports_the_service_left_stopped()
    {
        using var cts = new CancellationTokenSource();
        var scm = new Scm("Running") { RefuseStart = () => Refusal("start", 5) };
        scm.OnStop = () => { scm.StickAt("Stopped"); cts.Cancel(); };

        var ex = (await Make(scm).Invoking(s => s.RestartAsync(Svc, cts.Token))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain("was stopped but could not be started").And.Contain("now Stopped");
        scm.Requests.Should().Equal("Stop", "Start");
    }

    /// <summary>
    /// The post-cancel start runs without the token but with its own deadline: a start that never
    /// reaches Running ends at that deadline with the left-stopped timeout, not an endless wait.
    /// </summary>
    [Fact]
    public async Task Restart_cancelled_after_stop_bounds_the_start_by_its_own_deadline()
    {
        using var cts = new CancellationTokenSource();
        var scm = new Scm("Running");
        scm.OnStop = () => { scm.StickAt("Stopped"); cts.Cancel(); };
        scm.OnStart = () => scm.StickAt("StartPending");
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(1)).Invoking(s => s.RestartAsync(Svc, cts.Token))
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.Message.Should().Contain("was stopped").And.Contain("now StartPending");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900)).And.BeLessThan(TimeSpan.FromSeconds(5));
    }

    // ---- GREEN close-out: message shapes, the deadline's edges, refusal unwrapping -----------

    [Fact]
    public async Task Start_timeout_message_is_exact()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.StickAt("StartPending");

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(300)).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.Message.Should().Be($"Service '{Svc}' did not reach Running within 0.3 s; it is now StartPending.");
    }

    /// <summary>A non-integral deadline prints as itself, with an invariant decimal point, under any culture.</summary>
    [Fact]
    public async Task Timeout_message_formats_a_fractional_deadline_invariantly()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("StopPending");
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.StopAsync(Svc))
                .Should().ThrowAsync<TimeoutException>()).Which;

            ex.Message.Should().Contain("within 0.5 s;").And.NotContain("0,5");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>The last nap is clamped to the time left: a poll interval longer than the deadline does not stretch the wait.</summary>
    [Fact]
    public async Task Wait_never_sleeps_past_the_deadline()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.StickAt("StartPending");
        var sw = Stopwatch.StartNew();

        await Make(scm, deadline: TimeSpan.FromMilliseconds(300), poll: TimeSpan.FromSeconds(10))
            .Invoking(s => s.StartAsync(Svc)).Should().ThrowAsync<TimeoutException>();
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "the 10 s poll interval is cut to the 0.3 s left");
        scm.StatusReads.Should().BeGreaterThanOrEqualTo(2, "the status is read once more after the clamped nap");
    }

    /// <summary>
    /// The read comes before the deadline check: a service that reaches the target state at the
    /// deadline (read on the one clamped nap's far side) is a success, not a timeout.
    /// </summary>
    [Fact]
    public async Task Wait_reaching_the_state_at_the_deadline_succeeds()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.MoveTo("StartPending", "Running", TimeSpan.FromMilliseconds(300));

        await Make(scm, deadline: TimeSpan.FromMilliseconds(300), poll: TimeSpan.FromSeconds(10)).StartAsync(Svc);

        scm.Requests.Should().Equal("Start");
    }

    // Start_status_poll_failure_propagates (a failing status read passed straight through) is
    // replaced by the P5 review F3 rows below: a read failure inside a wait is retried until the
    // deadline, and the timeout then says the state could not be read.

    [Fact]
    public async Task Refusal_message_is_exact()
    {
        var scm = new Scm("Stopped") { RefuseStart = () => Refusal("start", 1058) };

        var ex = (await Make(scm).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().StartWith($"Could not start service '{Svc}': {ReasonOf(1058)}.");
        ex.InnerException.Should().BeOfType<InvalidOperationException>().Which.InnerException
            .Should().BeOfType<Win32Exception>().Which.NativeErrorCode.Should().Be(1058);
    }

    [Fact]
    public async Task Bare_win32_refusal_is_wrapped_with_its_reason()
    {
        var denied = new Win32Exception(5);
        var scm = new Scm("Running") { RefuseStop = () => denied };

        var ex = (await Make(scm).Invoking(s => s.StopAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().StartWith($"Could not stop service '{Svc}': {ReasonOf(5)}.");
        ex.InnerException.Should().BeSameAs(denied);
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
    }

    [Fact]
    public async Task Refusal_reason_is_unwrapped_through_a_nested_invalid_operation()
    {
        var nested = new InvalidOperationException("outer wrapper",
            new InvalidOperationException($"Cannot start service {Svc} on computer '.'.", new Win32Exception(1058)));
        var scm = new Scm("Stopped") { RefuseStart = () => nested };

        var ex = (await Make(scm).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().StartWith($"Could not start service '{Svc}': {ReasonOf(1058)}.");
        ex.Message.Should().NotContain("outer wrapper");
        ex.InnerException.Should().BeSameAs(nested);
    }

    [Fact]
    public async Task Refusal_without_a_win32_reason_uses_its_own_message()
    {
        var scm = new Scm("Stopped") { RefuseStart = () => new InvalidOperationException("Service is marked for deletion.") };

        var ex = (await Make(scm).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().StartWith($"Could not start service '{Svc}': Service is marked for deletion.");
    }

    [Fact]
    public async Task Control_failure_that_is_not_a_refusal_is_not_rewrapped()
    {
        var scm = new Scm("Stopped") { RefuseStart = () => new ArgumentException("bad name", "name") };

        await Make(scm).Invoking(s => s.StartAsync(Svc)).Should().ThrowAsync<ArgumentException>().WithMessage("bad name*");
    }

    /// <summary>
    /// SUSPECTED DEFECT (description vs behaviour). The <c>service</c> tool description says "a timeout
    /// or a refusal (access denied, disabled, dependent services) says why and what state the service
    /// is in now". A timeout does ("; it is now S."); a plain start/stop refusal only says why
    /// ("Could not start service 'X': reason."). Either append the state sentence to the start/stop
    /// refusal (restart's stop refusal already does) or reword the description and send this test
    /// back to test-agent.
    /// </summary>
    [Theory]
    [InlineData("start", 5, "Stopped")]
    [InlineData("stop", 1051, "Running")]
    public async Task Refusal_says_what_state_the_service_is_in_now(string verb, int win32, string state)
    {
        var scm = new Scm(state)
        {
            RefuseStart = () => Refusal("start", win32),
            RefuseStop = () => Refusal("stop", win32),
        };

        var ex = (await Call(Make(scm), verb).Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain(ReasonOf(win32)).And.Contain($"It is now {state}.",
            "the tool description promises the current state with every refusal");
    }

    [Fact]
    public async Task Restart_stop_refusal_message_is_exact()
    {
        var scm = new Scm("Running") { RefuseStop = () => Refusal("stop", 1051) };

        var ex = (await Make(scm).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Be($"Could not stop service '{Svc}': {ReasonOf(1051)}. It is now Running.");
        ex.InnerException.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().StartWith("Could not stop service");
    }

    [Fact]
    public async Task Restart_stop_timeout_says_it_was_not_started_again()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("StopPending");

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.Message.Should().Be(
            $"Service '{Svc}' did not reach Stopped within 0.5 s while restarting, so it was not started again. It is now StopPending.");
        ex.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task Restart_start_refusal_message_is_exact()
    {
        var scm = new Scm("Running") { RefuseStart = () => Refusal("start", 1058) };
        scm.OnStop = () => scm.StickAt("Stopped");

        var ex = (await Make(scm).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Be(
            $"Service '{Svc}' was stopped but could not be started again: {ReasonOf(1058)}. It is now Stopped. " +
            "Start it with `service start` once the cause is fixed.");
    }

    [Fact]
    public async Task Restart_start_timeout_message_names_the_deadline_and_the_state()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("Stopped");
        scm.OnStart = () => scm.StickAt("StartPending");

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.Message.Should().StartWith(
            $"Service '{Svc}' was stopped and then started, but did not reach Running within 0.5 s. It is now StartPending. ");
        ex.Message.Should().Contain("service status").And.Contain("service start");
    }

    /// <summary>
    /// A cancel that arrives while the restart's START is pending does not cut the start wait
    /// short: the wait runs until the service is Running, and only then is the cancel honoured.
    /// </summary>
    [Fact]
    public async Task Restart_cancelled_during_start_pending_still_finishes_the_start()
    {
        using var cts = new CancellationTokenSource();
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("Stopped");
        scm.OnStart = () =>
        {
            scm.MoveTo("StartPending", "Running", TimeSpan.FromSeconds(1));
            cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        };
        var sw = Stopwatch.StartNew();

        await Make(scm, deadline: TimeSpan.FromSeconds(5), poll: TimeSpan.FromMilliseconds(50))
            .Invoking(s => s.RestartAsync(Svc, cts.Token)).Should().ThrowAsync<OperationCanceledException>(
                "the cancel is honoured once the start has finished");
        sw.Stop();
        var reads = scm.StatusReads;

        scm.Requests.Should().Equal("Stop", "Start");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900), "the start wait ran on past the 0.2 s cancel until Running");
        scm.ReadStatus(Svc).Should().Be("Running");
        reads.Should().BeGreaterThan(4, "the start wait kept polling after the cancel");
    }

    // ---- P5 review F2: the control call itself is bounded ------------------------------------
    // ServiceController.Stop() (no argument) stopped running dependants first, each through a 30 s
    // WaitForStatus, and threw System.ServiceProcess.TimeoutException; the request could also simply
    // not come back. Now: Stop(false), and await control(...).WaitAsync(deadline, ct).

    /// <summary>
    /// An SCM that never answers the request: the control call's task does not complete until the
    /// test itself is aborted (its xUnit timeout cancels <paramref name="testAborted"/>).
    /// </summary>
    private static Task NeverAnswers(CancellationToken testAborted) => Task.Delay(Timeout.Infinite, testAborted);

    [Fact(Timeout = 15_000)]
    public async Task Start_request_that_never_returns_is_a_caller_facing_timeout_with_exact_text()
    {
        var testAborted = TestContext.Current.CancellationToken;
        var scm = new Scm("Stopped") { Pending = _ => NeverAnswers(testAborted) };
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(TimeoutException));
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
        ex.Message.Should().Be(
            $"Service '{Svc}' did not respond to the start request within 0.5 s; the request may still complete. It is now Stopped.");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(400)).And.BeLessThan(TimeSpan.FromSeconds(3),
            "the deadline bounds the control call, not only the wait after it");
        scm.Requests.Should().Equal("Start");
    }

    [Theory(Timeout = 15_000)]
    [InlineData("start", "Stopped")]
    [InlineData("stop", "Running")]
    public async Task Request_that_never_returns_ends_at_the_deadline(string verb, string state)
    {
        var testAborted = TestContext.Current.CancellationToken;
        var scm = new Scm(state) { Pending = _ => NeverAnswers(testAborted) };
        var sw = Stopwatch.StartNew();

        var ex = (await Call(Make(scm, deadline: TimeSpan.FromMilliseconds(500)), verb)
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain($"did not respond to the {verb} request within 0.5 s")
            .And.Contain("may still complete").And.Contain($"It is now {state}.");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        scm.Requests.Should().HaveCount(1);
    }

    /// <summary>
    /// A System.ServiceProcess.TimeoutException out of the control call (what Stop() threw while it
    /// waited on dependants) is a SystemException the client only ever saw masked. It becomes a
    /// System.TimeoutException with the same kind of message. Resolved ambiguity: the original is
    /// kept as the inner exception, as every other wrap here keeps it.
    /// </summary>
    [Theory]
    [InlineData("start", "Stopped")]
    [InlineData("stop", "Running")]
    public async Task Service_process_timeout_from_the_request_becomes_a_caller_facing_timeout(string verb, string state)
    {
        var spTimeout = new System.ServiceProcess.TimeoutException("Time out has expired and the operation has not been completed.");
        var scm = new Scm(state) { RefuseStart = () => spTimeout, RefuseStop = () => spTimeout };

        var ex = (await Call(Make(scm), verb).Should().ThrowAsync<TimeoutException>()).Which;

        ex.GetType().Should().Be(typeof(TimeoutException), "System.ServiceProcess.TimeoutException is masked by ToolErrors");
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
        ex.Message.Should().Contain($"Service '{Svc}'").And.Contain($"{verb} request").And.Contain($"It is now {state}.");
        InnerChain(ex).Should().Contain(spTimeout);
    }

    [Theory(Timeout = 15_000)]
    [InlineData("start", "Stopped")]
    [InlineData("stop", "Running")]
    public async Task Cancel_ends_a_request_that_has_not_returned(string verb, string state)
    {
        var testAborted = TestContext.Current.CancellationToken;
        var scm = new Scm(state) { Pending = _ => NeverAnswers(testAborted) };
        var svc = Make(scm, deadline: TimeSpan.FromSeconds(10));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(testAborted);
        var sw = Stopwatch.StartNew();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Call(svc, verb, cts.Token).Should().ThrowAsync<OperationCanceledException>();
        var thrownAt = sw.Elapsed;

        // Timed from the start: WaitAsync completes inline on the cancelling thread, so a callback
        // registered by the test may run after the assertion would read it.
        thrownAt.Should().BeGreaterThan(TimeSpan.FromMilliseconds(250), "it ended because of the cancel")
            .And.BeLessThan(TimeSpan.FromMilliseconds(600), "a cancelled start/stop returns at once and leaves the request in flight");
        scm.Requests.Should().HaveCount(1);
    }

    [Fact(Timeout = 15_000)]
    public async Task Restart_whose_stop_request_never_returns_times_out_and_does_not_start()
    {
        var testAborted = TestContext.Current.CancellationToken;
        var scm = new Scm("Running") { Pending = a => a == ServiceAction.Stop ? NeverAnswers(testAborted) : null };
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain("stop");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        scm.Requests.Should().Equal(new[] { "Stop" }, "start is never attempted after a stop that was not answered");
    }

    /// <summary>
    /// Inside restart, once the stop is accepted, the start request is bounded by the deadline with
    /// CancellationToken.None: a cancel does not cut it short, and an unanswered start still ends.
    /// </summary>
    [Fact(Timeout = 15_000)]
    public async Task Restart_whose_start_request_never_returns_ends_at_the_deadline_even_when_cancelled()
    {
        var testAborted = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var scm = new Scm("Running") { Pending = a => a == ServiceAction.Start ? NeverAnswers(testAborted) : null };
        scm.OnStop = () => { scm.StickAt("Stopped"); cts.Cancel(); };
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.RestartAsync(Svc, cts.Token))
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain("was stopped").And.Contain("It is now Stopped");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(400), "the cancel did not cut the start request short")
            .And.BeLessThan(TimeSpan.FromSeconds(3), "the start request is bounded by its own deadline");
        scm.Requests.Should().Equal("Stop", "Start");
    }

    // ---- P5 review F3: a status read that fails inside a wait is retried --------------------

    private static InvalidOperationException ReadFailure(int win32) =>
        new($"Cannot open {Svc} service on computer '.'.", new Win32Exception(win32));

    [Fact]
    public async Task Start_wait_retries_a_status_read_that_fails()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(1722), failures: 2, then: "Running");

        await Make(scm).StartAsync(Svc);

        scm.Requests.Should().Equal("Start");
        scm.StatusReads.Should().BeGreaterThanOrEqualTo(3, "two failed reads, then the one that saw Running");
    }

    /// <summary>
    /// A read that never succeeds ends at the deadline with a TimeoutException that says the state
    /// could not be read and why, not "it is now S". 1060 (deleted), 1722 (RPC) and 5 for a service
    /// neither enumeration lists are all retried.
    /// </summary>
    [Theory]
    [InlineData(1060)]
    [InlineData(1722)]
    [InlineData(5)]
    public async Task Start_wait_whose_status_reads_always_fail_times_out_saying_the_state_could_not_be_read(int win32)
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(win32));
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500),
                services: () => new[] { ("Other", "Other display", "Running") })
            .Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(TimeoutException));
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
        ex.Message.Should().Contain(Svc).And.Contain("Running").And.Contain("could not be read").And.Contain(ReasonOf(win32));
        ex.Message.Should().NotContainEquivalentOf("it is now");
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(400), "the failing read is retried until the deadline");
        scm.StatusReads.Should().BeGreaterThan(2);
    }

    [Fact]
    public async Task Stop_wait_whose_status_reads_always_fail_times_out_saying_the_state_could_not_be_read()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.FailReads(() => ReadFailure(1722));

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.StopAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.Message.Should().Contain(Svc).And.Contain("Stopped").And.Contain("could not be read");
    }

    [Fact]
    public async Task Status_read_denied_inside_a_wait_is_answered_from_the_service_enumeration()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(5), then: "Running");
        var listed = 0;

        // GetServices returns the canonical name; the match is by name, case-insensitively.
        await Make(scm, services: () => { Interlocked.Increment(ref listed); return new[] { (Svc.ToUpperInvariant(), "display", "Running") }; })
            .StartAsync(Svc);

        scm.Requests.Should().Equal("Start");
        listed.Should().BeGreaterThan(0, "the denied read was answered from GetServices");
    }

    [Fact]
    public async Task Status_read_denied_inside_a_wait_is_answered_from_the_driver_enumeration()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(5), then: "Running");
        var devices = 0;

        await Make(scm,
                services: () => new[] { ("Other", "Other display", "Stopped") },
                devices: () => { Interlocked.Increment(ref devices); return new[] { (Svc, "display", "Running") }; })
            .StartAsync(Svc);

        devices.Should().BeGreaterThan(0, "not in GetServices: GetDevices answers");
    }

    /// <summary>GREEN close-out: GetServices failing inside the fallback does not end it; GetDevices still answers.</summary>
    [Fact]
    public async Task Status_read_denied_inside_a_wait_survives_a_failing_service_enumeration()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(5), then: "Running");

        await Make(scm,
                services: () => throw new InvalidOperationException("Cannot open Service Control Manager on computer '.'."),
                devices: () => new[] { (Svc, "display", "Running") })
            .StartAsync(Svc);

        scm.Requests.Should().Equal("Start");
    }

    [Fact]
    public async Task Restart_stop_wait_whose_status_reads_always_fail_times_out_with_the_restart_wording()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.FailReads(() => ReadFailure(1722));

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain("while restarting, so it was not started again").And.Contain("could not be read");
        scm.Requests.Should().Equal(new[] { "Stop" }, "start is not attempted");
    }

    [Fact]
    public async Task Restart_start_wait_whose_status_reads_always_fail_times_out_with_the_restart_wording()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(1722));

        var ex = (await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>()).Which;

        ex.GetType().Should().Be(typeof(TimeoutException));
        ex.Message.Should().Contain(Svc).And.Contain("was stopped and then started").And.Contain("could not be read");
        scm.Requests.Should().Equal("Stop", "Start");
    }

    [Fact]
    public async Task Cancel_ends_a_wait_whose_status_reads_fail()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.FailReads(() => ReadFailure(1722));
        var svc = Make(scm, deadline: TimeSpan.FromSeconds(10), poll: TimeSpan.FromMilliseconds(250));
        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        await svc.Invoking(s => s.StartAsync(Svc, cts.Token)).Should().ThrowAsync<OperationCanceledException>();

        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(250)).And.BeLessThan(TimeSpan.FromMilliseconds(600),
            "a wait whose reads fail still observes the token");
    }

    // ---- P5 review F4: restart refuses a Disabled service before sending anything ----------

    [Fact]
    public async Task Restart_refuses_a_disabled_service_before_sending_anything()
    {
        var scm = new Scm("Running");

        var ex = (await Make(scm, startType: _ => "Disabled").Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain(Svc).And.Contain("Disabled");
        scm.Requests.Should().BeEmpty("stopping a service that cannot be started again would leave it stopped");
    }

    /// <summary>Resolved ambiguity: "Disabled" is the start type list/status report, so the registry fallback counts too.</summary>
    [Fact]
    public async Task Restart_refuses_a_service_the_registry_says_is_disabled()
    {
        var scm = new Scm("Running");

        var ex = (await Make(scm,
                startType: n => throw new InvalidOperationException($"Cannot open {n} service on computer '.'.", new Win32Exception(5)),
                registryStart: _ => 4)
            .Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().Contain(Svc).And.Contain("Disabled");
        scm.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_of_a_service_whose_start_type_is_unknown_still_runs()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("Stopped");
        scm.OnStart = () => scm.StickAt("Running");

        await Make(scm,
                startType: n => throw new InvalidOperationException($"Cannot open {n} service on computer '.'.", new Win32Exception(5)),
                registryStart: _ => null)
            .RestartAsync(Svc);

        scm.Requests.Should().Equal("Stop", "Start");
    }

    // ---- P5 review F7: a start that dies fails fast -----------------------------------------

    [Fact]
    public async Task Start_that_stops_after_start_pending_fails_at_once()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.Script("StartPending", "StartPending", "Stopped");
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(10)).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;
        sw.Stop();

        ex.GetType().Should().Be(typeof(InvalidOperationException));
        ex.Message.Should().StartWith($"Service '{Svc}' stopped while starting");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "the service gave up; waiting out the 10 s deadline tells the caller nothing more");
    }

    /// <summary>Stopped before any pending state is SCM lag, not a failure: the wait goes on.</summary>
    [Fact]
    public async Task Start_that_reads_stopped_before_any_pending_state_keeps_waiting()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.Script("Stopped", "Stopped", "Running");

        await Make(scm).StartAsync(Svc);

        scm.Requests.Should().Equal("Start");
    }

    [Fact]
    public async Task Start_that_never_leaves_stopped_waits_until_the_deadline()
    {
        var scm = new Scm("Stopped");
        scm.OnStart = () => scm.StickAt("Stopped");
        var sw = Stopwatch.StartNew();

        await Make(scm, deadline: TimeSpan.FromMilliseconds(500)).Invoking(s => s.StartAsync(Svc))
            .Should().ThrowAsync<TimeoutException>();
        sw.Stop();

        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public async Task Restart_start_that_stops_after_start_pending_fails_at_once_with_the_restart_wording()
    {
        var scm = new Scm("Running");
        scm.OnStop = () => scm.StickAt("Stopped");
        scm.OnStart = () => scm.Script("StartPending", "StartPending", "Stopped");
        var sw = Stopwatch.StartNew();

        var ex = (await Make(scm, deadline: TimeSpan.FromSeconds(10)).Invoking(s => s.RestartAsync(Svc))
            .Should().ThrowAsync<InvalidOperationException>()).Which;
        sw.Stop();

        ex.Message.Should().Contain(Svc).And.Contain("was stopped").And.Contain("It is now Stopped");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        scm.Requests.Should().Equal("Stop", "Start");
    }

    private static IEnumerable<Exception> InnerChain(Exception ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
            yield return e;
    }
}
