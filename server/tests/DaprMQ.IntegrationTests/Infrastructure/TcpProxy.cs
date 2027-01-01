using System.Net;
using System.Net.Sockets;

namespace DaprMQ.IntegrationTests.Infrastructure;

/// <summary>
/// Forwards a local port to the server so a test can break or silently cut every open connection
/// without restarting a container, which would re-map its host ports.
/// </summary>
public sealed class TcpProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private volatile Uri _target;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _open = [];
    private readonly Task _accepting;
    private int _accepted;
    private volatile int _silentUpTo;

    public TcpProxy(string targetUrl)
    {
        _target = new Uri(targetUrl);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>How many connections have been accepted so far.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>
    /// Sends new connections to another server and leaves open ones alone, as a Kubernetes Service does once a
    /// pod is terminating.
    /// </summary>
    public void RouteNewConnectionsTo(string targetUrl) => _target = new Uri(targetUrl);

    /// <summary>Drops every connection open now; new ones are still accepted.</summary>
    public void BreakConnections()
    {
        lock (_open)
        {
            foreach (var client in _open)
            {
                // A pipe that ends on its own disposes its clients, before this or during it.
                try
                {
                    if (client.Client is { } socket)
                    {
                        socket.LingerState = new LingerOption(true, 0); // reset, not a clean close
                    }
                }
                catch (ObjectDisposedException)
                {
                }
                client.Dispose();
            }
            _open.Clear();
        }
    }

    /// <summary>
    /// Discards everything sent either way on the connections open now and closes nothing, as when a node or
    /// its network disappears: neither end is told. New connections work.
    /// </summary>
    public void GoSilent() => _silentUpTo = Accepted;

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var inbound = await _listener.AcceptTcpClientAsync(_cts.Token);
                var outbound = new TcpClient();
                var target = _target;
                await outbound.ConnectAsync(target.Host, target.Port, _cts.Token);
                lock (_open)
                {
                    _open.Add(inbound);
                    _open.Add(outbound);
                }
                var connection = Interlocked.Increment(ref _accepted);
                _ = PipeAsync(connection, inbound, outbound);
                _ = PipeAsync(connection, outbound, inbound);
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested)
        {
        }
    }

    private async Task PipeAsync(int connection, TcpClient from, TcpClient to)
    {
        try
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                if (connection > _silentUpTo)
                {
                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        BreakConnections();
        await _accepting;
    }
}
