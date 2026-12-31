using CloudAgent.Contracts;
using Microsoft.Net.Http.Headers;

namespace CloudAgent.Api;

/// <summary>
/// How a file leaves the API. Its content may come from an agent, and the browser has our cookie: only images are ever shown as what
/// they are, everything else is a download. The policy in <see cref="WebApp.UseHeaders"/> is the second lock.
/// </summary>
internal static class FileAnswer
{
    public static void Describe(HttpResponse response, string name, bool isDownload)
    {
        var image = isDownload ? null : Images.TypeOf(name);
        response.ContentType = image ?? "application/octet-stream";
        response.Headers.CacheControl = "private, no-cache";
        var disposition = new ContentDispositionHeaderValue(image is null ? "attachment" : "inline");
        disposition.SetHttpFileName(name);
        response.Headers.ContentDisposition = disposition.ToString();
    }
}
