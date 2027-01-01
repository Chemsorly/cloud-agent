using k8s;
using k8s.LeaderElection;
using k8s.LeaderElection.ResourceLock;

namespace CloudAgent.Controller.Kubernetes;

/// <summary>Two Controllers run, one works. When it is gone, the other one takes over within 15 seconds.</summary>
internal sealed class ActiveController(
    IKubernetes kubernetes, ControllerSettings settings, Reconciler reconciler, ILogger<ActiveController> logger)
    : BackgroundService
{
    private const string Lease = "cloud-agent-controller";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var me = $"{Environment.MachineName}-{Guid.NewGuid():N}";
        while (!stoppingToken.IsCancellationRequested)
        {
            using var elector = new LeaderElector(
                new LeaderElectionConfig(new LeaseLock(kubernetes, settings.Namespace, Lease, me)));
            using var active = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var work = Task.CompletedTask;
            elector.OnError += ex => logger.LogWarning("The lease could not be renewed ({Reason})", ex.Message);
            elector.OnStartedLeading += () =>
            {
                logger.LogInformation("This Controller is now the active one");
                work = Task.Run(() => reconciler.RunAsync(settings.Pause, active.Token), CancellationToken.None);
            };
            try
            {
                await elector.RunUntilLeadershipLostAsync(stoppingToken);
                logger.LogWarning("This Controller is not the active one any more");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The normal end.
            }
            finally
            {
                await active.CancelAsync();
                await work.ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }
}
