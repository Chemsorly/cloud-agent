using System.Net;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.Components;

namespace CloudAgent.Web;

/// <summary>Knows from the answers of the API whether somebody is signed in. Unsent texts are kept in the browser.</summary>
public sealed class SignIn(NavigationManager navigation)
{
    /// <summary>Null until the first answer.</summary>
    public bool? IsSignedIn { get; private set; }

    /// <summary>It was fine when the page was opened.</summary>
    public bool HasEnded { get; private set; }

    /// <summary>There is no login server, so this page asks for the password.</summary>
    public bool IsLocal { get; private set; }

    /// <summary>Leads to the login, and back to the same page.</summary>
    public string Address => $"{Routes.Login}?to=/{Uri.EscapeDataString(navigation.ToBaseRelativePath(navigation.Uri))}";

    public event Action? Changed;

    public void Check(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Unauthorized && !response.IsSuccessStatusCode)
            return;
        IsLocal = response.Headers.Contains(Routes.LocalLoginHeader);
        var isSignedIn = response.IsSuccessStatusCode;
        if (isSignedIn == IsSignedIn)
            return;
        if (isSignedIn && IsSignedIn == false)
        {
            // Here with the password, or in another tab.
            navigation.Refresh(forceReload: true);
            return;
        }
        HasEnded = IsSignedIn == true;
        IsSignedIn = isSignedIn;
        Changed?.Invoke();
    }
}
