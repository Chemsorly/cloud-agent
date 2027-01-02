using CloudAgent.Contracts;

namespace CloudAgent.Api;

internal sealed class ApiSettings
{
    /// <summary>For browsers.</summary>
    public int PublicPort { get; init; } = 8080;

    /// <summary>For runners and the Controller. Must not be reachable from outside the cluster.</summary>
    public int InternalPort { get; init; } = 8081;

    /// <summary>Connection string.</summary>
    public required string Postgres { get; init; }

    /// <summary>
    /// What browsers have in their address bar, for example <c>https://agents.example.com</c>. Needed when something in front of the
    /// API ends the encryption. Its headers are not asked, they could be made up.
    /// </summary>
    public Uri? PublicAddress { get; init; }

    public required LoginSettings Login { get; init; }

    /// <summary>
    /// The keys of all sessions, of the login cookie and of stored secrets are derived from this one.
    /// </summary>
    public required string MasterKey { get; init; }

    public required string ControllerKey { get; init; }

    /// <summary>A dashboard shows it to get the numbers of sessions. Empty: there is no address for them.</summary>
    public string StatusKey { get; init; } = "";

    /// <summary>A session without activity falls asleep after this time.</summary>
    public TimeSpan IdleTime { get; init; } = TimeSpan.FromHours(1);

    /// <summary>The same for a pod with an outdated image, so old runners don't stay around for days.</summary>
    public TimeSpan IdleTimeOutdated { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The same when another session waits for the same files. Longer than a minute: a transfer of files says only every minute that it
    /// is still going on.
    /// </summary>
    public TimeSpan IdleTimeWanted { get; init; } = TimeSpan.FromSeconds(75);

    /// <summary>People may make storages that several sessions work with at the same time. The cluster has to have drives for that.</summary>
    public bool CanShareStorage { get; init; }

    /// <summary>For a new session without a choice of its own.</summary>
    public Machine DefaultMachine { get; init; } = new(0.25m, 2, 1024, 4096, 5, Root: false);

    /// <summary>The most a session may get. The Controller has the same.</summary>
    public Machine Limit { get; init; } = new(4, 4, 8192, 8192, 20, Root: false);

    /// <summary>What a session can be started with. The Controller knows the image of each.</summary>
    public IReadOnlyList<string> Agents { get; init; } = [];

    /// <summary>The login of the installation for each agent: names and values of variables. An agent without one is not here.</summary>
    public IReadOnlyDictionary<string, Dictionary<string, string>> Logins { get; init; } = new Dictionary<string, Dictionary<string, string>>();

    public static ApiSettings From(IConfiguration configuration)
    {
        var settings = configuration.Get<ApiSettings>()!;
        (string, string?)[] login = settings.Login is { IsLocal: false } server
            ? [("Login:ClientSecret", server.ClientSecret), ("Login:Group", server.Group)]
            : [("Login:Authority or Login:AdminPassword", settings.Login?.AdminPassword)];
        foreach (var (name, value) in new (string, string?)[]
                 {
                     (nameof(Postgres), settings.Postgres), (nameof(MasterKey), settings.MasterKey),
                     (nameof(ControllerKey), settings.ControllerKey)
                 }.Concat(login))
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"The setting {name} is missing.");
        if (settings.MasterKey.Length < 32)
            throw new InvalidOperationException($"The setting {nameof(MasterKey)} needs at least 32 characters.");
        if (settings.StatusKey.Length is > 0 and < 32)
            throw new InvalidOperationException($"The setting {nameof(StatusKey)} needs at least 32 characters.");
        if (settings.Agents.Count == 0)
            throw new InvalidOperationException($"The setting {nameof(Agents)} is missing.");
        return settings;
    }
}
