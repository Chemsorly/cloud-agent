using System.Text.Json;
using CloudAgent.Contracts;
using k8s.Models;

namespace CloudAgent.Controller.Kubernetes;

/// <summary>What a session is made of. All three have the same name, unless it works with the drive of another session.</summary>
internal static class SessionObjects
{
    public const int RunnerPort = 8090;
    public const string Container = "session";

    /// <summary>The network policy and the anti-affinity look for this label.</summary>
    public const string AppLabel = "app.kubernetes.io/name";
    public const string App = "cloud-agent-session";
    public const string IdLabel = "cloud-agent/session";
    public const string MachineAnnotation = "cloud-agent/machine";

    private const string KeyVariable = "RUNNER_KEY";
    private const int User = 1000;

    public static string NameOf(Guid session) => $"session-{session:D}";

    public static Guid StorageOf(WantedSession session) => session.Storage ?? session.SessionId;

    /// <summary>It can belong to several sessions, and the first one may be gone: its name only says where it began.</summary>
    public static V1PersistentVolumeClaim Drive(WantedSession session, ControllerSettings settings) => new()
    {
        Metadata = Metadata(StorageOf(session)),
        Spec = new V1PersistentVolumeClaimSpec
        {
            AccessModes = [session.SharedStorage == true ? "ReadWriteMany" : settings.AccessMode],
            StorageClassName = settings.StorageClass,
            Resources = new V1VolumeResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new($"{session.Machine.DriveGi}Gi") }
            }
        }
    };

    /// <summary>Not simply a variable of the pod: more people may look at pods than at secrets. Goes away with the drive.</summary>
    public static V1Secret Key(WantedSession session, V1PersistentVolumeClaim drive)
    {
        var secret = new V1Secret
        {
            Metadata = Metadata(session.SessionId),
            StringData = new Dictionary<string, string> { [KeyVariable] = session.RunnerKey! }
        };
        secret.Metadata.OwnerReferences =
        [
            new V1OwnerReference { ApiVersion = "v1", Kind = "PersistentVolumeClaim", Name = drive.Name(), Uid = drive.Uid() }
        ];
        return secret;
    }

    public static V1Pod Pod(WantedSession session, ControllerSettings settings)
    {
        var (machine, name, storage) = (session.Machine, NameOf(session.SessionId), StorageOf(session));
        if (!settings.Agents.TryGetValue(session.Agent, out var agent))
            throw new InvalidOperationException($"There is no image for the agent \"{session.Agent}\".");

        var nodes = new Dictionary<string, string> { ["kubernetes.io/os"] = "linux" };
        if (machine.Architecture is { } architecture)
            nodes["kubernetes.io/arch"] = architecture;
        if (machine.Root)
            foreach (var (label, value) in settings.RootNodes ?? new Dictionary<string, string>())
                nodes[label] = value;

        var metadata = Metadata(session.SessionId);
        metadata.Annotations = new Dictionary<string, string>
        {
            [MachineAnnotation] = JsonSerializer.Serialize(machine, ContractJson.Options)
        };
        return new V1Pod
        {
            Metadata = metadata,
            Spec = new V1PodSpec
            {
                RestartPolicy = "Always",
                TerminationGracePeriodSeconds = 30,
                AutomountServiceAccountToken = false,
                EnableServiceLinks = false,
                // Somebody has to clean up after processes whose parent is gone, and that isn't our runner then.
                ShareProcessNamespace = true,
                // Root inside is then a normal user on the node.
                HostUsers = machine.Root ? false : null,
                NodeSelector = nodes,
                Affinity = ApartFromOthers(),
                SecurityContext = new V1PodSecurityContext
                {
                    RunAsNonRoot = true, RunAsUser = User, RunAsGroup = User, FsGroup = User, FsGroupChangePolicy = "OnRootMismatch",
                    SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" }
                },
                Containers =
                [
                    new V1Container
                    {
                        Name = Container,
                        Image = agent.Image,
                        Env =
                        [
                            new V1EnvVar { Name = "SESSION_ID", Value = $"{session.SessionId:D}" },
                            new V1EnvVar { Name = "API_URL", Value = $"{settings.ApiUrl}" },
                            // Away from the home and the conversation of the other session.
                            .. storage == session.SessionId
                                ? (V1EnvVar[])[]
                                : [new V1EnvVar { Name = "SESSION_FOLDER", Value = $"/drive/sessions/{session.SessionId:D}" }],
                            new V1EnvVar
                            {
                                Name = KeyVariable,
                                ValueFrom = new V1EnvVarSource
                                {
                                    SecretKeyRef = new V1SecretKeySelector { Name = name, Key = KeyVariable }
                                }
                            }
                        ],
                        Ports = [new V1ContainerPort { ContainerPort = RunnerPort }],
                        ReadinessProbe = new V1Probe
                        {
                            TcpSocket = new V1TCPSocketAction { Port = RunnerPort }, PeriodSeconds = 2, TimeoutSeconds = 2
                        },
                        Resources = new V1ResourceRequirements
                        {
                            Requests = Resources(machine.CpuRequest, machine.MemoryRequestMi, 1),
                            Limits = Resources(machine.CpuLimit, machine.MemoryLimitMi, settings.TemporaryDiskGi)
                        },
                        SecurityContext = new V1SecurityContext
                        {
                            // Without this, sudo is there but fails.
                            AllowPrivilegeEscalation = machine.Root,
                            Privileged = false,
                            Capabilities = machine.Root ? null : new V1Capabilities { Drop = ["ALL"] }
                        },
                        VolumeMounts = [new V1VolumeMount { Name = "drive", MountPath = "/drive" }]
                    }
                ],
                Volumes =
                [
                    new V1Volume
                    {
                        Name = "drive", PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = NameOf(storage) }
                    }
                ]
            }
        };
    }

    private static V1ObjectMeta Metadata(Guid session) => new()
    {
        Name = NameOf(session), Labels = new Dictionary<string, string> { [AppLabel] = App, [IdLabel] = $"{session:D}" }
    };

    private static Dictionary<string, ResourceQuantity> Resources(decimal cpu, int memoryMi, int diskGi) => new()
    {
        ["cpu"] = new ResourceQuantity($"{(int)(cpu * 1000)}m"),
        ["memory"] = new ResourceQuantity($"{memoryMi}Mi"),
        ["ephemeral-storage"] = new ResourceQuantity($"{diskGi}Gi")
    };

    private static V1Affinity ApartFromOthers() => new()
    {
        PodAntiAffinity = new V1PodAntiAffinity
        {
            PreferredDuringSchedulingIgnoredDuringExecution =
            [
                new V1WeightedPodAffinityTerm
                {
                    Weight = 100,
                    PodAffinityTerm = new V1PodAffinityTerm
                    {
                        TopologyKey = "kubernetes.io/hostname",
                        LabelSelector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { [AppLabel] = App } }
                    }
                }
            ]
        }
    };
}
