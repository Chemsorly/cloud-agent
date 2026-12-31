using System.Net;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CloudAgent.Web;

/// <summary>Leads to the login when a call was refused, and back to the same page. Unsent texts are kept in the browser.</summary>
public sealed class SignIn(IJSRuntime js, NavigationManager navigation)
{
    private bool _isSignedIn;

    /// <summary>It didn't help, somebody has to look.</summary>
    public bool IsNeeded { get; private set; }

    public string Address => $"{Routes.Login}?to=/{Uri.EscapeDataString(navigation.ToBaseRelativePath(navigation.Uri))}";

    public event Action? Changed;

    public async Task CheckAsync(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            if (!_isSignedIn)
                await CallAsync("cloudAgent.signedIn");
            _isSignedIn = true;
        }
        else if (!IsNeeded && !await CallAsync("cloudAgent.signIn", Address))
        {
            IsNeeded = true;
            Changed?.Invoke();
        }
    }

    private async Task<bool> CallAsync(string function, params object[] values)
    {
        try
        {
            return await js.InvokeAsync<bool>(function, values);
        }
        catch (JSException)
        {
            return false;
        }
    }
}
