using System.Reflection;

namespace CloudAgent.Web;

/// <summary>Notices that the API was updated while this tab was open. App and API come from the same build.</summary>
public sealed class AppVersion
{
    public static string Own { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public static bool IsCommit => Own.Length == 40 && Own.All(char.IsAsciiHexDigit);

    public bool IsOutdated { get; private set; }

    public event Action? Changed;

    public void Compare(HttpResponseMessage response)
    {
        if (IsOutdated || !response.Headers.TryGetValues(Contracts.Routes.VersionHeader, out var versions) || versions.Single() == Own)
            return;
        IsOutdated = true;
        Changed?.Invoke();
    }
}
