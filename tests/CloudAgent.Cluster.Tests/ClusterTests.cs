using System.Text;

namespace CloudAgent.Cluster.Tests;

public sealed class SleepTests
{
    [Fact]
    public async Task A_session_starts_sleeps_and_wakes_up_with_its_files()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model");
        Assert.Equal("small low", await cluster.TextAfterAsync(session, turns: 1));
        await cluster.InSessionAsync(session, "echo kept > /drive/workspace/note");

        await cluster.SqlAsync($"update sessions set last_activity = now() - interval '2 hours' where id = '{session}'");
        await cluster.UntilAsync("asleep", async () => !await cluster.ExistsAsync("pod", $"session-{session}"));
        Assert.True(await cluster.ExistsAsync("pvc", $"session-{session}"));

        await cluster.PromptAsync(session, "model");
        await cluster.TextAfterAsync(session, turns: 2);
        Assert.Equal("kept", await cluster.InSessionAsync(session, "cat /drive/workspace/note"));
    }
}

public sealed class StorageTests
{
    [Fact]
    public async Task Two_sessions_work_on_one_drive_at_the_same_time_when_it_can_do_that()
    {
        var cluster = await Cluster.Shared;
        // The storage of k3s can't do it, so there is a drive that waits for somebody who asks for it.
        await cluster.RunAsync("sh", "-c", """
            mkdir -p /tmp/shared && chown 1000:1000 /tmp/shared && kubectl apply -f - <<'EOF'
            { "apiVersion": "v1", "kind": "PersistentVolume", "metadata": { "name": "shared" }, "spec": { "capacity": { "storage": "1Gi" },
              "accessModes": ["ReadWriteMany"], "storageClassName": "local-path", "hostPath": { "path": "/tmp/shared" } } }
            EOF
            """);
        var first = await cluster.NewSessionAsync("count 2000 50", isShared: true);
        await cluster.UntilAsync("working", async () => await cluster.SqlAsync($"select open_turn from sessions where id = '{first}'") == "1");
        Assert.Equal("shared", await cluster.KubectlAsync("get", "pvc", $"session-{first}", "-o", "jsonpath={.spec.volumeName}"));
        await cluster.InSessionAsync(first, "echo kept > /drive/workspace/note");

        var next = await cluster.NewSessionAsync("model", storage: first);
        Assert.Equal("small low", await cluster.TextAfterAsync(next, turns: 1));
        Assert.Equal("kept", await cluster.InSessionAsync(next, "cat /drive/workspace/note"));
        Assert.Equal("1", await cluster.SqlAsync($"select open_turn from sessions where id = '{first}'"));
    }

    [Fact]
    public async Task A_new_session_goes_on_with_the_files_of_another_one_and_outlives_it()
    {
        var cluster = await Cluster.Shared;
        var old = await cluster.NewSessionAsync("model");
        await cluster.TextAfterAsync(old, turns: 1);
        await cluster.InSessionAsync(old, "echo kept > /drive/workspace/note; echo old > ~/.old");

        var next = await cluster.NewSessionAsync("model", storage: old);
        await cluster.SqlAsync($"update sessions set last_activity = now() - interval '2 minutes' where id = '{old}'");
        Assert.Equal("small low", await cluster.TextAfterAsync(next, turns: 1));
        Assert.False(await cluster.ExistsAsync("pod", $"session-{old}"));
        Assert.False(await cluster.ExistsAsync("pvc", $"session-{next}"));
        Assert.Equal("kept", await cluster.InSessionAsync(next, "cat /drive/workspace/note && echo changed > /drive/workspace/note"));
        Assert.Equal("session/new", await cluster.InSessionAsync(next, $"grep -oE 'session/(new|load)' /drive/sessions/{next}/.cloud-agent/acp.jsonl | sort -u"));

        // The drive has the name of the first one, and has to stay when that one is gone.
        await cluster.SqlAsync($"update sessions set deleted_at = now() - interval '1 minute' where id = '{old}'");
        await cluster.UntilAsync("no row", async () => await cluster.SqlAsync($"select count(*) from sessions where id = '{old}'") == "0");
        await cluster.PromptAsync(next, "model");
        await cluster.TextAfterAsync(next, turns: 2);
        Assert.Equal("changed", await cluster.InSessionAsync(next, "cat /drive/workspace/note"));

        await cluster.SqlAsync($"""
            update storages set deleted_at = now() - interval '1 minute' where id = '{old}';
            update sessions set deleted_at = now() - interval '1 minute', awake = false, runner_start = null where id = '{next}'
            """);
        foreach (var (kind, name) in new[] { ("pod", next), ("pvc", old), ("secret", old), ("secret", next) })
            await cluster.UntilAsync($"no {kind}", async () => !await cluster.ExistsAsync(kind, $"session-{name}"));
        await cluster.UntilAsync("no storage", async () => await cluster.SqlAsync($"select count(*) from storages where id = '{old}'") == "0");
    }
}

