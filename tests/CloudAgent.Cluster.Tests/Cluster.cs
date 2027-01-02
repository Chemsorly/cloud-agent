using System.Diagnostics;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Testcontainers.K3s;

namespace CloudAgent.Cluster.Tests;

/// <summary>
/// Our chart with our real images on k3s in a container, with the scripted agent. The images have to be there already, with the
/// tag "test"; the workflow shows how they are built.
/// </summary>
public sealed class Cluster
{
    private const string K3sImage = "rancher/k3s:v1.37.4-k3s1";
    private const string HelmImage = "alpine/helm:4.3.3";
    private static readonly string[] Images =
    [
        "cloud-agent.local/cloud-agent:cloud-agent-api-test", "cloud-agent.local/cloud-agent:cloud-agent-controller-test",
        "cloud-agent.local/cloud-agent:cloud-agent-session-fake-test"
    ];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    private static readonly Lazy<Task<Cluster>> Lazy = new(StartAsync);

    private readonly K3sContainer _k3s = new K3sBuilder(K3sImage).Build();

    private Cluster()
    {
    }

    /// <summary>One for all tests. The container is removed when the test run ends.</summary>
    public static Task<Cluster> Shared => Lazy.Value;

    private static async Task<Cluster> StartAsync()
    {
        var cluster = new Cluster();
        var images = SaveImagesAsync();
        var chart = RenderChartAsync();
        await cluster._k3s.StartAsync();

        await cluster._k3s.CopyAsync(new FileInfo(await images), "/tmp/images/");
        await cluster.RunAsync("ctr", "-n", "k8s.io", "images", "import", $"/tmp/images/{Path.GetFileName(await images)}");
        // More than a gigabyte each, and without free space the node throws out its pods.
        await cluster.RunAsync("rm", $"/tmp/images/{Path.GetFileName(await images)}");
        File.Delete(await images);
        await cluster._k3s.CopyAsync(await File.ReadAllBytesAsync("postgres.yaml"), "/tmp/postgres.yaml");
        await cluster._k3s.CopyAsync(await chart, "/tmp/chart.yaml");
        // As the guide says. Everything has to work with it, sessions with sudo too.
        await cluster.KubectlAsync("label", "namespace", "default", "pod-security.kubernetes.io/enforce=baseline");
        await cluster.KubectlAsync("apply", "-f", "/tmp/postgres.yaml", "-f", "/tmp/chart.yaml");
        try
        {
            foreach (var deployment in new[] { "postgres", "cloud-agent-api", "cloud-agent-controller" })
                await cluster.KubectlAsync("rollout", "status", $"deployment/{deployment}", "--timeout=120s");
        }
        catch (InvalidOperationException ex)
        {
            // Without this, nobody knows why.
            throw new InvalidOperationException($"""
                {ex.Message}
                {await cluster.KubectlAsync("get", "pods", "-o", "wide")}
                {await cluster.KubectlAsync("get", "events", "--sort-by=.lastTimestamp", "-o", "custom-columns=KIND:.involvedObject.kind,NAME:.involvedObject.name,REASON:.reason,TEXT:.message")}
                {await cluster.KubectlAsync("logs", "-l", "app.kubernetes.io/part-of=cloud-agent", "--prefix", "--tail=15")}
                {await cluster.RunAsync("df", "-h", "/var/lib/rancher")}
                """);
        }
        return cluster;
    }

    /// <summary>Fails when the command does.</summary>
    public async Task<string> KubectlAsync(params string[] arguments) => await RunAsync(["kubectl", .. arguments]);

    public async Task<bool> ExistsAsync(string kind, string name) =>
        (await _k3s.ExecAsync(["kubectl", "get", kind, name])).ExitCode == 0;

    /// <summary>In the pod of a session, as the agent. Doesn't fail when the command does.</summary>
    public async Task<string> InSessionAsync(string session, string command)
    {
        var result = await _k3s.ExecAsync(["kubectl", "exec", $"session-{session}", "--", "bash", "-c", command]);
        return (result.Stdout + result.Stderr).Trim();
    }

