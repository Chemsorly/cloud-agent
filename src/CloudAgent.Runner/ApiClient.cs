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

    public static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, ContractJson.Options);

    private async Task<T> SendAsync<T>(HttpMethod method, string route, string? json, CancellationToken ct)
    {
        var pause = TimeSpan.FromMilliseconds(100);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, Routes.For(route, settings.Session));
                if (json is not null)
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                    return (await response.Content.ReadFromJsonAsync<T>(ContractJson.Options, ct))!;
                // Everything the API says about our request won't change by asking again.
                if ((int)response.StatusCode is >= 400 and < 500 and not (408 or 429))
                    throw new RunnerRefusedException(response.StatusCode);
                Report($"status {(int)response.StatusCode}");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                Report(ex.Message);
            }
            await Task.Delay(pause, ct);
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;

            void Report(string reason)
            {
                if (attempt == 1)
                    logger.LogWarning("The API doesn't answer ({Reason}), trying again", reason);
            }
        }
    }
}