public sealed class RightsTests
{
    [Fact]
    public async Task An_agent_reaches_the_internet_and_nothing_of_the_cluster_but_our_api()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model");
        await cluster.TextAfterAsync(session, turns: 1);
        var database = (await cluster.KubectlAsync("get", "pod", "-l", "app=postgres", "-o", "jsonpath={.items[0].status.podIP}")).Trim();

        async Task<string> TryAsync(string host, int port) => await cluster.InSessionAsync(session,
            $"timeout 4 bash -c '</dev/tcp/{host}/{port}' 2>/dev/null && echo open || echo closed");

        // The rules take a moment to apply to a new pod.
        await cluster.UntilAsync("the database is closed", async () => await TryAsync(database, 5432) == "closed");
        var results = await Task.WhenAll(TryAsync("postgres", 5432), TryAsync("kubernetes", 443), TryAsync("cloud-agent", 80),
            TryAsync("cloud-agent-internal", 8081), TryAsync("github.com", 443));
        Assert.Equal(["closed", "closed", "closed", "open", "open"], results);
        Assert.Contains("No such file", await cluster.InSessionAsync(session, "ls /var/run/secrets/kubernetes.io"));
    }

    [Fact]
    public async Task Git_gives_the_token_to_GitHub_and_to_nobody_else()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model");
        await cluster.TextAfterAsync(session, turns: 1);

        Task<string> LoginAsync(string host, string token) => cluster.InSessionAsync(session,
            $"printf 'protocol=https\nhost={host}\n\n' | GH_TOKEN={token} GIT_TERMINAL_PROMPT=0 git credential fill");

        Assert.Contains("password=abc", await LoginAsync("github.com", "abc"));
        Assert.Contains("could not read Username", await LoginAsync("github.com", ""));
        Assert.Contains("could not read Username", await LoginAsync("example.com", "abc"));
    }

    [Fact]
    public async Task An_agent_can_build_a_program_in_c()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model");
        await cluster.TextAfterAsync(session, turns: 1);

        Assert.Equal("hello", await cluster.InSessionAsync(session, """
            cat > /tmp/hello.c <<'EOF'
            #include <stdio.h>
            int main(void) { puts("hello"); return 0; }
            EOF
            gcc /tmp/hello.c -o /tmp/hello && /tmp/hello
            """));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Sudo_works_only_with_the_option(bool root)
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model", root);
        await cluster.TextAfterAsync(session, turns: 1);

        Assert.Equal("1000", await cluster.InSessionAsync(session, "id -u"));
        var result = await cluster.InSessionAsync(session, "sudo -n id -u");
        if (root)
        {
            Assert.Equal("0", result);
            // Root in there is somebody without rights on the node.
            Assert.DoesNotMatch(@"^\s*0\s+0\s", await cluster.InSessionAsync(session, "cat /proc/self/uid_map"));
        }
        else
            Assert.Contains("no new privileges", result);
    }
}

