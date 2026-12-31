using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>
/// Passes files of a workspace from the runner to the browser, piece by piece. 409 when the session is asleep, 503 when its runner
/// can't be reached.
/// </summary>
internal sealed class WorkspaceCaller(HttpClient http, NpgsqlDataSource database, SessionKeys keys)
{
    private static readonly TimeSpan SignOfLife = TimeSpan.FromMinutes(5);

    /// <param name="route">One of the runner's.</param>
    /// <param name="describe">Sets the headers of an answer that is a file.</param>
    public async Task SendAsync(HttpContext context, Owner owner, Guid session, string route, string query, Action<HttpResponse> describe)
    {
        var ct = context.RequestAborted;
        var (isThere, address) = await TouchAsync(owner, session, ct);
        if (!isThere)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (address is null)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, address + route + query);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", keys.For(session));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        using (response)
        {
            if (response.StatusCode != HttpStatusCode.OK)
            {
                context.Response.StatusCode = response.StatusCode == HttpStatusCode.NotFound
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status503ServiceUnavailable;
                return;
            }
            describe(context.Response);
            context.Response.ContentLength = response.Content.Headers.ContentLength;

            // The session must not fall asleep in the middle of a long download.
            var clock = Stopwatch.StartNew();
            var buffer = new byte[81920];
            await using var content = await response.Content.ReadAsStreamAsync(ct);
            while (await content.ReadAsync(buffer, ct) is > 0 and var count)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, count), ct);
                if (clock.Elapsed < SignOfLife)
                    continue;
                await TouchAsync(owner, session, ct);
                clock.Restart();
            }
        }
    }

    /// <summary>Looking at files counts as activity.</summary>
    private async Task<(bool IsThere, string? Address)> TouchAsync(Owner owner, Guid session, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var rows = await connection.QueryAsync(
            """
            with change as (
                update sessions set last_activity = now() where id = $1 and owner = $2 and awake and deleted_at is null returning id)
            select (select pg_notify('session', id::text) from change)::text,
                   case when awake and runner_start is not null then runner_url end as address
            from sessions where id = $1 and owner = $2 and deleted_at is null
            """, [session, owner.Id], r => r.Get<string>("address"), ct);
        return rows is [var address] ? (true, address) : (false, null);
    }
}
