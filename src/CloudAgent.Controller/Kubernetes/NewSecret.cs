using System.Net;
using System.Security.Cryptography;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace CloudAgent.Controller.Kubernetes;

/// <summary>
/// What the hook of the chart runs before an installation and before every upgrade: <c>new-secret &lt;name&gt; &lt;key&gt;...</c>. Its
/// only right is to create secrets. So it can neither read nor change one that is there already.
/// </summary>
internal static class NewSecret
{
    public const string Command = "new-secret";

    public static async Task CreateAsync(IKubernetes kubernetes, string space, string name, IReadOnlyList<string> keys)
    {
        try
        {
            await kubernetes.CoreV1.CreateNamespacedSecretAsync(Secret(name, keys), space);
            Console.WriteLine($"The secret {name} is new.");
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            Console.WriteLine($"The secret {name} is there already and stays as it is.");
        }
    }

    /// <remarks>Without the label with the name of the installation: Argo CD would take the secret for its own, and delete it.</remarks>
    public static V1Secret Secret(string name, IReadOnlyList<string> keys) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = name,
            Labels = new Dictionary<string, string> { ["app.kubernetes.io/part-of"] = "cloud-agent" }
        },
        StringData = keys.ToDictionary(key => key, _ => RandomNumberGenerator.GetHexString(64, lowercase: true))
    };
}
