using System.Net;
using System.Net.Sockets;

namespace CloudAgent.TestHost;

/// <summary>Stands in for the service in a cluster: one address, and each connection goes to the next replica that is there.</summary>
public sealed class Balancer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _end = new();
    private readonly Func<IReadOnlyList<DnsEndPoint>> _replicas;
    private int _next;

    /// <param name="replicas">Asked again for every connection.</param>
    /// <param name="port">Null for a free one, that only this machine can use.</param>
    public Balancer(Func<IReadOnlyList<DnsEndPoint>> replicas, int? port = null)
    {
        _replicas = replicas;
        _listener = new TcpListener(port is null ? IPAddress.Loopback : IPAddress.Any, port ?? 0);
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Address => $"http://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        _listener.Stop();
    }

    private async Task AcceptAsync()
    {
        while (!_end.IsCancellationRequested)
            try
            {
                _ = ForwardAsync(await _listener.AcceptTcpClientAsync(_end.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException)
            {
                return;
            }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        using var _ = client;
        foreach (var __ in _replicas())
        {
            var replicas = _replicas();
            using var replica = new TcpClient();
            try
            {
                var next = replicas[Interlocked.Increment(ref _next) % replicas.Count];
                await replica.ConnectAsync(next.Host, next.Port, _end.Token);
            }
            catch (SocketException)
            {
                continue;
            }
            try
            {
                var (a, b) = (client.GetStream(), replica.GetStream());
                await Task.WhenAny(a.CopyToAsync(b, _end.Token), b.CopyToAsync(a, _end.Token));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // One side is gone, so the other goes too.
            }
            return;
        }
    }
}
