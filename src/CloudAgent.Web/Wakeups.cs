using Microsoft.JSInterop;

namespace CloudAgent.Web;

/// <summary>
/// Says when the page is seen again or the network is back. A phone that was locked often keeps a connection that looks alive
/// but isn't.
/// </summary>
public sealed class Wakeups(IJSRuntime js) : IAsyncDisposable
{
    private DotNetObjectReference<Wakeups>? _self;

    public event Action? Awake;

    public async Task StartAsync()
    {
        if (_self is not null)
            return;
        _self = DotNetObjectReference.Create(this);
        try
        {
            await js.InvokeVoidAsync("cloudAgent.onAwake", _self);
        }
        catch (JSException)
        {
            // Then a dead connection is noticed later, by its silence.
        }
    }

    [JSInvokable]
    public void OnAwake() => Awake?.Invoke();

    public ValueTask DisposeAsync()
    {
        _self?.Dispose();
        return ValueTask.CompletedTask;
    }
}
