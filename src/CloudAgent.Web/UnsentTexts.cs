using Microsoft.JSInterop;

namespace CloudAgent.Web;

/// <summary>Keeps what was typed but not sent, in this browser.</summary>
public sealed class UnsentTexts(IJSRuntime js)
{
    /// <param name="place">A session, or null for a new one.</param>
    public async Task<string?> ReadAsync(Guid? place)
    {
        try
        {
            return await js.InvokeAsync<string?>("localStorage.getItem", Key(place));
        }
        catch (JSException)
        {
            // Some browsers don't allow it in private windows.
            return null;
        }
    }

    public async Task KeepAsync(Guid? place, string? text)
    {
        try
        {
            if (string.IsNullOrEmpty(text))
                await js.InvokeVoidAsync("localStorage.removeItem", Key(place));
            else
                await js.InvokeVoidAsync("localStorage.setItem", Key(place), text);
        }
        catch (JSException)
        {
            // Only comfort.
        }
    }

    private static string Key(Guid? place) => $"unsent {(place is { } id ? $"{id}" : "new")}";
}
