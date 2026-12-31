using System.Net.Http.Headers;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>Tells a runner to look into its inbox. Only saves time: the runner looks by itself every now and then.</summary>
internal sealed class RunnerCaller(
    HttpClient http, NpgsqlDataSource database, SessionKeys keys, ILogger<RunnerCaller> logger)
{
    public async Task LookAsync(Guid session)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync();
            var addresses = await connection.QueryAsync("select runner_url from sessions where id = $1", [session],
                r => r.Get<string>("runner_url"), CancellationToken.None);
            if (addresses is not [{ } address])
                return;
            using var request = new HttpRequestMessage(HttpMethod.Post, address + Routes.Look);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", keys.For(session));
            using var response = await http.SendAsync(request);
        }
        catch (Exception ex)
        {
            logger.LogInformation("The runner of {Session} could not be called ({Reason})", session, ex.Message);
        }
    }
}
