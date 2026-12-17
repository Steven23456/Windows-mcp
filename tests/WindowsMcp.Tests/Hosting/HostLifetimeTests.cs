using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using WindowsMcp.Hosting;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// P1 step 4 (WMCP-10), end to end: the server exe the build copies beside the tests is started over
/// real stdio, asked to run PowerShell, and then killed hard (<see cref="Process.Kill()"/>, not a
/// tree kill - the way a crash or <c>taskkill /F</c> ends it). Within the ownership boundary of
/// step 2, every process still attached to a call's job dies with the server; a process the server
/// reported as left running (<c>ChildrenLeftRunning</c>) does not.
/// <para>
/// Nothing injects input: the only tool calls are <c>powershell</c> (running the committed
/// pipe-holding fixture, which sleeps) and <c>job output</c>. Self-cleaning: every process the test
/// learns about - the server, the job's powershell.exe, the fixture's child - is killed in teardown
/// by PID plus creation time, and the working directory is removed.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class HostLifetimeTests : IDisposable
{
    /// <summary>Generous: the first launch of a fresh build can be held up by Defender scanning.</summary>
    private static readonly TimeSpan StartupBudget = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(150);

    private readonly ProcessReaper _reaper = new();

    public void Dispose() => _reaper.Dispose();

    [Fact]
    public async Task Killed_server_takes_its_attached_children_with_it()
    {
        await using var server = StdioServer.Start(_reaper);
        await server.InitializeAsync();

        var started = await server.CallToolTextAsync(2, "powershell", new
        {
            command = PipeHoldingFixture.Script(childSeconds: 180, parentSleepsAfterSeconds: 180),
            background = true,
        });
        var job = JsonNode.Parse(started)!.AsObject();
        var jobId = job["Id"]!.GetValue<string>();
        var jobParent = _reaper.Track(ProcessIdentity.OfPid(job["Pid"]!.GetValue<int>()));

        // Wait for the fixture to name its child (it is still running: the parent sleeps on).
        ProcessIdentity? child = null;
        var sw = Stopwatch.StartNew();
        for (var id = 3; child is null && sw.Elapsed < CallBudget; id++)
        {
            var output = await server.CallToolTextAsync(id, "job", new { mode = "output", id = jobId });
            child = PipeHoldingFixture.TryParseChild(JsonNode.Parse(output)?["Stdout"]?.GetValue<string>());
            if (child is null) await Task.Delay(500);
        }
        child.Should().NotBeNull("the fixture names its child before going to sleep");
        _reaper.Track(child!);
        jobParent.IsAlive().Should().BeTrue("precondition: the job is still running when the server is killed");
        child!.IsAlive().Should().BeTrue("precondition: the fixture's child is alive and attached");

        server.KillHard();

        (await jobParent.WaitUntilDeadAsync(TimeSpan.FromSeconds(10))).Should().BeTrue(
            "the server's death closes the only handle to the job's job object, and KILL_ON_JOB_CLOSE kills the job's process");
        (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(10))).Should().BeTrue(
            "and the orphaned grandchild, which no tree kill could reach");
    }

    [Fact]
    public async Task Killed_server_leaves_a_detached_child_running()
    {
        await using var server = StdioServer.Start(_reaper);
        await server.InitializeAsync();

        var text = await server.CallToolTextAsync(2, "powershell", new
        {
            command = PipeHoldingFixture.Script(childSeconds: 90, childHoldsPipe: false),
            timeout_seconds = 120,
        });
        var result = JsonNode.Parse(text)!.AsObject();
        var child = _reaper.Track(PipeHoldingFixture.ParseChild(result["Stdout"]?.GetValue<string>()));

        result.ContainsKey("ChildrenLeftRunning").Should().BeTrue(
            "the field is present when non-zero; the response was {0}", text);
        (result["ChildrenLeftRunning"]?.GetValue<int>()).Should().Be(1,
            "the server reports the child it left running; the response was {0}", text);
        (result["OutputIncomplete"]?.GetValue<bool>() ?? false).Should().BeFalse(
            "the child has its own handles, so the trigger here is ChildrenLeftRunning, never OutputIncomplete");
        child.IsAlive().Should().BeTrue("precondition: the detached child is running");

        server.KillHard();
        await Task.Delay(2000);

        child.IsAlive().Should().BeTrue(
            "the flag was cleared before the job handle closed, so the server's later death does not touch a child it reported as left running");
    }

    /// <summary>The server over real stdio, newline-delimited JSON-RPC (the shape of ToolFilterStdioProcessTests' child).</summary>
    private sealed class StdioServer : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly string _workDir;
        private readonly ProcessReaper _reaper;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _responses = new();
        private readonly ConcurrentQueue<string> _stderr = new();

        private StdioServer(Process process, string workDir, ProcessReaper reaper)
        {
            _process = process;
            _workDir = workDir;
            _reaper = reaper;
        }

        private string Stderr => string.Join("\n", _stderr);

        public static StdioServer Start(ProcessReaper reaper)
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "WindowsMcp.exe");
            File.Exists(exe).Should().BeTrue("the test project references the server, so its apphost is copied beside the tests");

            var workDir = Path.Combine(Path.GetTempPath(), "wmcp-hostlifetime-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            var psi = new ProcessStartInfo(exe, "--transport stdio --control-indicator off --flash off")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = workDir,
            };
            foreach (var key in psi.Environment.Keys.ToList())
            {
                if (key.StartsWith(ServerOptions.EnvPrefix, StringComparison.OrdinalIgnoreCase))
                    psi.Environment.Remove(key);
            }

            var process = new Process { StartInfo = psi };
            var server = new StdioServer(process, workDir, reaper);
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) server._stderr.Enqueue(e.Data); };
            process.OutputDataReceived += (_, e) => server.OnStdoutLine(e.Data);
            process.Start().Should().BeTrue();
            reaper.Track(ProcessIdentity.Of(process));
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            return server;
        }

        private void OnStdoutLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            JsonObject? message;
            try { message = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { return; }
            if (message?["id"] is JsonValue id && id.TryGetValue(out int n) && (message.ContainsKey("result") || message.ContainsKey("error")))
                _responses.GetOrAdd(n, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(message);
        }

        private async Task SendAsync(object message)
        {
            await _process.StandardInput.WriteAsync(JsonSerializer.Serialize(message) + "\n");
            await _process.StandardInput.FlushAsync();
        }

        private async Task<JsonObject> RequestAsync(int id, string method, object @params, TimeSpan budget)
        {
            var response = _responses.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            await SendAsync(new { jsonrpc = "2.0", id, method, @params });
            _ = await Task.WhenAny(response.Task, _process.WaitForExitAsync(), Task.Delay(budget));
            response.Task.IsCompleted.Should().BeTrue(
                "the server must answer '{0}' (id {1}) within {2}; it {3}. stderr so far:\n{4}",
                method, id, budget, _process.HasExited ? $"exited with code {_process.ExitCode}" : "has not answered", Stderr);
            return await response.Task;
        }

        public async Task InitializeAsync()
        {
            var init = await RequestAsync(1, "initialize", new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "wmcp-hostlifetime-test", version = "1.0" },
            }, StartupBudget);
            init["error"].Should().BeNull("initialize succeeds; it got {0}", init.ToJsonString());
            await SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });
        }

        /// <summary>Calls a tool and returns its first text block (the tool's JSON).</summary>
        public async Task<string> CallToolTextAsync(int id, string name, object arguments)
        {
            var response = await RequestAsync(id, "tools/call", new { name, arguments }, CallBudget);
            response["error"].Should().BeNull("tools/call {0} succeeds; it got {1}", name, response.ToJsonString());
            var result = response["result"]!;
            (result["isError"]?.GetValue<bool>() ?? false).Should().BeFalse("{0} must not fail; it got {1}", name, response.ToJsonString());
            var text = result["content"]?.AsArray().Select(c => c?["text"]?.GetValue<string>()).FirstOrDefault(t => t is not null);
            text.Should().NotBeNull("{0} answers with a text block; it got {1}", name, response.ToJsonString());
            return text!;
        }

        /// <summary>The way a crash or taskkill /F ends the server: only the server process, no tree walk, no shutdown.</summary>
        public void KillHard()
        {
            _process.Kill(entireProcessTree: false);
            _process.WaitForExit(10_000).Should().BeTrue("the server is gone");
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
            {
                try { _process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) { /* exited meanwhile */ }
                await _process.WaitForExitAsync();
            }
            _process.Dispose();
            // The server's children inherited its working directory: reap them before removing it.
            _reaper.Dispose();
            for (var attempt = 0; attempt < 20 && Directory.Exists(_workDir); attempt++)
            {
                try { Directory.Delete(_workDir, recursive: true); }
                catch (IOException) { await Task.Delay(250); }
                catch (UnauthorizedAccessException) { await Task.Delay(250); }
            }
        }
    }
}
