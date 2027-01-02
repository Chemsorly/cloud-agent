# Run it on your cluster

## What it needs

- **Kubernetes** with a network plugin that enforces network policies. Without that, sessions can reach your private network.
- **Postgres** 18 or 19, with a database of its own. Older versions are not tested. Not through a pooler in transaction mode: the API listens for news.
- **Storage** that every node can reach, best one that can grow volumes. With local storage a session stays on one node, and is lost with it.
  If it can do `ReadWriteMany`, `sessions.drive.sharingAllowed` lets people make drives that several sessions use at the same time. Nobody checks it for you:
  on storage that can't, such a session doesn't start.
- **An ingress** with a certificate. It must not cut or collect long answers: the browser holds one open for live updates.
- **A login for the agent.** For Claude: a token of a subscription from `claude setup-token`, or an API key. It can be one for the installation, or
  everybody adds their own, see [Logins for the agent](#logins-for-the-agent).
  OpenCode can be added, with the provider of your choice.

Nodes can be x86 or ARM.

There is one account, `admin`, with a password. That is enough for one person. For more, or for a second factor, use a [login server](#login-server).

## Secrets

The chart only names them. Only the keys and the password of `admin` it makes itself.

```sh
kubectl create namespace cloud-agent
# The Controller may create pods. This keeps it from creating one with rights on the node.
kubectl label namespace cloud-agent pod-security.kubernetes.io/enforce=baseline
```

| Secret | Keys | Content |
|---|---|---|
| `cloud-agent-database` | `username`, `password` | |
| `cloud-agent-claude` | `CLAUDE_CODE_OAUTH_TOKEN` or `ANTHROPIC_API_KEY` | Only for a login of the installation. Every key becomes a variable of the agent |
| `cloud-agent-opencode` | `OPENCODE_CONFIG_CONTENT` or `COMMANDCODE_API_KEY` | The same for OpenCode, see [below](#logins-for-the-agent) |

Put the value of each into a file without a line break at its end, so it isn't in the history of your shell:

```sh
kubectl -n cloud-agent create secret generic cloud-agent-database --from-file=username=db-user --from-file=password=db-password
kubectl -n cloud-agent create secret generic cloud-agent-claude --from-file=CLAUDE_CODE_OAUTH_TOKEN=claude-token
```

## Logins for the agent

- **The installation** can have one login for each agent: the secret in `agents.<name>.loginSecret`. After a change of this secret, restart the API:
  `kubectl -n cloud-agent rollout restart deployment/cloud-agent-api`.
- **Everybody** can add their own in the settings. It is stored encrypted, and counts more than the one of the installation.
- Without any, the app says that a login is missing, and starts no session.

**More than one agent.** Claude is there by itself. Each other one is added in the values, also without a login of the installation. People then choose the
agent of a session when they start it:

```yaml
agents:
  opencode:
    loginSecret: cloud-agent-opencode # or "" when everybody adds their own
  # claude: null                      # takes Claude away
```

**OpenCode** takes one of these:

- **A configuration of your own** in `OPENCODE_CONFIG_CONTENT`: the content of an `opencode.json` with providers, models and keys. Only the
  models it names can be used, also when OpenCode knows more of a provider. `model` is the one it starts with, and also the one for its work in the
  background, like naming a session. So always set it.
- **A key of Command Code** in `COMMANDCODE_API_KEY`. Then there is only the model DeepSeek V4.1 Flash. This is also what people can add in the settings.

```json
{
  "model": "my-provider/my-model",
  "providers": {
    "my-provider": {
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": { "baseURL": "https://llm.example.com/v1", "apiKey": "..." },
      "models": { "my-model": { "name": "My model" } }
    }
  }
}
```

The agent can read both, like every login. In the chat, the keys in it are hidden.

A session gets a change at its next start. When a login is used up, the session stops and says so. It never changes to another one by itself.

What to know before you share an installation:

- **Everybody with access can read the login of the installation,** because their agent can. An API key there needs a spending limit at the provider.
- **A subscription is meant for one person.** [Anthropic](https://code.claude.com/docs/en/legal-and-compliance) doesn't let developers of other
  applications collect or store the subscription logins of their users, and points them to API keys. cloud-agent forbids nothing. Keeping to the
  terms of a provider is up to you as the operator.

## Install

```yaml
# values.yaml
ingress:
  enabled: true
  host: agents.example.com
database:
  host: postgres.example.com
  existingSecret: cloud-agent-database
agents:
  claude:
    loginSecret: cloud-agent-claude
```

```sh
git clone https://github.com/Chemsorly/cloud-agent
cd cloud-agent
helm upgrade --install cloud-agent charts/cloud-agent --namespace cloud-agent --values values.yaml
```

Then read the password, and sign in as `admin`:

```sh
kubectl -n cloud-agent get secret cloud-agent-admin -o jsonpath='{.data.password}' | base64 -d
```

**Keep a copy of the master key**, outside of the cluster. Variables, tokens and logins from the settings page are encrypted with it.

```sh
kubectl -n cloud-agent get secret cloud-agent-keys -o jsonpath='{.data.master-key}' | base64 -d
```

The chart makes the keys once. It never changes them, and they stay when it is uninstalled, but not when the namespace is deleted: see
[Backup and recovery](#backup-and-recovery). A secret with another name goes into `keys.existingSecret`.

Everything else is explained in [`values.yaml`](../charts/cloud-agent/values.yaml): limits, defaults, storage, sudo, metrics.

**Only https.** The chart doesn't send `http://` on to `https://`. Most ingress controllers can do that, for example with an annotation in
`ingress.annotations`.

**Large files.** In the files panel, people can upload files of any size. Your ingress has to let such requests through: no limit for their size, and enough time to read them. For ingress-nginx that is `nginx.ingress.kubernetes.io/proxy-body-size: "0"` and `nginx.ingress.kubernetes.io/proxy-request-buffering: "off"` in `ingress.annotations`, for Traefik `respondingTimeouts.readTimeout` of the entry point, which is 60 seconds by default.

**Private networks.** Sessions reach the internet, but no private addresses. If something in your network has a public address, add it to
`sessions.network.blockedRanges`.

**Shared MCP servers.** Everybody can add servers on the settings page: packages that run inside the session, or an address. A server that you run in
the cluster for all sessions is not part of this chart, and sessions can't reach it until you allow that, for example for a namespace `mcp`:

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata: { name: sessions-to-mcp, namespace: cloud-agent }
spec:
  podSelector: { matchLabels: { app.kubernetes.io/name: cloud-agent-session } }
  policyTypes: [Egress]
  egress:
    - to: [{ namespaceSelector: { matchLabels: { kubernetes.io/metadata.name: mcp } } }]
      # Of the pod, not of the service.
      ports: [{ port: 8000 }]
```

Its kind on the settings page is then HTTP, with an address like `http://grafana-mcp.mcp:8000/mcp`. Every session can reach it, also one that
didn't choose it. So it needs a login of its own, or only rights that every agent may have.

**Sudo** is off. With `sessions.root.allowed` a session can become root in its container. It then runs in a user namespace, which needs
Kubernetes 1.36 and Linux 6.3 on the node, and a storage driver that can do it.

## The password of `admin`

The chart makes it once. Updates don't change it, and it stays when the chart is uninstalled. For another one, delete the secret, run the
`helm upgrade` from above again, and restart the API. This ends all logins that were made with the old password:

```sh
kubectl -n cloud-agent delete secret cloud-agent-admin
helm upgrade --install cloud-agent charts/cloud-agent --namespace cloud-agent --values values.yaml
kubectl -n cloud-agent rollout restart deployment cloud-agent-api
```

Or make a secret of your own, with a long random value in the key `password`, and name it in `login.admin.existingSecret`.

Each address has five tries per minute and replica. The address is the last one in the header `X-Forwarded-For`, which the ingress adds. With
another proxy in front of the ingress, all people can have the same address, and share the five tries.

## Login server

With a login server, only that counts, and `admin` can't sign in any more. To the app you are then **another person**: you don't see the
sessions and settings of `admin`.

It can be any with OpenID Connect, for example Keycloak. Create a confidential client with the authorization code flow:

- Redirect address: `https://<your host>/signin-oidc`
- The **ID token** needs a claim with the groups of the user, by default `groups`. Keycloak: a mapper of the type "Group Membership", without the full path.

Make a secret with the client secret, from a file as above, and name both in the values:

```sh
kubectl -n cloud-agent create secret generic cloud-agent-login --from-file=client-secret=client-secret
```

```yaml
# values.yaml
login:
  authority: https://login.example.com/realms/home
  group: agents
  existingSecret: cloud-agent-login
```

Whoever is in the group may use everything. The group is only looked at when somebody signs in. Taken out of it, a login lasts until it
hasn't been used for `login.lifetime` (7 days), and never longer than `login.maxLifetime` (30 days). A new master key ends all logins at once.

## Check an image

Every image is signed by the workflow that built it, with [cosign](https://github.com/sigstore/cosign). This shows that it comes from this
repository, and wasn't pushed by somebody with a stolen login. It needs no key and no account:

```sh
docker run --rm ghcr.io/sigstore/cosign/cosign:v3.1.7 verify \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity https://github.com/Chemsorly/cloud-agent/.github/workflows/images.yml@refs/heads/main \
  docker.io/chemsorly/cloud-agent:cloud-agent-api-latest
```

The same for `cloud-agent-controller-latest`, `cloud-agent-session-claude-latest` and `cloud-agent-session-opencode-latest`. A version is signed with its tag: for
`cloud-agent-api-1.2.3`, put `refs/tags/v1.2.3` in place of `refs/heads/main`.

## Backup and recovery

| What | What is in it |
|---|---|
| The database | Chats, the list of sessions, settings. Variables, tokens and logins in it are encrypted |
| The drives | The files, and the memory of the agent: without it, it doesn't know what was said. Each new session gets one, or goes on with an older one |
| The master key | Opens what is encrypted in the database |

Back up the database and the drives with the tools of your database and your storage, to a place **outside of the cluster**, and keep a copy of the
master key. The other secrets can be made again. Back up the database first and the drives after it: a drive may be newer than the database, but
a session without a drive starts with an empty one.

### Get it back

Do this in the given order. What is there already can be left out:

1. **Stop API and Controller**, if they run: `kubectl -n cloud-agent scale deployment cloud-agent-api cloud-agent-controller --replicas 0`
2. **The secrets:** `cloud-agent-keys` with your copy as `master-key` and any long random value as `controller-key`, and those you have made
   yourself.
3. **The database.**
4. **The drives.** Each is a volume claim with the name and the labels below. Many backup tools bring them back like that. By hand: create the
   claim, and copy the files into it with a pod that runs as user 1000.
5. **The chart**, with the same values as before. If it was only stopped: the same `scale` with `--replicas 2`.

```yaml
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: session-<id>
  labels: { app.kubernetes.io/name: cloud-agent-session, cloud-agent/session: <id> }
```

The id is the one of the session the drive was made for. That one may be deleted by now: the column `storage` of the table `sessions` says which
drive each session has.

The drives have to be there before the chart: a session that was awake starts at once, and gets a new, empty drive under the same name.

### When only one thing is lost

- **The database, without a copy:** restart the API, it makes a new one. All chats and settings are gone. The drives stay, and nothing uses
  them any more. To get files out of one, start a pod that runs as user 1000 and mounts the claim. Nothing but the files in it says whose it is.
- **The database, with an older copy:** sessions go on where the copy ends, and the agent still knows more than the chat shows. Sessions that
  were made later are missing, their drives stay. Sessions that were deleted later are in the list again, with an empty drive.
- **A drive:** the chats of its sessions are still there. With the next message, they get an empty drive, and the agents don't know the chats.
- **The master key:** if there is a copy, put it back. Without one, everybody signs in again and enters variables, tokens and logins again. As
  long as the old values are in the database, sessions and the settings page don't work. This removes them, and the old keys of the sessions. What is
  running is interrupted. **It also deletes the instructions and the MCP servers of everybody:**

```sql
delete from settings;
delete from logins where id is not null;
```

```sh
kubectl -n cloud-agent delete pod,secret -l app.kubernetes.io/name=cloud-agent-session
```

**Forgotten pods.** A pod of a session that isn't in the database any more runs on. After the first two cases, delete all pods of sessions once. Those
that are still needed start again: `kubectl -n cloud-agent delete pod -l app.kubernetes.io/name=cloud-agent-session`

## Keep it running

- **Updates:** API and Controller are replaced one by one. Sessions that are at work go on with their old image, and get the new one after their next sleep.
- **Metrics:** with `metrics.otlpEndpoint` set, the API reports through OpenTelemetry:

| Metric | Meaning |
|---|---|
| `cloud_agent.sessions` | Sessions by `state`: `asleep`, `awake`, `cant_start`. Two replicas can report the same ones, so take the highest |
| `cloud_agent.wake_up.duration` | Seconds from a message to a sleeping session until its runner is there |
| `cloud_agent.turns` | Ended turns by `reason`, for example `Done`, `Interrupted`, `OutOfMemory`, `LimitReached`, `LoginExpired` |
| `cloud_agent.failed_starts` | Pods that can't start, by `problem` |

**Numbers for a dashboard.** `GET /status/summary` counts the sessions of all people, without the deleted ones. It wants a key of its own in the
header `X-Status-Key`. A login doesn't count there, and the key opens nothing else. Without `status.existingSecret` the address doesn't exist.
Make the secret, with at least 32 characters, and name it in the values:

```sh
kubectl -n cloud-agent create secret generic cloud-agent-status --from-literal=status-key="$(openssl rand -hex 32)"
```

```yaml
# values.yaml
status:
  existingSecret: cloud-agent-status
```

The answer is like `{"working":1,"needsYou":0,"awake":2,"asleep":5}`:

| Number | Meaning |
|---|---|
| `working` | Awake, and starting or in a turn. Not those in `needsYou` |
| `needsYou` | Waiting for an answer, also when the session has fallen asleep over it, or unable to start. Unlike "Needs you" in the app, results nobody has read don't count |
| `awake` | All that are awake, whatever they are doing, also those that can't start. `working` is a part of it |
| `asleep` | All that are not awake. `awake` and `asleep` together are all sessions |

For [Homepage](https://gethomepage.dev), the widget of a service. Homepage gets the key from its variable `HOMEPAGE_VAR_CLOUD_AGENT_STATUS_KEY`:

```yaml
widget:
  type: customapi
  url: https://agents.example.com/status/summary
  headers:
    X-Status-Key: "{{HOMEPAGE_VAR_CLOUD_AGENT_STATUS_KEY}}"
  mappings:
    - { field: working, label: Working, format: number }
    - { field: needsYou, label: Needs you, format: number }
    - { field: awake, label: Awake, format: number }
    - { field: asleep, label: Asleep, format: number }
```

## When something is wrong

| What you see | Where to look |
|---|---|
| "This session can't start" | The text below it comes from the cluster, for example a missing secret |
| "There is no login for Claude" | Nobody has added one in the settings, or the secret in `agents.claude.loginSecret` is missing, empty, or newer than the pods of the API |
| "This password is wrong", with a secret of your own | A line break at the end of the value |
| "Too many tries", without any | Something in front of the ingress hides the addresses, see [the password](#the-password-of-admin) |
| "You have no access" | The claim with the groups is not in the ID token, or has another name |
| "Signing in didn't work" | Log of the API. Often the redirect address, or a host name that isn't the one in the address bar (`address`) |
| Live updates stop after a minute | The ingress cuts long answers |
| An upload stops after a minute, or is "too large" | The limits of the ingress, see "Large files" |
