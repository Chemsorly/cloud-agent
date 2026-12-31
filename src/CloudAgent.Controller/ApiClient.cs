using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudAgent.Contracts;

namespace CloudAgent.Controller;

public sealed class ApiClient(HttpClient http)
{
    public static void Configure(HttpClient http, Uri api, string key)
    {
        http.BaseAddress = api;
        http.Timeout = TimeSpan.FromSeconds(10);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    public async Task<ControllerPlan> CompareAsync(ControllerReport report, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(Routes.Controller, report, ContractJson.Options, ct);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ControllerPlan>(ContractJson.Options, ct))!;
    }
}
