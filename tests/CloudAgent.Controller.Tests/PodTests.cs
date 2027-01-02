using CloudAgent.Contracts;
using CloudAgent.Controller.Kubernetes;
using k8s;
using k8s.Models;

namespace CloudAgent.Controller.Tests;

public sealed class PodTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-01-01T12:00:00Z");
    private static readonly Machine Small = new(0.25m, 2, 1024, 4096, 5, Root: false);

    private static readonly ControllerSettings Settings = new()
    {
        ApiUrl = new Uri("http://api:8081"), ControllerKey = "key", Namespace = "agents", Limit = Small,
        Agents = new Dictionary<string, AgentImage> { ["claude"] = new() { Image = "session:1" } },
        RootNodes = new Dictionary<string, string> { ["userns"] = "yes" }
    };

    private static V1Pod Pod(Machine machine) =>
        SessionObjects.Pod(new WantedSession(Guid.NewGuid(), WantedState.Awake, "claude", machine, "secret-key"), Settings);

    [Fact]
    public void Without_root_nothing_can_be_gained()
    {
        var pod = Pod(Small).Spec;
        var container = pod.Containers.Single();

        Assert.False(pod.AutomountServiceAccountToken);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Equal("RuntimeDefault", pod.SecurityContext.SeccompProfile.Type);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);
        Assert.DoesNotContain("userns", pod.NodeSelector.Keys);
    }

    [Fact]
    public void With_root_the_pod_is_never_privileged_and_lives_in_a_user_namespace()
    {
        var pod = Pod(Small with { Root = true }).Spec;

        Assert.False(pod.HostUsers);
        Assert.True(pod.Containers.Single().SecurityContext.AllowPrivilegeEscalation);
        Assert.False(pod.Containers.Single().SecurityContext.Privileged);
        Assert.Equal("yes", pod.NodeSelector["userns"]);
    }

    [Fact]
    public void The_pod_gets_what_was_chosen_and_the_key_is_not_visible_in_it()
    {
        var pod = Pod(Small with { Architecture = "arm64" });
        var resources = pod.Spec.Containers.Single().Resources;

        Assert.Equal(("250m", "1Gi"), (resources.Requests["cpu"].ToString(), resources.Requests["memory"].ToString()));
        Assert.Equal(("2", "4Gi"), (resources.Limits["cpu"].ToString(), resources.Limits["memory"].ToString()));
        Assert.Equal("arm64", pod.Spec.NodeSelector["kubernetes.io/arch"]);
        Assert.Equal(Small with { Architecture = "arm64" }, PodReading.MachineOf(pod));
        Assert.DoesNotContain("secret-key", KubernetesJson.Serialize(pod));
    }

    [Fact]
    public void A_session_with_the_files_of_another_gets_its_drive_and_a_folder_of_its_own()
    {
        var (id, storage) = (Guid.NewGuid(), Guid.NewGuid());
        var wanted = new WantedSession(id, WantedState.Awake, "claude", Small, "secret-key", storage);
        var pod = SessionObjects.Pod(wanted, Settings);

        Assert.Equal($"session-{id}", pod.Name());
        Assert.Equal($"session-{storage}", pod.Spec.Volumes.Single().PersistentVolumeClaim.ClaimName);
        Assert.Equal($"session-{storage}", SessionObjects.Drive(wanted, Settings).Name());
        Assert.Equal($"/drive/sessions/{id}", pod.Spec.Containers.Single().Env.Single(e => e.Name == "SESSION_FOLDER").Value);
        Assert.Equal(["ReadWriteOnce"], SessionObjects.Drive(wanted, Settings).Spec.AccessModes);
        Assert.Equal(["ReadWriteMany"], SessionObjects.Drive(wanted with { SharedStorage = true }, Settings).Spec.AccessModes);
        // The first one is where it always was.
        var first = SessionObjects.Pod(wanted with { SessionId = storage }, Settings);
        Assert.DoesNotContain(first.Spec.Containers.Single().Env, e => e.Name == "SESSION_FOLDER");
    }

    [Fact]
    public void An_unknown_agent_is_said_clearly() => Assert.Contains("\"other\"", Assert.Throws<InvalidOperationException>(() =>
        SessionObjects.Pod(new WantedSession(Guid.NewGuid(), WantedState.Awake, "other", Small, "key"), Settings)).Message);

    [Theory]
    [InlineData("""{"phase":"Pending"}""", PodState.Starting, null)]
    [InlineData("""{"conditions":[{"type":"PodScheduled","status":"False","reason":"Unschedulable","message":"m","lastTransitionTime":"2027-01-01T11:59:55Z"}]}""", PodState.Starting, null)]
    [InlineData("""{"conditions":[{"type":"PodScheduled","status":"False","reason":"Unschedulable","message":"m","lastTransitionTime":"2027-01-01T11:59:00Z"}]}""", PodState.CantStart, PodProblem.NoRoom)]
    [InlineData("""{"containerStatuses":[{"name":"session","ready":false,"state":{"waiting":{"reason":"ContainerCreating"}}}]}""", PodState.Starting, null)]
    [InlineData("""{"containerStatuses":[{"name":"session","ready":false,"state":{"waiting":{"reason":"ImagePullBackOff","message":"m"}}}]}""", PodState.CantStart, PodProblem.Image)]
    [InlineData("""{"containerStatuses":[{"name":"session","ready":false,"state":{"waiting":{"reason":"CreateContainerConfigError","message":"m"}}}]}""", PodState.CantStart, PodProblem.Other)]
    [InlineData("""{"podIP":"192.0.2.3","containerStatuses":[{"name":"session","ready":true,"state":{"running":{}}}]}""", PodState.Ready, null)]
    [InlineData("""{"phase":"Failed","reason":"Evicted"}""", PodState.Stopping, null)]
    [InlineData("""{"podIP":"192.0.2.3","conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2027-01-01T11:59:55Z"}],"containerStatuses":[{"name":"session","ready":true,"state":{"running":{}}}]}""", PodState.Ready, null)]
    public void States_are_understood(string status, PodState state, PodProblem? problem)
    {
        var pod = Pod(Small);
        pod.Status = KubernetesJson.Deserialize<V1PodStatus>(status);
        Assert.Equal((state, problem, problem is null ? null : "m"), PodReading.StateOf(pod, Now));

        pod.Metadata.DeletionTimestamp = Now.UtcDateTime;
        Assert.Equal(PodState.Stopping, PodReading.StateOf(pod, Now).State);
    }

    [Fact]
    public void Too_much_memory_is_found_after_the_container_has_started_again()
    {
        var pod = Pod(Small);
        pod.Status = KubernetesJson.Deserialize<V1PodStatus>("""
            {"containerStatuses":[{"name":"session","ready":true,"state":{"running":{}},
             "lastState":{"terminated":{"exitCode":137,"reason":"OOMKilled","finishedAt":"2027-01-01T11:00:00Z"}}}]}
            """);
        Assert.Equal(Now.AddHours(-1), PodReading.OutOfMemoryAt(pod));
    }

    [Fact]
    public void A_pod_without_its_node_still_looks_as_if_it_runs()
    {
        var pod = Pod(Small);
        pod.Status = KubernetesJson.Deserialize<V1PodStatus>("""
            {"podIP":"192.0.2.3","conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2027-01-01T11:59:00Z"}],
             "containerStatuses":[{"name":"session","ready":true,"state":{"running":{}}}]}
            """);
        Assert.Equal((PodState.CantStart, PodProblem.Node, null), PodReading.StateOf(pod, Now));
        // Also while Kubernetes waits in vain for its end.
        pod.Metadata.DeletionTimestamp = Now.UtcDateTime;
        Assert.Equal((PodState.CantStart, PodProblem.Node, null), PodReading.StateOf(pod, Now));
    }

    [Fact]
    public void A_pod_on_a_lost_node_is_only_removed_when_nobody_ends_it()
    {
        var pod = Pod(Small);
        Assert.False(PodReading.HangsAtTheEnd(pod, Now));
        pod.Metadata.DeletionTimestamp = Now.AddSeconds(-30).UtcDateTime;
        Assert.False(PodReading.HangsAtTheEnd(pod, Now));
        pod.Metadata.DeletionTimestamp = Now.AddMinutes(-2).UtcDateTime;
        Assert.True(PodReading.HangsAtTheEnd(pod, Now));
    }

    [Theory, InlineData("192.0.2.3", "http://192.0.2.3:8090"), InlineData("2001:db8::1", "http://[2001:db8::1]:8090"), InlineData(null, null)]
    public void The_address_works_for_both_versions_of_ip(string? ip, string? expected)
    {
        var pod = Pod(Small);
        pod.Status = new V1PodStatus { PodIP = ip };
        Assert.Equal(expected, PodReading.AddressOf(pod));
    }
}
