using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>The API doesn't want this runner any more: another one has taken over, or the session is gone.</summary>
internal sealed class RunnerRefusedException(HttpStatusCode status) : Exception($"The API answered {(int)status}.");

/// <summary>Calls to the API. Each one is repeated until the API is there.</summary>
internal sealed class ApiClient(HttpClient http, RunnerSettings settings, ILogger<ApiClient> logger)
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(5);

    public static void Configure(HttpClient http, RunnerSettings settings)
    {
        http.BaseAddress = settings.Api;
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
    }

    public Task<RunnerSession> StartAsync(RunnerStart start, CancellationToken ct) =>
        SendAsync<RunnerSession>(HttpMethod.Post, Routes.RunnerStart, Json(start), ct);

    /// <param name="batch">A <see cref="RunnerBatch"/> as JSON.</param>
    public Task<BatchResult> SendBatchAsync(string batch, CancellationToken ct) =>
        SendAsync<BatchResult>(HttpMethod.Post, Routes.RunnerBatches, batch, ct);

    public Task<Inbox> ReadInboxAsync(CancellationToken ct) => SendAsync<Inbox>(HttpMethod.Get, Routes.RunnerInbox, null, ct);

    public Task<byte[]> ReadFileAsync(Guid file, CancellationToken ct) => SendAsync(
        HttpMethod.Get, Routes.For(Routes.RunnerFile, settings.Session, file), null, response => response.Content.ReadAsByteArrayAsync(ct), ct);

    /// <returns>False when the API refused the picture, for example because it is too large or has an unknown type.</returns>
    public async Task<bool> StorePictureAsync(Guid id, string mediaType, byte[] content, CancellationToken ct)
    {
        try
        {
            await SendAsync(
                HttpMethod.Put, Routes.For(Routes.RunnerFile, settings.Session, id),
                () => new ByteArrayContent(content) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } },
                _ => Task.FromResult(true), ct);
            return true;
        }
        catch (RunnerRefusedException)
        {
            return false;
        }
    }

    public static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, ContractJson.Options);

    private Task<T> SendAsync<T>(HttpMethod method, string route, string? json, CancellationToken ct) => SendAsync(
        method, Routes.For(route, settings.Session), json is null ? null : () => new StringContent(json, Encoding.UTF8, "application/json"),
        async response => (await response.Content.ReadFromJsonAsync<T>(ContractJson.Options, ct))!, ct);

    private async Task<T> SendAsync<T>(
        HttpMethod method, string address, Func<HttpContent>? content, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
    {
        var pause = FirstPause;
        while (true)
        {
            string problem;
            try
            {
                using var request = new HttpRequestMessage(method, address);
                request.Content = content?.Invoke();
                using var response = await http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                    return await read(response);
                if (IsFinal(response.StatusCode))
                    throw new RunnerRefusedException(response.StatusCode);
                problem = $"status {(int)response.StatusCode}";
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                problem = ex.Message;
            }
            // Once is enough.
            if (pause == FirstPause)
                logger.LogWarning("The API doesn't answer ({Reason}), trying again", problem);
            await Task.Delay(pause, ct);
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }

    /// <summary>What the API says about our request won't change by asking again.</summary>
    private static bool IsFinal(HttpStatusCode status) => (int)status is >= 400 and < 500 and not (408 or 429);
}
