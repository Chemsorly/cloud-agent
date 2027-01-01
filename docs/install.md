# Run it on your cluster

## What it needs

- **Kubernetes** with a network plugin that enforces network policies. Without that, sessions can reach your private network.
- **Postgres** 18 or 19, with a database of its own. Older versions are not tested. Not through a pooler in transaction mode: the API listens for news.
- **Storage** that every node can reach, best one that can grow volumes. With local storage a session stays on one node, and is lost with it.
- **A login server** with OpenID Connect, for example Keycloak.
- **An ingress** with a certificate. It must not cut or collect long answers: the browser holds one open for live updates.
- **A login for the agent.** For Claude: a token of a subscription from `claude setup-token`, or an API key. It can be one for the installation, or
  everybody adds their own, see [Logins for the agent](#logins-for-the-agent).

Nodes can be x86 or ARM.

## Login server

Create a confidential client with the authorization code flow:

- Redirect address: `https://<your host>/signin-oidc`
- The **ID token** needs a claim with the groups of the user, by default `groups`. Keycloak: a mapper of the type "Group Membership", without the full path.

Whoever is in the group you name below may use everything. The group is only looked at when somebody signs in. Taken out of it, a login lasts until
it hasn't been used for `login.lifetime` (7 days), and never longer than `login.maxLifetime` (30 days). A new master key ends all logins at once.

## Secrets

The chart only names them.

```sh
kubectl create namespace cloud-agent
# The Controller may create pods. This keeps it from creating one with rights on the node.
kubectl label namespace cloud-agent pod-security.kubernetes.io/enforce=baseline
kubectl -n cloud-agent create secret generic cloud-agent-keys \
  --from-literal=master-key="$(openssl rand -hex 32)" --from-literal=controller-key="$(openssl rand -hex 32)"
```

| Secret | Keys | Content |
|---|---|---|
| `cloud-agent-keys` | `master-key`, `controller-key` | Random, the first with at least 32 characters |
| `cloud-agent-database` | `username`, `password` | |
| `cloud-agent-login` | `client-secret` | Of the client on the login server |
| `cloud-agent-claude` | `CLAUDE_CODE_OAUTH_TOKEN` or `ANTHROPIC_API_KEY` | Only for a login of the installation. Every key becomes a variable of the agent |

Put the value of each into a file without a line break at its end, so it isn't in the history of your shell:

```sh
kubectl -n cloud-agent create secret generic cloud-agent-database --from-file=username=db-user --from-file=password=db-password
kubectl -n cloud-agent create secret generic cloud-agent-login --from-file=client-secret=client-secret
kubectl -n cloud-agent create secret generic cloud-agent-claude --from-file=CLAUDE_CODE_OAUTH_TOKEN=claude-token
```

**Keep a copy of the master key.** Variables, tokens and logins from the settings page are encrypted with it. With another key they have to be entered again.

## Logins for the agent

- **The installation** can have one login for each agent: the secret in `agents.<name>.loginSecret`. After a change of this secret, restart the API:
  `kubectl -n cloud-agent rollout restart deployment/cloud-agent-api`.
- **Everybody** can add their own in the settings. It is stored encrypted, and counts more than the one of the installation.
- Without any, the app says that a login is missing, and starts no session.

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
login:
  authority: https://login.example.com/realms/home
  group: agents
  existingSecret: cloud-agent-login
database:
  host: postgres.example.com
  existingSecret: cloud-agent-database
keys:
  existingSecret: cloud-agent-keys
agents:
  claude:
    loginSecret: cloud-agent-claude
```

```sh
git clone https://github.com/Chemsorly/cloud-agent
cd cloud-agent
helm upgrade --install cloud-agent charts/cloud-agent --namespace cloud-agent --values values.yaml
```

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

## Check an image

Every image is signed by the workflow that built it, with [cosign](https://github.com/sigstore/cosign). This shows that it comes from this
repository, and wasn't pushed by somebody with a stolen login. It needs no key and no account:

```sh
docker run --rm ghcr.io/sigstore/cosign/cosign:v3.1.7 verify \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity https://github.com/Chemsorly/cloud-agent/.github/workflows/images.yml@refs/heads/main \
  docker.io/chemsorly/cloud-agent:cloud-agent-api-latest
```

The same for `cloud-agent-controller-latest` and `cloud-agent-session-claude-latest`. A version is signed with its tag: for
`cloud-agent-api-1.2.3`, put `refs/tags/v1.2.3` in place of `refs/heads/main`.

## Keep it running

- **Backup:** the database has the chats, the drives have the files. Take snapshots of both.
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
| "You have no access" | The claim with the groups is not in the ID token, or has another name |
| "Signing in didn't work" | Log of the API. Often the redirect address, or a host name that isn't the one in the address bar (`address`) |
| Live updates stop after a minute | The ingress cuts long answers |
| An upload stops after a minute, or is "too large" | The limits of the ingress, see "Large files" |
