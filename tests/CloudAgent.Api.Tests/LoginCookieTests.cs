using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class LoginCookieTests(ApiFixture api)
{
    [Fact]
    public async Task An_old_login_cookie_without_a_name_still_works()
    {
        var name = $"test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(api.Postgres))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"create database {name}", connection);
            await command.ExecuteNonQueryAsync();
        }
        var database = new NpgsqlConnectionStringBuilder(api.Postgres) { Database = name }.ToString();
        var settings = new Dictionary<string, string> { ["Login:Authority"] = "http://localhost/not-used" };
        await using var replica = await Task.Run(() => new Replica(database, settings));

        var user = $"user-{Guid.NewGuid():N}";
        var options = replica.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var identity = new ClaimsIdentity(
            [new Claim("iss", "https://login.test"), new Claim("sub", user)], CookieAuthenticationDefaults.AuthenticationScheme);
        var properties = new AuthenticationProperties
        {
            IssuedUtc = DateTimeOffset.UtcNow,
            ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1),
            IsPersistent = true
        };
        properties.Items["began"] = $"{DateTimeOffset.UtcNow:O}";
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, CookieAuthenticationDefaults.AuthenticationScheme);
        using var client = replica.Browser(null);
        client.DefaultRequestHeaders.Add("Cookie", $"__Host-cloud-agent={options.TicketDataFormat.Protect(ticket)}");

        var answer = await client.GetAsync(Routes.Me);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(answer.Headers.CacheControl!.NoStore);
        var me = await answer.Content.ReadFromJsonAsync<Me>(ContractJson.Options);
        Assert.Equal((null, null, "login.test", user), (me!.Name, me.UserName, me.SignedInWith, me.Subject));
        Assert.NotNull(me.Until);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Routes.Sessions)).StatusCode);
    }
}
