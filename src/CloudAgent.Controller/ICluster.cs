using CloudAgent.Contracts;

namespace CloudAgent.Controller;

/// <summary>Everything the Controller needs from the place where sessions run.</summary>
public interface ICluster
{
    /// <summary>All sessions that have a pod or a drive.</summary>
    Task<IReadOnlyList<ClusterSession>> ListAsync(CancellationToken ct);

    /// <summary>Creates the drive too when it isn't there yet.</summary>
    Task CreatePodAsync(WantedSession session, CancellationToken ct);

    Task DeletePodAsync(Guid session, CancellationToken ct);

    /// <summary>Deletes the drive and everything else that is left of the session.</summary>
    Task DeleteDriveAsync(Guid session, CancellationToken ct);
}

/// <param name="Machine">What the pod was created with.</param>
public sealed record ClusterSession(SeenSession Seen, Machine? Machine);
