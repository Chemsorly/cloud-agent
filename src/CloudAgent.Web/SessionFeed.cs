using System.Net;
using CloudAgent.Chat;
using CloudAgent.Contracts;

namespace CloudAgent.Web;

/// <summary>Follows one session for as long as it is shown, and connects again whenever the connection is lost.</summary>
public sealed class SessionFeed(Api api, Wakeups wakeups, Guid session) : IDisposable
{
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _end = new();
    private CancellationTokenSource _connection = new();

    public ChatLog Log { get; } = new();
    public SessionInfo? Session { get; private set; }
    public bool IsConnected { get; private set; }

    /// <summary>There is no such session, or not any more.</summary>
    public bool IsGone { get; private set; }

    public event Action? Changed;

    public async Task RunAsync()
    {
        await wakeups.StartAsync();
        wakeups.Awake += ConnectAgain;
        var pause = TimeSpan.Zero;
        while (!_end.IsCancellationRequested && !IsGone)
        {
            _connection = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
            try
            {
                await Task.Delay(pause, _connection.Token);
                await foreach (var part in api.FollowAsync(session, Log.LastSeq, _connection.Token))
                {
                    pause = TimeSpan.Zero;
                    IsConnected = true;
                    Log.Add(part.Events, part.Draft);
                    Session = part.Session ?? Session;
                    Changed?.Invoke();
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                IsGone = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Lost, silent for too long, or somebody asked for a new one.
            }
            if (_end.IsCancellationRequested)
                return;
            pause = _connection.IsCancellationRequested ? TimeSpan.Zero
                : pause == TimeSpan.Zero ? TimeSpan.FromMilliseconds(300)
                : pause * 2 < LongestPause ? pause * 2 : LongestPause;
            IsConnected = false;
            Changed?.Invoke();
        }
    }

    /// <summary>A failure doesn't matter: scrolling tries again.</summary>
    public async Task LoadOlderAsync()
    {
        try
        {
            Log.AddOlder((await api.ReadBeforeAsync(session, Log.FirstSeq)).Events);
        }
        catch (HttpRequestException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    public void Dispose()
    {
        wakeups.Awake -= ConnectAgain;
        _end.Cancel();
    }

    private void ConnectAgain() => _connection.Cancel();
}
