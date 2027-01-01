using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CloudAgent.Api.Tests;

/// <summary>A runner that answers with a status of its choosing and remembers what the API sent.</summary>
internal sealed class StubRunner : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Lock _lock = new();
    private readonly List<Request> _requests = [];
    private readonly int _port;

    public StubRunner()
    {
        _port = FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, _port));
        _app = builder.Build();
        _app.Run(async context =>
        {
            lock (_lock)
                _requests.Add(new Request(context.Request.Method, $"{context.Request.Path}{context.Request.QueryString}",
                    context.Request.Headers.Authorization.ToString(), context.Request.Headers.Expect.ToString(),
                    context.Request.ContentLength));
            if (Status is 200 or 204)
                await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
            context.Response.StatusCode = Status;
        });
    }

    public int Status { get; set; } = 204;
    public string Address => $"http://127.0.0.1:{_port}";

    public IReadOnlyList<Request> Requests
    {
        get
        {
            lock (_lock)
                return [.. _requests];
        }
    }

    public Task StartAsync() => _app.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal sealed record Request(string Method, string Path, string Authorization, string Expect, long? ContentLength);
}
