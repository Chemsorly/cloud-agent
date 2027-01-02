using System.Net;
using CloudAgent.Contracts;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace CloudAgent.Controller.Kubernetes;

/// <summary>Sessions as plain pods, with volumes that outlive them.</summary>
internal sealed class KubernetesCluster(IKubernetes kubernetes, ControllerSettings settings, ILogger<KubernetesCluster> logger)
    : ICluster
{
    private const string Ours = $"{SessionObjects.AppLabel}={SessionObjects.App}";

    public async Task<IReadOnlyList<ClusterSession>> ListAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var pods = (await kubernetes.CoreV1.ListNamespacedPodAsync(settings.Namespace, labelSelector: Ours, cancellationToken: ct))
            .Items.ToDictionary(SessionOf);
        var drives = (await kubernetes.CoreV1.ListNamespacedPersistentVolumeClaimAsync(
            settings.Namespace, labelSelector: Ours, cancellationToken: ct)).Items.Select(SessionOf).ToHashSet();

        var sessions = new List<ClusterSession>();
        foreach (var id in drives.Union(pods.Keys))
        {
            if (!pods.TryGetValue(id, out var pod))
            {
                sessions.Add(new ClusterSession(new SeenSession(id, PodState.None, HasDrive: true), null));
                continue;
            }
            await RemoveRemainsAsync(pod, now, ct);
            var (state, problem, detail) = PodReading.StateOf(pod, now);
            if (state == PodState.Starting && PodReading.StartsForLong(pod, now) && await FindProblemAsync(pod, ct) is var (what, why))
                (state, problem, detail) = (PodState.CantStart, what, why);
            sessions.Add(new ClusterSession(
                new SeenSession(id, state, drives.Contains(id), PodReading.AddressOf(pod), IsOutdated(pod), problem, detail,
                    PodReading.OutOfMemoryAt(pod)),
                PodReading.MachineOf(pod)));
        }
        return sessions;
    }

    public async Task CreatePodAsync(WantedSession session, CancellationToken ct)
    {
        // First, so nothing is created when it can't work.
        var pod = SessionObjects.Pod(session, settings);

        await IgnoreAsync(HttpStatusCode.Conflict, () => kubernetes.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(
            SessionObjects.Drive(session, settings), settings.Namespace, cancellationToken: ct));
        var drive = await kubernetes.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(
            SessionObjects.NameOf(SessionObjects.StorageOf(session)), settings.Namespace, cancellationToken: ct);
        await GrowAsync(drive, session.Machine.DriveGi, ct);
        await IgnoreAsync(HttpStatusCode.Conflict, () => kubernetes.CoreV1.CreateNamespacedSecretAsync(
            SessionObjects.Key(session, drive), settings.Namespace, cancellationToken: ct));
        await IgnoreAsync(HttpStatusCode.Conflict, () => kubernetes.CoreV1.CreateNamespacedPodAsync(
            pod, settings.Namespace, cancellationToken: ct));
    }

    /// <summary>Not every storage can do that. The session then goes on with what it has.</summary>
    private async Task GrowAsync(V1PersistentVolumeClaim drive, int wantedGi, CancellationToken ct)
    {
        var wanted = new ResourceQuantity($"{wantedGi}Gi");
        if (drive.Spec.Resources.Requests["storage"].ToDecimal() >= wanted.ToDecimal())
            return;
        try
        {
            await kubernetes.CoreV1.PatchNamespacedPersistentVolumeClaimAsync(
                new V1Patch(new { spec = new { resources = new { requests = new { storage = wanted.ToString() } } } }, V1Patch.PatchType.MergePatch),
                drive.Name(), settings.Namespace, cancellationToken: ct);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity)
        {
            logger.LogWarning("Drive {Drive} can't grow: {Reason}", drive.Name(), ex.Response.Content);
        }
    }

    public Task DeletePodAsync(Guid session, CancellationToken ct) => IgnoreAsync(HttpStatusCode.NotFound, () =>
        kubernetes.CoreV1.DeleteNamespacedPodAsync(SessionObjects.NameOf(session), settings.Namespace, cancellationToken: ct));

    /// <summary>The secrets of its sessions belong to the drive, so Kubernetes deletes them too.</summary>
    public Task DeleteDriveAsync(Guid storage, CancellationToken ct) => IgnoreAsync(HttpStatusCode.NotFound, () =>
        kubernetes.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(
            SessionObjects.NameOf(storage), settings.Namespace, cancellationToken: ct));

    private static Guid SessionOf(IMetadata<V1ObjectMeta> thing) => Guid.Parse(thing.Labels()[SessionObjects.IdLabel]);

    private bool? IsOutdated(V1Pod pod)
    {
        var images = settings.Agents.Values.Select(a => a.Image);
        return !images.Contains(pod.Spec.Containers.Single(c => c.Name == SessionObjects.Container).Image);
    }

    /// <summary>Pods that are over, but would block the name for a new one.</summary>
    private async Task RemoveRemainsAsync(V1Pod pod, DateTimeOffset now, CancellationToken ct)
    {
        var hangs = PodReading.HangsAtTheEnd(pod, now);
        if (!hangs && !(PodReading.HasEnded(pod) && pod.Metadata.DeletionTimestamp is null))
            return;
        logger.LogWarning("Pod {Pod} is removed ({Reason})", pod.Name(), hangs ? "its node doesn't answer" : pod.Status.Reason);
        await IgnoreAsync(HttpStatusCode.NotFound, () => kubernetes.CoreV1.DeleteNamespacedPodAsync(
            pod.Name(), settings.Namespace, gracePeriodSeconds: hangs ? 0 : null, cancellationToken: ct));
    }

    private async Task<(PodProblem, string)?> FindProblemAsync(V1Pod pod, CancellationToken ct) =>
        PodReading.ProblemOf((await kubernetes.CoreV1.ListNamespacedEventAsync(
            settings.Namespace, fieldSelector: $"involvedObject.uid={pod.Uid()}", cancellationToken: ct)).Items);

    private static async Task IgnoreAsync(HttpStatusCode expected, Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == expected)
        {
            // Somebody was faster, and it is as it should be.
        }
        catch (HttpOperationException ex)
        {
            // Its own message says only the status.
            throw new InvalidOperationException(ReasonOf(ex), ex);
        }
    }

    private static string ReasonOf(HttpOperationException ex)
    {
        try
        {
            return KubernetesJson.Deserialize<V1Status>(ex.Response.Content).Message ?? ex.Message;
        }
        catch (System.Text.Json.JsonException)
        {
            return ex.Message;
        }
    }
}
