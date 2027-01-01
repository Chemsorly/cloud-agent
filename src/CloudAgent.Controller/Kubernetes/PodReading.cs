using System.Net;
using System.Text.Json;
using CloudAgent.Contracts;
using k8s.Models;

namespace CloudAgent.Controller.Kubernetes;

/// <summary>What the state of a pod means for its session.</summary>
internal static class PodReading
{
    /// <summary>A pod is always without a place for a moment, for example while its volume is made.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>Kubernetes ends a pod in time as long as its node lives.</summary>
    private static readonly TimeSpan PatienceAtTheEnd = TimeSpan.FromMinutes(1);

    /// <summary>After this time it is worth asking what a pod is waiting for.</summary>
    private static readonly TimeSpan LongStart = TimeSpan.FromMinutes(1);

    public static (PodState State, PodProblem? Problem, string? Detail) StateOf(V1Pod pod, DateTimeOffset now)
    {
        if (HasLostItsNode(pod, now))
            return (PodState.CantStart, PodProblem.Node, null);
        if (pod.Metadata.DeletionTimestamp is not null || HasEnded(pod))
            return (PodState.Stopping, null, null);

        var container = ContainerOf(pod);
        if (container is { Ready: true } && AddressOf(pod) is not null)
            return (PodState.Ready, null, null);

        var place = pod.Status?.Conditions?.FirstOrDefault(c => c.Type == "PodScheduled");
        if (place is { Status: "False", Reason: "Unschedulable" } && now - place.LastTransitionTime > Patience)
            return (PodState.CantStart, PodProblem.NoRoom, place.Message);

        return container?.State?.Waiting switch
        {
            { Reason: "ErrImagePull" or "ImagePullBackOff" or "InvalidImageName" or "ErrImageNeverPull" } image =>
                (PodState.CantStart, PodProblem.Image, image.Message),
            { Reason: "CreateContainerConfigError" or "CreateContainerError" or "RunContainerError" or "CrashLoopBackOff" } other =>
                (PodState.CantStart, PodProblem.Other, other.Message),
            _ => (PodState.Starting, null, null)
        };
    }

    /// <summary>
    /// Nobody can say any more how the container is, so it keeps its last state. Only the pod as a whole isn't ready. After about five
    /// minutes Kubernetes gives it up, and the session gets a new one.
    /// </summary>
    private static bool HasLostItsNode(V1Pod pod, DateTimeOffset now) =>
        ContainerOf(pod) is { Ready: true } && pod.Status.Conditions?.FirstOrDefault(c => c.Type == "Ready") is { Status: "False" } ready
        && now - ready.LastTransitionTime > Patience;

    /// <summary>For example thrown out by a node that ran short. It never starts again by itself.</summary>
    public static bool HasEnded(V1Pod pod) => pod.Status?.Phase is "Failed" or "Succeeded";

    /// <summary>The node is gone, and nobody confirms the end.</summary>
    public static bool HangsAtTheEnd(V1Pod pod, DateTimeOffset now) =>
        pod.Metadata.DeletionTimestamp is { } end && now - end > PatienceAtTheEnd;

    public static bool StartsForLong(V1Pod pod, DateTimeOffset now) =>
        now - (pod.Status?.Conditions?.FirstOrDefault(c => c is { Type: "PodScheduled", Status: "True" })?.LastTransitionTime ?? now)
        > LongStart;

    /// <summary>The newest warning about a pod that takes long to start.</summary>
    public static (PodProblem Problem, string Detail)? ProblemOf(IEnumerable<Corev1Event> events) =>
        events.Where(e => e.Type == "Warning").MaxBy(e => e.LastTimestamp ?? e.EventTime ?? e.Metadata.CreationTimestamp) is { } last
            ? (last.Reason.Contains("Volume") || last.Reason.Contains("Mount") ? PodProblem.Drive : PodProblem.Other, last.Message)
            : null;

    public static string? AddressOf(V1Pod pod) => IPAddress.TryParse(pod.Status?.PodIP, out var address)
        ? $"{new UriBuilder("http", address.ToString(), SessionObjects.RunnerPort).Uri.GetLeftPart(UriPartial.Authority)}"
        : null;

    public static DateTimeOffset? OutOfMemoryAt(V1Pod pod)
    {
        var container = ContainerOf(pod);
        return new[] { container?.State?.Terminated, container?.LastState?.Terminated }
            .FirstOrDefault(end => end?.Reason == "OOMKilled")?.FinishedAt;
    }

    public static Machine? MachineOf(V1Pod pod) =>
        pod.Metadata.Annotations?.TryGetValue(SessionObjects.MachineAnnotation, out var machine) == true
            ? JsonSerializer.Deserialize<Machine>(machine, ContractJson.Options)
            : null;

    private static V1ContainerStatus? ContainerOf(V1Pod pod) =>
        pod.Status?.ContainerStatuses?.FirstOrDefault(c => c.Name == SessionObjects.Container);
}