public sealed class SecretTests
{
    private const string SignIn = "wget -q -O /dev/null --header 'X-Cloud-Agent: 1' --header 'Content-Type: application/json'";

    [Fact]
    public async Task The_chart_makes_keys_and_a_password_once_and_it_signs_in()
    {
        var cluster = await Cluster.Shared;
        async Task<string> ValueAsync(string secret, string key) => Encoding.UTF8.GetString(Convert.FromBase64String(
            await cluster.KubectlAsync("get", "secret", secret, "-o", $"jsonpath={{.data.{key}}}")));
        async Task<string[]> ValuesAsync() =>
        [
            await ValueAsync("cloud-agent-admin", "password"), await ValueAsync("cloud-agent-keys", "master-key"),
            await ValueAsync("cloud-agent-keys", "controller-key")
        ];
        var values = await ValuesAsync();
        Assert.Equal(3, values.Distinct().Count());
        Assert.All(values, value => Assert.Equal(64, value.Length));

        // As with an upgrade.
        await cluster.KubectlAsync("delete", "job", "cloud-agent-secrets");
        await cluster.KubectlAsync("apply", "-f", "/tmp/chart.yaml");
        await cluster.KubectlAsync("wait", "--for=condition=complete", "job/cloud-agent-secrets", "--timeout=60s");
        foreach (var container in new[] { "admin", "keys" })
            Assert.Contains("stays as it is", await cluster.KubectlAsync("logs", "job/cloud-agent-secrets", "-c", container));
        Assert.Equal(values, await ValuesAsync());

        var api = (await cluster.KubectlAsync("get", "service", "cloud-agent", "-o", "jsonpath={.spec.clusterIP}")).Trim();
        await cluster.RunAsync("sh", "-c", $"{SignIn} --post-data '{{\"password\":\"{values[0]}\"}}' http://{api}/api/sign-in");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cluster.RunAsync("sh", "-c", $"{SignIn} --post-data '{{\"password\":\"wrong\"}}' http://{api}/api/sign-in"));
    }
}

public sealed class LoginTests
{
    [Fact]
    public async Task The_login_of_the_installation_comes_from_the_api_and_is_nowhere_else()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("logins");
        Assert.Equal("CLAUDE_CODE_OAUTH_TOKEN=login-of-the-installation",
            string.Concat((await cluster.TextAfterAsync(session, turns: 1)).Reverse()));

        Assert.DoesNotContain("envFrom", await cluster.KubectlAsync("get", "pod", $"session-{session}", "-o", "yaml"));
        Assert.DoesNotContain("login-of-the-installation", await cluster.InSessionAsync(session, "env; grep -r login-of-the-installation /drive"));
        // Another test ends a Controller, and the next one has no log until it has started.
        var logs = "";
        await cluster.UntilAsync("all logs can be read", async () =>
        {
            try
            {
                logs = await cluster.KubectlAsync("logs", "-l", "app.kubernetes.io/part-of=cloud-agent", "--all-containers", "--tail=-1");
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        });
        Assert.DoesNotContain("login-of-the-installation", logs);
        Assert.DoesNotContain("login-of-the-installation", await cluster.KubectlAsync("logs", $"session-{session}"));
    }
}

public sealed class TroubleTests
{
    [Fact]
    public async Task The_second_controller_takes_over_and_running_sessions_dont_notice()
    {
        var cluster = await Cluster.Shared;
        var working = await cluster.NewSessionAsync("count 500 80");
        await cluster.UntilAsync("working", async () => await cluster.SqlAsync($"select open_turn from sessions where id = '{working}'") == "1");

        async Task<string> ActiveAsync() =>
            await cluster.KubectlAsync("get", "lease", "cloud-agent-controller", "-o", "jsonpath={.spec.holderIdentity}");
        var active = await ActiveAsync();
        await cluster.KubectlAsync("delete", "pod", active[..active.LastIndexOf('-')], "--grace-period=0", "--force");

        var session = await cluster.NewSessionAsync("model");
        await cluster.TextAfterAsync(session, turns: 1);
        Assert.NotEqual(active, await ActiveAsync());
        Assert.Equal(string.Concat(Enumerable.Range(0, 500).Select(i => $"{i} ")).Trim(), await cluster.TextAfterAsync(working, turns: 1));
    }

