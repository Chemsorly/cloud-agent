using CloudAgent.Contracts;

namespace CloudAgent.Controller;

/// <summary>Again and again: tells the API what is there, and makes the cluster match what the API says.</summary>
/// <param name="limit">The most a session may get. Checked here again, because this is the process with the rights.</param>
public sealed class Reconciler(ICluster cluster, ApiClient api, Machine limit, ILogger<Reconciler> logger)
{
    /// <summary>What went wrong with a session, for the next report.</summary>
    private readonly Dictionary<Guid, string> _failures = [];

    public async Task RunAsync(TimeSpan pause, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await RunOnceAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("This round failed ({Reason})", ex.Message);
            }
            await Task.Delay(pause, ct);
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var there = (await cluster.ListAsync(ct)).ToDictionary(s => s.Seen.SessionId);
        var failed = _failures.Where(f => there.GetValueOrDefault(f.Key)?.Seen.Pod is null or PodState.None).Select(f =>
            (there.GetValueOrDefault(f.Key)?.Seen ?? new SeenSession(f.Key, PodState.None, HasDrive: false)) with
            {
                Pod = PodState.CantStart, Problem = PodProblem.Other, Detail = f.Value
            }).ToList();
        var report = there.Values.Select(s => s.Seen).ExceptBy(failed.Select(f => f.SessionId), s => s.SessionId).Concat(failed);
        var plan = await api.CompareAsync(new ControllerReport([.. report], TakesStorage: true), ct);

        foreach (var gone in _failures.Keys.Except(plan.Sessions.Select(s => s.SessionId)).ToList())
            _failures.Remove(gone);

        // A session without a word from the API is left alone.
        foreach (var wanted in plan.Sessions)
        {
            try
            {
                await ChangeAsync(wanted, there.GetValueOrDefault(wanted.SessionId), ct);
                _failures.Remove(wanted.SessionId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Session {Session} could not be changed", wanted.SessionId);
                _failures[wanted.SessionId] = ex.Message;
            }
        }
    }

    private async Task ChangeAsync(WantedSession wanted, ClusterSession? there, CancellationToken ct)
    {
        var pod = there?.Seen.Pod ?? PodState.None;
        switch (wanted.State)
        {
            // From an API that is older than this. It doesn't know that the drive may be another one, and is replaced soon.
            case WantedState.Awake when wanted.Storage is null:
                break;

            case WantedState.Awake when pod == PodState.None:
                Check(wanted.Machine);
                logger.LogInformation("Session {Session} wakes up", wanted.SessionId);
                await cluster.CreatePodAsync(wanted, ct);
                break;

            // It waits for room, and in the meantime got other values that may fit.
            // Not when its node is silent: that may come back, and the work goes on.
            case WantedState.Awake when pod == PodState.CantStart && there is { Machine: { } machine, Seen.Problem: not PodProblem.Node }
                                        && machine != wanted.Machine:
            case WantedState.Asleep or WantedState.Deleted when pod is not (PodState.None or PodState.Stopping):
                logger.LogInformation("The pod of session {Session} is deleted", wanted.SessionId);
                await cluster.DeletePodAsync(wanted.SessionId, ct);
                break;

            case WantedState.Deleted when pod == PodState.None && there is not null:
                logger.LogInformation("The drive {Storage} is deleted", wanted.SessionId);
                await cluster.DeleteDriveAsync(wanted.SessionId, ct);
                break;
        }
    }

    private void Check(Machine machine)
    {
        if (machine.ProblemWithin(limit) is { } problem)
            throw new InvalidOperationException(problem);
    }
}
