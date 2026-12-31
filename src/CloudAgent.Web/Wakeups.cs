using Microsoft.JSInterop;

namespace CloudAgent.Web;

/// <summary>
/// Knows whether somebody can see the page, and says when it is seen again or the network is back. A phone that was locked often
/// keeps a connection that looks alive but isn't.
/// </summary>
public sealed class Wakeups(IJSRuntime js) : IAsyncDisposable
{
    private DotNetObjectReference<Wakeups>? _self;

    public bool IsVisible { get; private set; } = true;

    public event Action? Awake;
    public event Action? Hidden;

    public async Task StartAsync()
    {
        if (_self is not null)
            return;
        _self = DotNetObjectReference.Create(this);
        try
        {
            IsVisible = await js.InvokeAsync<bool>("cloudAgent.onAwake", _self);
        }
        catch (JSException)
        {
            // Then a dead connection is noticed later, by its silence.
        }
    }

    [JSInvokable]
    public void OnAwake()
    {
        IsVisible = true;
        Awake?.Invoke();
    }

    [JSInvokable]
    public void OnHidden()
    {
        IsVisible = false;
        Hidden?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        _self?.Dispose();
        return ValueTask.CompletedTask;
    }
}