    [Fact]
    public async Task Too_much_memory_is_said_in_the_chat_and_the_session_goes_on()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("count 2000 50");
        await cluster.UntilAsync("working", async () => await cluster.SqlAsync($"select open_turn from sessions where id = '{session}'") == "1");
        await cluster.InSessionAsync(session, "tail -c 700M /dev/zero | tail -c 699M | wc -c");

        await cluster.UntilAsync("the reason is known", async () => await cluster.SqlAsync(
            $"select data->>'reason' from events where session = '{session}' and type = 'turn.ended' order by seq desc limit 1") == "outOfMemory");
        await cluster.PromptAsync(session, "model");
        await cluster.UntilAsync("the next turn", async () => (await cluster.SqlAsync(
            $"select string_agg(data->>'text', '') from events where session = '{session}' and turn = 2 and type = 'text'")) == "small low");
    }

    [Fact]
    public async Task An_agent_without_an_image_is_said_clearly()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model", agent: "unknown");
        await cluster.UntilAsync("the problem is known", async () => (await cluster.SqlAsync(
            $"select pod_state || pod_detail from sessions where id = '{session}'")).StartsWith("CantStartThere is no image"));
        Assert.False(await cluster.ExistsAsync("pvc", $"session-{session}"));
    }
}

public sealed class MachineTests
{
    [Fact]
    public async Task A_running_session_gets_another_machine_and_is_deleted_without_remains()
    {
        var cluster = await Cluster.Shared;
        var session = await cluster.NewSessionAsync("model");
        await cluster.TextAfterAsync(session, turns: 1);
        await cluster.InSessionAsync(session, "echo kept > /drive/workspace/note");

        // More than this storage can grow. The session has to go on all the same.
        await cluster.SqlAsync($$"""
            update storages set size_gi = 2 where id = '{{session}}';
            update sessions set runner_start = null, restart = 'Now',
                machine = (machine::jsonb || '{"memoryLimitMi":768}')::json where id = '{{session}}'
            """);
        await cluster.PromptAsync(session, "model");
        await cluster.TextAfterAsync(session, turns: 2);
        Assert.Equal($"{768 * 1024 * 1024}", await cluster.InSessionAsync(session, "cat /sys/fs/cgroup/memory.max"));
        Assert.Equal("kept", await cluster.InSessionAsync(session, "cat /drive/workspace/note"));

        // While the pod is running, and in the middle of a turn.
        await cluster.PromptAsync(session, "count 1000 100");
        await cluster.UntilAsync("working", async () => await cluster.SqlAsync($"select open_turn from sessions where id = '{session}'") == "3");
        await cluster.SqlAsync($"""
            update storages set deleted_at = now() where id = '{session}';
            update sessions set deleted_at = now(), awake = false, runner_start = null where id = '{session}'
            """);
        foreach (var kind in new[] { "pod", "pvc", "secret" })
            await cluster.UntilAsync($"no {kind}", async () => !await cluster.ExistsAsync(kind, $"session-{session}"));
        await cluster.UntilAsync("no row", async () => await cluster.SqlAsync($"select count(*) from sessions where id = '{session}'") == "0");
        Assert.Equal("0 0 0", await cluster.SqlAsync($"""
            select (select count(*) from events where session = '{session}') || ' ' || (select count(*) from inbox where session = '{session}')
                || ' ' || (select count(*) from drafts where session = '{session}')
            """));
    }
}
