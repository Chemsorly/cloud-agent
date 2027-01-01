using System.Collections.Concurrent;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>
/// Hears from Postgres which sessions have changed, whichever replica changed them. News only say "look", so one too many or
/// one that got lost does no harm: after a lost connection everybody looks.
/// </summary>
internal sealed class SessionNews(ApiSettings settings, ILogger<SessionNews> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Subscription, Guid?> _subscriptions = new();

    /// <summary>Has to be there before the first look, so no change falls in between.</summary>
    /// <param name="session">Null for all.</param>
    public Subscription Subscribe(Guid? session)
    {
        var subscription = new Subscription(this);
        _subscriptions[subscription] = session;
        return subscription;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var address = new NpgsqlConnectionStringBuilder(settings.Postgres) { Pooling = false, KeepAlive = 10 }.ToString();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NpgsqlConnection(address);
                await connection.OpenAsync(stoppingToken);
                connection.Notification += (_, news) =>
                {
                    if (Guid.TryParse(news.Payload, out var session))
                        Signal(session);
                };
                await connection.ExecuteAsync("listen session", [], stoppingToken);
                Signal(null);
                while (true)
                    await connection.WaitAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException)
            {
                logger.LogWarning("No news from Postgres ({Reason}), connecting again", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private void Signal(Guid? session)
    {
        foreach (var (subscription, wanted) in _subscriptions)
            if (session is null || wanted is null || wanted == session)
                subscription.Signal();
    }

    internal sealed class Subscription(SessionNews news) : IDisposable
    {
        private readonly SemaphoreSlim _changed = new(0, 1);

        /// <returns>False when nothing happened for this long.</returns>
        public Task<bool> WaitAsync(TimeSpan most, CancellationToken ct) => _changed.WaitAsync(most, ct);

        public void Signal()
        {
            try
            {
                _changed.Release();
            }
            catch (SemaphoreFullException)
            {
                // It is about to look anyway.
            }
        }

        public void Dispose() => news._subscriptions.TryRemove(this, out _);
    }
}
