using CloudAgent.Contracts;

namespace CloudAgent.Controller;

/// <summary>From environment variables, which the Helm chart sets.</summary>
public sealed class ControllerSettings
{
    /// <summary>The internal port of the API, for the Controller and for the runners.</summary>
    public required Uri ApiUrl { get; init; }

    public required string ControllerKey { get; init; }

    /// <summary>Where the sessions run.</summary>
    public required string Namespace { get; init; }

    /// <summary>The most a session may get.</summary>
    public required Machine Limit { get; init; }

    /// <summary>By name of the agent.</summary>
    public required IReadOnlyDictionary<string, AgentImage> Agents { get; init; }

    /// <summary>Null for the default of the cluster.</summary>
    public string? StorageClass { get; init; }

    /// <summary><c>ReadWriteOncePod</c> is safer, if the storage can do it.</summary>
    public string AccessMode { get; init; } = "ReadWriteOnce";

    /// <summary>For everything outside of the drive. Keeps one session from filling a node.</summary>
    public int TemporaryDiskGi { get; init; } = 10;

    /// <summary>Labels of the nodes that can run a session with root. It needs user namespaces.</summary>
    public IReadOnlyDictionary<string, string>? RootNodes { get; init; }

    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    public static ControllerSettings From(IConfiguration configuration)
    {
        var settings = configuration.Get<ControllerSettings>();
        if (settings is not { ApiUrl: not null, ControllerKey.Length: > 0, Namespace.Length: > 0, Limit: not null, Agents.Count: > 0 })
            throw new InvalidOperationException(
                $"The settings {nameof(ApiUrl)}, {nameof(ControllerKey)}, {nameof(Namespace)}, {nameof(Limit)} and {nameof(Agents)} are needed.");
        return settings;
    }
}

public sealed class AgentImage
{
    public required string Image { get; init; }

    /// <summary>Name of a secret. All its values become environment variables of the pod.</summary>
    public string? LoginSecret { get; init; }
}