    public async Task<string> SqlAsync(string sql) => (await KubectlAsync(
        "exec", "deployment/postgres", "--", "psql", "-U", "postgres", "-qAt", "-v", "ON_ERROR_STOP=1", "-c", sql)).Trim();

    /// <param name="storage">The files of an older session.</param>
    public async Task<string> NewSessionAsync(string prompt, bool root = false, string? agent = null, string? storage = null, bool isShared = false)
    {
        var session = $"{Guid.NewGuid():D}";
        if (storage is null)
            await SqlAsync($"""
                insert into storages (id, owner, size_gi, root, holder, shared) values ('{session}', 'somebody', 1, {root}, '{session}', {isShared})
                """);
        await SqlAsync($$$"""
            insert into sessions (id, owner, agent, machine, awake, storage) values ('{{{session}}}', 'somebody', '{{{agent ?? "claude"}}}',
            '{"cpuRequest":0.05,"cpuLimit":2,"memoryRequestMi":64,"memoryLimitMi":512,"driveGi":1,"root":false}', true, '{{{storage ?? session}}}')
            """);
        await PromptAsync(session, prompt);
        return session;
    }

    /// <summary>What the API does with a prompt. A test can't sign in, so it goes to the database directly.</summary>
    public Task PromptAsync(string session, string text)
    {
        var id = Guid.NewGuid();
        return SqlAsync($$$"""
            insert into inbox (session, kind, prompt_id, item) values ('{{{session}}}', 'Prompt', '{{{id}}}',
                '{"id":0,"kind":"prompt","prompt":{"id":"{{{id}}}","text":"{{{text}}}"}}');
            update sessions set awake = true, last_activity = now() where id = '{{{session}}}'
            """);
    }

    /// <summary>What the agent has said, once this many turns have ended.</summary>
    public async Task<string> TextAfterAsync(string session, int turns)
    {
        await UntilAsync($"{turns} turns of {session} have ended", async () => int.Parse(await SqlAsync(
            $"select count(*) from events where session = '{session}' and type = 'turn.ended'")) >= turns);
        return await SqlAsync($"select string_agg(data->>'text', '' order by seq) from events where session = '{session}' and type = 'text'");
    }

    public async Task UntilAsync(string what, Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > Timeout)
                Assert.Fail($"""
                             In vain: {what}
                             {await KubectlAsync("get", "pods,pvc,lease", "-o", "wide")}
                             {await SqlAsync("select id, awake, pod_state, pod_problem, pod_detail from sessions")}
                             {await KubectlAsync("logs", "-l", "app.kubernetes.io/part-of=cloud-agent", "--prefix", "--tail=15")}
                             {await KubectlAsync("logs", "-l", "app.kubernetes.io/name=cloud-agent-session", "--prefix", "--tail=15")}
                             """);
            await Task.Delay(500);
        }
    }

    /// <summary>On the node. Fails when the command does.</summary>
    public async Task<string> RunAsync(params string[] command)
    {
        var result = await _k3s.ExecAsync(command);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"{string.Join(' ', command)}\n{result.Stdout}{result.Stderr}");
    }

    private static async Task<string> SaveImagesAsync()
    {
        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder().Build();
        await using var images = await docker.Images.SaveImagesAsync(Images);
        var path = Path.Combine(Path.GetTempPath(), $"images-{Guid.NewGuid():N}.tar");
        await using var file = File.Create(path);
        await images.CopyToAsync(file);
        return path;
    }

    private static async Task<byte[]> RenderChartAsync()
    {
        await using var helm = new ContainerBuilder(HelmImage)
            .WithResourceMapping(DirectoryPath.Of("chart"), DirectoryPath.Of("/chart"))
            .WithResourceMapping(FilePath.Of("values.yaml"), DirectoryPath.Of("/values/"))
            .WithEntrypoint("sh", "-c")
            .WithCommand("helm lint /chart -f /values/values.yaml && helm template cloud-agent /chart -n default -f /values/values.yaml > /tmp/out.yaml && echo rendered && sleep 60")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("rendered"))
            .Build();
        await helm.StartAsync();
        return await helm.ReadFileAsync("/tmp/out.yaml");
    }
}
