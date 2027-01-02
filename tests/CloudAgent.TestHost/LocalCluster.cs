using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using CloudAgent.Contracts;
using CloudAgent.Controller;

namespace CloudAgent.TestHost;

/// <summary>Takes the place of Kubernetes: a pod is a process that is started again when it ends, a drive is a folder.</summary>
public sealed class LocalCluster(Func<string> api) : ICluster, IAsyncDisposable
{
    private static int _lastPort = Random.Shared.Next(31_600, 32_600);

    private readonly ConcurrentDictionary<Guid, LocalPod> _pods = new();
    private readonly ConcurrentDictionary<Guid, string> _drives = new();
    private readonly ConcurrentQueue<string> _output = new();

    /// <summary>No node has room for more pods.</summary>
    public bool IsFull { get; set; }

    /// <summary>The nodes don't answer. What runs there goes on, but nobody knows.</summary>
    public bool IsSilent { get; set; }

    /// <summary>A newer image is there than the one the running pods have.</summary>
    public bool HasNewImage { get; set; }

    /// <summary>How often a pod was created for the session.</summary>
    public ConcurrentDictionary<Guid, int> Created { get; } = new();

    public IEnumerable<string> Output => _output;

    /// <summary>The folder that is the drive with this id.</summary>
    public string DriveOf(Guid storage) => _drives[storage];

    public bool HasDrive(Guid storage) => _drives.ContainsKey(storage);

    /// <summary>Two pods at the same drive at the same moment. Must stay empty.</summary>
    public ConcurrentQueue<string> Collisions { get; } = new();

    public async Task<IReadOnlyList<ClusterSession>> ListAsync(CancellationToken ct)
    {
        var sessions = new List<ClusterSession>();
        foreach (var id in _drives.Keys.Union(_pods.Keys))
        {
            var pod = _pods.GetValueOrDefault(id);
            var state = pod is null ? PodState.None : await pod.StateAsync();
            var isLost = IsSilent && state == PodState.Ready;
            state = isLost ? PodState.CantStart : state;
            sessions.Add(new ClusterSession(
                new SeenSession(id, state, _drives.ContainsKey(id), pod?.Address, pod is null ? null : HasNewImage,
                    isLost ? PodProblem.Node : state == PodState.CantStart ? PodProblem.NoRoom : null, null, pod?.OutOfMemoryAt), pod?.Machine));
        }
        return sessions;
    }

    public Task CreatePodAsync(WantedSession session, CancellationToken ct)
    {
        var storage = session.Storage!.Value;
        foreach (var (id, other) in _pods)
            if (id != session.SessionId && other.Storage == storage && session.SharedStorage != true)
                Collisions.Enqueue($"{session.SessionId} and {id} at {storage}");
        var drive = _drives.GetOrAdd(storage, _ => Directory.CreateTempSubdirectory("drive-").FullName);
        _pods[session.SessionId] = new LocalPod(storage, session.Machine, IsFull ? null : Interlocked.Increment(ref _lastPort),
            port => RunnerProgram.Start(session.SessionId, api(), session.RunnerKey!, drive, port, _output.Enqueue,
                isGuest: storage != session.SessionId));
        Created.AddOrUpdate(session.SessionId, 1, (_, count) => count + 1);
        return Task.CompletedTask;
    }

    public Task DeletePodAsync(Guid session, CancellationToken ct)
    {
        // In the background, like in Kubernetes.
        if (_pods.TryGetValue(session, out var pod))
            _ = pod.EndAsync().ContinueWith(
                _ => _pods.TryRemove(KeyValuePair.Create(session, pod)), TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public Task DeleteDriveAsync(Guid storage, CancellationToken ct)
    {
        if (_drives.TryRemove(storage, out var drive))
            Directory.Delete(drive, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>The program ends without warning, and the pod starts it again.</summary>
    public void Crash(Guid session, bool outOfMemory = false) => _pods[session].Crash(outOfMemory);

    /// <summary>The node is gone, and the pod with it.</summary>
    public void Lose(Guid session)
    {
        if (_pods.TryRemove(session, out var pod))
            pod.Lose();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _pods.Keys)
            Lose(session);
        foreach (var storage in _drives.Keys)
            await DeleteDriveAsync(storage, CancellationToken.None);
    }

    private sealed class LocalPod
    {
        private readonly Lock _lock = new();
        private readonly Func<int, Process> _start;
        private readonly int? _port;
        private Process? _process;
        private bool _isEnding;

        /// <param name="port">Null when there is no room.</param>
        public LocalPod(Guid storage, Machine machine, int? port, Func<int, Process> start)
        {
            (Storage, Machine, _port, _start) = (storage, machine, port, start);
            StartProcess();
        }

        public Guid Storage { get; }
        public Machine Machine { get; }
        public DateTimeOffset? OutOfMemoryAt { get; private set; }
        public string? Address => $"http://localhost:{_port}";

        public async Task<PodState> StateAsync()
        {
            if (_isEnding)
                return PodState.Stopping;
            if (_port is not { } port)
                return PodState.CantStart;
            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync("localhost", port);
                return PodState.Ready;
            }
            catch (SocketException)
            {
                return PodState.Starting;
            }
        }

        public void Crash(bool outOfMemory)
        {
            if (outOfMemory)
                OutOfMemoryAt = DateTimeOffset.UtcNow;
            _process!.Kill(entireProcessTree: true);
        }

        public void Lose()
        {
            lock (_lock)
                _isEnding = true;
            _process?.Kill(entireProcessTree: true);
        }

        public async Task EndAsync()
        {
            lock (_lock)
                _isEnding = true;
            if (_process is not { HasExited: false } process)
                return;
            RunnerProgram.AskToEnd(process);
            await process.WaitForExitAsync();
        }

        private void StartProcess()
        {
            lock (_lock)
            {
                if (_isEnding || _port is not { } port)
                    return;
                _process = _start(port);
                _ = _process.WaitForExitAsync().ContinueWith(_ => StartProcess(), TaskScheduler.Default);
            }
        }
    }
}
