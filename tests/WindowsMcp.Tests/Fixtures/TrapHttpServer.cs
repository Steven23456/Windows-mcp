using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WindowsMcp.Tests.Fixtures;

/// <summary>
/// Redirect SSRF: a minimal HTTP/1.1 server on a loopback address of the test's choosing (e.g.
/// 127.0.0.2, which <see cref="LocalHttpServerFixture"/> on 127.0.0.1 can redirect to) that records
/// the head of every request it receives and answers each with a small page titled "Trap". A raw
/// <see cref="TcpListener"/>, not <see cref="HttpListener"/>: http.sys needs a URL ACL for an address
/// other than the one the fixture already uses, a socket on 127.0.0.2 needs nothing.
/// <para>
/// <see cref="Requests"/> is how a test proves a blocked hop was never requested (zero entries), and
/// how it reads the headers a followed hop actually carried.
/// </para>
/// </summary>
public sealed class TrapHttpServer : IDisposable
{
    private const string Page = "<html><head><title>Trap</title></head><body><p>Trapped.</p></body></html>";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<string> _requests = new();

    public TrapHttpServer(IPAddress address)
    {
        _listener = new TcpListener(address, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://{address}:{port}";
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    public string UrlFor(string path) => BaseUrl + path;

    /// <summary>The request line and headers of every request received, in arrival order.</summary>
    public IReadOnlyList<string> Requests => [.. _requests];

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var buffer = new byte[4096];
                while (head.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0) break;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                if (head.Length == 0) return;   // a connection that sent nothing is not a request
                _requests.Enqueue(head.ToString());

                var body = Encoding.UTF8.GetBytes(Page);
                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" +
                    $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, _stop.Token);
                await stream.WriteAsync(body, _stop.Token);
            }
            catch
            {
                // The client went away, or the trap is being disposed.
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _stop.Dispose();
    }
}
