using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace CloudAgent.Web;

/// <summary>The calls of the browser.</summary>
public sealed class Api(HttpClient http, AppVersion version, SignIn signIn)
{
    /// <summary>The API sends a sign of life every 15 seconds.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(35);

    /// <returns>A text when it isn't possible.</returns>
    public async Task<string?> CreateAsync(NewSession session)
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.Sessions, session);
        return await ProblemAsync(response);
    }

    /// <returns>A text when it isn't possible.</returns>
    public async Task<string?> ChangeMachineAsync(Guid session, Machine machine)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.For(Routes.Machine, session), machine);
        return await ProblemAsync(response);
    }

    public async Task ChooseModelAsync(Guid session, ModelChoice model)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.For(Routes.Model, session), model);
        response.EnsureSuccessStatusCode();
    }

    public async Task RenameAsync(Guid session, string name)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.For(Routes.Name, session), new NewName(name));
        response.EnsureSuccessStatusCode();
    }

    /// <param name="withFiles">They stay all the same when another session works with them.</param>
    public async Task DeleteAsync(Guid session, bool withFiles)
    {
        using var response = await SendAsync(HttpMethod.Delete, Routes.For(Routes.Session, session) + (withFiles ? "?files=true" : ""), null);
        if (response.StatusCode != HttpStatusCode.NotFound)
            response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<StorageInfo>> ReadStoragesAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, Routes.Storages, null);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<StorageList>(ContractJson.Options))!.Storages;
    }

    public async Task RenameStorageAsync(Guid storage, string name)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.For(Routes.StorageName, storage), new NewName(name));
        response.EnsureSuccessStatusCode();
    }

    /// <returns>False when a session works with it.</returns>
    public async Task<bool> DeleteStorageAsync(Guid storage)
    {
        using var response = await SendAsync(HttpMethod.Delete, Routes.For(Routes.Storage, storage), null);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return false;
        if (response.StatusCode != HttpStatusCode.NotFound)
            response.EnsureSuccessStatusCode();
        return true;
    }

    /// <returns>A text when it isn't possible.</returns>
    public async Task<string?> SendPromptAsync(Guid session, Prompt prompt)
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.For(Routes.Prompts, session), prompt);
        return await ProblemAsync(response);
    }

    /// <returns>A text when it isn't possible.</returns>
    public async Task<string?> WakeAsync(Guid session)
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.For(Routes.Wake, session), null);
        return await ProblemAsync(response);
    }

    public async Task<(HttpStatusCode, Folder?)> ReadFolderAsync(Guid session, string path)
    {
        using var response = await SendAsync(HttpMethod.Get, Address(Routes.SessionFolder, session, path), null);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<Folder>(ContractJson.Options) : null);
    }

    /// <summary>Not more than <paramref name="most"/> bytes.</summary>
    public async Task<(HttpStatusCode, byte[]?)> ReadFileAsync(Guid session, string path, int most)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Address(Routes.SessionFile, session, path)}&most={most}", null);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync() : null);
    }

    public static string FileAddress(Guid session, string path, bool isDownload) =>
        Address(Routes.SessionFile, session, path) + (isDownload ? "&download=true" : "");

    public static string UploadAddress(Guid session, string path, bool replace) =>
        Address(Routes.SessionFile, session, path) + (replace ? "&replace=true" : "");

    public static string ArchiveAddress(Guid session, string path) => Address(Routes.SessionArchive, session, path);

    private static string Address(string route, Guid session, string path) => $"{Routes.For(route, session)}?path={Uri.EscapeDataString(path)}";

    /// <summary>Does nothing when the agent has it already.</summary>
    public async Task WithdrawAsync(Guid session, Guid prompt)
    {
        using var response = await SendAsync(HttpMethod.Delete, Routes.For(Routes.Prompt, session, prompt), null);
        if (response.StatusCode != HttpStatusCode.Conflict)
            response.EnsureSuccessStatusCode();
    }

    public async Task StopAsync(Guid session)
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.For(Routes.Stop, session), null);
        if (response.StatusCode != HttpStatusCode.Conflict)
            response.EnsureSuccessStatusCode();
    }

    /// <returns>False when somebody else was faster.</returns>
    public async Task<bool> AnswerAsync(Guid session, Answer answer)
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.For(Routes.Answers, session), answer);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task MarkSeenAsync(Guid session, long seq)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.For(Routes.Seen, session), new Seen(seq));
        response.EnsureSuccessStatusCode();
    }

    public async Task<EventPage> ReadBeforeAsync(Guid session, long before)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Routes.For(Routes.Events, session)}?before={before}", null);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<EventPage>(ContractJson.Options))!;
    }

    /// <summary>Everything after <paramref name="after"/>, or the newest entries when that is 0, and then what is new, until the connection ends.</summary>
    public IAsyncEnumerable<StreamPart> FollowAsync(Guid session, long after, CancellationToken ct) =>
        FollowAsync<StreamPart>(Routes.For(Routes.Stream, session) + (after > 0 ? $"?after={after}" : ""), ct);

    /// <summary>All sessions, and then what changes, until the connection ends.</summary>
    public IAsyncEnumerable<SessionListPart> FollowListAsync(CancellationToken ct) =>
        FollowAsync<SessionListPart>(Routes.SessionsStream, ct);

    private async IAsyncEnumerable<T> FollowAsync<T>(string address, [EnumeratorCancellation] CancellationToken ct)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(Silence);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.SetBrowserResponseStreamingEnabled(true);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token);
        version.Compare(response);
        signIn.Check(response);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(silence.Token);
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(silence.Token))
        {
            silence.CancelAfter(Silence);
            yield return JsonSerializer.Deserialize<T>(item.Data, ContractJson.Options)!;
        }
    }

    public async Task<UserSettings> ReadSettingsAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, Routes.Settings, null);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<UserSettings>(ContractJson.Options))!;
    }

    public async Task<Me> ReadMeAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, Routes.Me, null);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Me>(ContractJson.Options))!;
    }

    /// <returns>A text when something is wrong.</returns>
    public async Task<string?> StoreSettingsAsync(UserSettings settings)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.Settings, settings);
        return await ProblemAsync(response);
    }

    /// <returns>A text when it isn't possible.</returns>
    public async Task<string?> StoreLoginAsync(string agent, NewLogin login)
    {
        using var response = await SendAsync(HttpMethod.Put, Routes.For(Routes.AgentLogin, agent), login);
        return await ProblemAsync(response);
    }

    public async Task RemoveLoginAsync(string agent)
    {
        using var response = await SendAsync(HttpMethod.Delete, Routes.For(Routes.AgentLogin, agent), null);
        response.EnsureSuccessStatusCode();
    }

    /// <returns>A text when it didn't work.</returns>
    public async Task<string?> SignInAsync(string password)
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.SignIn, new PasswordLogin(password));
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized: return "This password is wrong.";
            case HttpStatusCode.TooManyRequests: return "Too many tries. Wait a minute, then try again.";
        }
        response.EnsureSuccessStatusCode();
        return null;
    }

    public async Task SignOutAsync()
    {
        using var response = await SendAsync(HttpMethod.Post, Routes.SignOut, null);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<string?> ProblemAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.BadRequest)
            return await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();
        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string address, object? content, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, address);
        if (content is not null)
            request.Content = JsonContent.Create(content, content.GetType(), options: ContractJson.Options);
        request.Headers.Add(Routes.OwnHeader, "1");
        var response = await http.SendAsync(request, ct);
        version.Compare(response);
        signIn.Check(response);
        return response;
    }
}
