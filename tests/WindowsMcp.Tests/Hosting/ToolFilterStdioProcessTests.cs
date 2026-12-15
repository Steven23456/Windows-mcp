using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using WindowsMcp.Hosting;
using Xunit;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// S-1 rule 6 over the REAL stdio transport (review "tests that lie", decision D8): the server exe the
/// build copies beside the tests is started with <c>--exclude-tools powershell</c>, and newline-delimited
/// JSON-RPC is written to its real stdin and read from its real stdout - <c>Program.Main</c> into
/// <c>RunStdioAsync</c>, which no in-memory test builds (<see cref="ToolFilterTransportTests"/>'
/// <c>Stream_*</c> tests share the options and filters, not the process). Nothing injects input or
/// draws: the only call is to the excluded <c>powershell</c> (if the filter regressed it would run
/// <c>Get-Date</c>, read-only) and to a name that never existed. Self-cleaning: an empty working
/// directory, <c>WINDOWSMCP_*</c> scrubbed from the child, stdin closed and the process killed at the end.
/// </summary>
[Trait("Category", "Integration")]
public class ToolFilterStdioProcessTests
{
    /// <summary>Generous: the first launch of a fresh build can be held up by Defender scanning.</summary>
    private static readonly TimeSpan StartupBudget = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    /// <summary>The child and the JSON-RPC responses it has written, keyed by id.</summary>
    private sealed class StdioChild : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly string _workDir;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _responses = new();
        private readonly ConcurrentQueue<string> _stderr = new();
        private readonly ConcurrentQueue<string> _stdoutNonJson = new();

        private StdioChild(Process process, string workDir)
        {
            _process = process;
            _workDir = workDir;
        }

        public string Stderr => string.Join("\n", _stderr);

        public static StdioChild Start(string arguments)
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "WindowsMcp.exe");
            File.Exists(exe).Should().BeTrue("the test project references the server, so its apphost is copied beside the tests");

            var workDir = Path.Combine(Path.GetTempPath(), "wmcp-toolfilter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            var psi = new ProcessStartInfo(exe, arguments)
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
            // Every option this test depends on is a flag (which wins), and under D1 a filter flag sets
            // aside all three filter variables, so a WINDOWSMCP_* restored by EnvironmentRepair cannot
            // change what is served. Scrubbed anyway, so the child sees no option the test did not give.
            foreach (var key in psi.Environment.Keys.ToList())
            {
                if (key.StartsWith(ServerOptions.EnvPrefix, StringComparison.OrdinalIgnoreCase))
                    psi.Environment.Remove(key);
            }

            var process = new Process { StartInfo = psi };
            var child = new StdioChild(process, workDir);
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) child._stderr.Enqueue(e.Data); };
            process.OutputDataReceived += (_, e) => child.OnStdoutLine(e.Data);
            process.Start().Should().BeTrue();
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            return child;
        }

        private void OnStdoutLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            JsonObject? message;
            try { message = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { message = null; }
            // A response carries result or error; a server-to-client request with its own id does not.
            if (message?["id"] is JsonValue id && id.TryGetValue(out int n) && (message.ContainsKey("result") || message.ContainsKey("error")))
                _responses.GetOrAdd(n, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(message);
            else if (message is null)
                _stdoutNonJson.Enqueue(line);   // stdout is the JSON-RPC channel: anything else is a defect
        }

        public string StdoutNonJson => string.Join("\n", _stdoutNonJson);

        public async Task SendAsync(object message)
        {
            await _process.StandardInput.WriteAsync(JsonSerializer.Serialize(message) + "\n");
            await _process.StandardInput.FlushAsync();
        }

        public async Task<JsonObject> RequestAsync(int id, string method, object @params, TimeSpan budget)
        {
            var response = _responses.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            await SendAsync(new { jsonrpc = "2.0", id, method, @params });
            _ = await Task.WhenAny(response.Task, _process.WaitForExitAsync(), Task.Delay(budget));
            response.Task.IsCompleted.Should().BeTrue(
                "the server must answer '{0}' (id {1}) within {2}; it {3}. stderr so far:\n{4}",
                method, id, budget, _process.HasExited ? $"exited with code {_process.ExitCode}" : "has not answered", Stderr);
            return await response.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try { _process.StandardInput.Close(); }   // EOF on stdin ends a stdio server
            catch (IOException) { /* already gone */ }
            catch (InvalidOperationException) { /* never started */ }
            _ = await Task.WhenAny(_process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(10)));
            if (!_process.HasExited)
            {
                try { _process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* exited meanwhile */ }
            }
            await _process.WaitForExitAsync();
            _process.Dispose();
            try { Directory.Delete(_workDir, recursive: true); }
            catch (IOException) { /* best effort */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }

    /// <summary>The outcome of a tools/call, without its id: the JSON-RPC error, or the result when there is none.</summary>
    private static string Outcome(JsonObject response) =>
        (response["error"] ?? response["result"])?.ToJsonString() ?? "(no error and no result)";

    [Fact]
    public async Task Stdio_server_process_with_exclude_tools_powershell_lists_seventy_tools_and_answers_a_powershell_call_as_unknown()
    {
        await using var child = StdioChild.Start("--transport stdio --control-indicator off --flash off --exclude-tools powershell");

        var init = await child.RequestAsync(1, "initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "wmcp-toolfilter-test", version = "1.0" },
        }, StartupBudget);
        init["error"].Should().BeNull("initialize succeeds; it got {0}", init.ToJsonString());
        var serverName = init["result"]?["serverInfo"]?["name"]?.GetValue<string>();
        serverName.Should().Be("Windows-mcp");
        await child.SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });

        var list = await child.RequestAsync(2, "tools/list", new { }, CallBudget);
        var listResult = list["result"];
        listResult.Should().NotBeNull("tools/list succeeds; it got {0}", list.ToJsonString());
        var names = (listResult!["tools"]?.AsArray() ?? new JsonArray())
            .Select(t => t?["name"]?.GetValue<string>())
            .ToArray();

        listResult["nextCursor"].Should().BeNull("the whole list arrives in one page, so the count below is the server's");
        names.Should().NotContain("powershell", "--exclude-tools powershell removes it from tools/list over real stdio");
        names.Should().HaveCount(70).And.BeEquivalentTo(DrivingToolsTests.WireNames().Except(["powershell"]));

        var excluded = await child.RequestAsync(3, "tools/call",
            new { name = "powershell", arguments = new { command = "Get-Date" } }, CallBudget);
        var unknown = await child.RequestAsync(4, "tools/call",
            new { name = "no_such_tool", arguments = new { command = "Get-Date" } }, CallBudget);

        Outcome(excluded).Should().Contain("powershell");
        if (excluded["error"] is null)
        {
            var isError = excluded["result"]?["isError"]?.GetValue<bool>();
            isError.Should().BeTrue("a call to an excluded tool must not succeed; it got {0}", excluded.ToJsonString());
        }
        Outcome(excluded).Replace("powershell", "X", StringComparison.Ordinal).Should().Be(
            Outcome(unknown).Replace("no_such_tool", "X", StringComparison.Ordinal),
            "a filtered tool is absent, not refused: the SDK's unknown-tool error, the same as a name that never existed");

        child.StdoutNonJson.Should().BeEmpty("stdout carries JSON-RPC only");
    }
}
