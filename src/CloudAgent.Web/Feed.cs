using System.Net;

namespace CloudAgent.Web;

/// <summary>Follows something for as long as it is shown, and connects again whenever the connection is lost.</summary>
public abstract class Feed(Wakeups wakeups) : IDisposable
{
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(10);

    /// <summary>A short break is normal: an update of the API, or a phone that was unlocked.</summary>
    private static readonly TimeSpan Unnoticed = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _end = new();
    private CancellationTokenSource _connection = new();

    public bool IsConnected { get; private set; }

    /// <summary>There is no connection, for longer than a moment.</summary>
    public bool IsLost { get; private set; }

    /// <summary>There is no such thing, or not any more.</summary>
    public bool IsGone { get; private set; }

    public event Action? Changed;

    /// <summary>Goes on from where it was. Calls <see cref="Received"/> for everything that arrives.</summary>
    protected abstract Task FollowAsync(CancellationToken ct);

    protected void Received()
    {
        IsConnected = true;
        IsLost = false;
        Changed?.Invoke();
    }

    public async Task RunAsync()
    {
        await wakeups.StartAsync();
        wakeups.Awake += ConnectAgain;
        var pause = TimeSpan.Zero;
        while (!_end.IsCancellationRequested && !IsGone)
        {
            _connection.Dispose();
            _connection = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
            IsConnected = false;
            _ = NoticeAsync();
            try
            {
                await Task.Delay(pause, _connection.Token);
                await FollowAsync(_connection.Token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                IsGone = true;
                Changed?.Invoke();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Lost, silent for too long, or somebody asked for a new one.
            }
            pause = _connection.IsCancellationRequested ? TimeSpan.Zero : LongerThan(IsConnected ? TimeSpan.Zero : pause);
        }
    }

    private static TimeSpan LongerThan(TimeSpan pause) =>
        pause == TimeSpan.Zero ? TimeSpan.FromMilliseconds(300)
        : pause * 2 < LongestPause ? pause * 2 : LongestPause;

    public void Dispose()
    {
        wakeups.Awake -= ConnectAgain;
        _end.Cancel();
        _end.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task NoticeAsync()
    {
        await Task.Delay(Unnoticed, CancellationToken.None);
        if (IsConnected || IsLost || IsGone || _end.IsCancellationRequested)
            return;
        IsLost = true;
        Changed?.Invoke();
    }

    private void ConnectAgain() => _connection.Cancel();
}
